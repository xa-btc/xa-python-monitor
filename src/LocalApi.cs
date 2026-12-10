using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PythonMonitor;

internal sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

internal sealed class LocalApi : IDisposable
{
    internal const int MaxBodyBytes = 65536;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, MaxDepth = 32, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly WebApplication server;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim requests = new(8);
    private readonly Func<string, string, JsonElement, CancellationToken, Task<object>> dispatch;
    private readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private int disposed;
    public string InstanceId { get; } = Guid.NewGuid().ToString("N");
    public string BaseUrl { get; private set; } = "";
    public string ConnectionPath { get; }

    internal static string DefaultConnectionDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "PythonMonitor.csproj"))) return Path.Combine(directory.FullName, "xapr", "control-api");
        return Path.Combine(App.DataRoot, "xapr", "control-api");
    }

    public LocalApi(Func<string, string, JsonElement, CancellationToken, Task<object>> dispatch, string directory)
    {
        this.dispatch = dispatch;
        ConnectionPath = Path.Combine(directory, $"session-{Process.GetCurrentProcess().SessionId}.json");
        // Do not load appsettings, environment endpoint configuration, request logging,
        // or console lifetime handlers into the desktop application's control server.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = MaxBodyBytes;
            options.Limits.MaxConcurrentConnections = 16;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        });
        server = builder.Build();
        server.Run(HandleAsync);
        try
        {
            // A private directory prevents other Windows users from reading the token.
            var privateDirectory = Directory.CreateDirectory(directory);
            var access = new DirectorySecurity();
            access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            access.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            // Codex's Windows sandbox can use a separate local account. Grant only
            // explicitly registered client SIDs read access, never Everyone/Users.
            string clientsPath = Path.Combine(Path.GetDirectoryName(directory)!, "api-client-sids.json");
            if (File.Exists(clientsPath))
            {
                if (new FileInfo(clientsPath).Length > 8192) throw new InvalidDataException("API client registration is too large.");
                using var clients = JsonDocument.Parse(File.ReadAllText(clientsPath));
                var identities = clients.RootElement.GetProperty("clientSids");
                if (identities.ValueKind != JsonValueKind.Array || identities.GetArrayLength() > 8) throw new InvalidDataException("Invalid API client registration.");
                foreach (var identity in identities.EnumerateArray())
                {
                    var sid = new SecurityIdentifier(identity.GetString()!);
                    if (sid.AccountDomainSid == null) throw new InvalidDataException("Register individual account SIDs only.");
                    access.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                }
            }
            privateDirectory.SetAccessControl(access);
            Task.Run(() => server.StartAsync()).GetAwaiter().GetResult();
            BaseUrl = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            Files.AtomicJson(ConnectionPath, new
            {
                schemaVersion = 1, apiVersion = 1, baseUrl = BaseUrl, token, instanceId = InstanceId,
                pid = Environment.ProcessId, sessionId = Process.GetCurrentProcess().SessionId,
                executable = Environment.ProcessPath, startedUtc = DateTimeOffset.UtcNow
            });
        }
        catch { Dispose(); throw; }
    }

    private async Task HandleAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (Volatile.Read(ref disposed) != 0) { await Reply(context, 503, Error("stopping", "The monitor API is stopping.")); return; }
        if (!IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress) || context.Request.Host.Host != "127.0.0.1" ||
            context.Request.Headers.ContainsKey("Origin") || context.Request.Headers.Keys.Any(key => key.StartsWith("Sec-Fetch-", StringComparison.OrdinalIgnoreCase)))
        { await Reply(context, 403, Error("local_client_required", "Use a local command-line client.")); return; }
        string authorization = context.Request.Headers.Authorization.ToString();
        string expected = "Bearer " + token;
        if (authorization.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(authorization), Encoding.UTF8.GetBytes(expected)))
        { context.Response.Headers.WWWAuthenticate = "Bearer"; await Reply(context, 401, Error("unauthorized", "A valid bearer token is required.")); return; }
        if (!await requests.WaitAsync(0)) { await Reply(context, 429, Error("busy", "Too many API requests; try again later.")); return; }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        int status = 200;
        object response;
        try
        {
            JsonElement body = default;
            if (context.Request.ContentLength > MaxBodyBytes) throw new ApiException(413, "body_too_large", "JSON bodies are limited to 64 KiB.");
            if (context.Request.ContentLength is > 0 || context.Request.Headers.TransferEncoding.Count > 0)
            {
                if (!string.Equals(context.Request.ContentType?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(415, "json_required", "Use Content-Type: application/json.");
                using var buffer = new MemoryStream();
                byte[] block = new byte[4096];
                int length;
                while ((length = await context.Request.Body.ReadAsync(block, deadline.Token)) > 0)
                {
                    if (buffer.Length + length > MaxBodyBytes) throw new ApiException(413, "body_too_large", "JSON bodies are limited to 64 KiB.");
                    buffer.Write(block, 0, length);
                }
                using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
                body = document.RootElement.Clone();
            }
            response = await dispatch(context.Request.Method, context.Request.Path.Value ?? "", body, deadline.Token);
        }
        catch (ApiException ex) { status = ex.Status; response = Error(ex.Code, ex.Message); }
        catch (JsonException) { status = 400; response = Error("invalid_json", "The JSON body or a field has an invalid type."); }
        catch (ArgumentException ex) { status = 400; response = Error("invalid_profile", Files.Redact(ex.Message)); }
        catch (InvalidOperationException ex) { status = 409; response = Error("conflict", Files.Redact(ex.Message)); }
        catch (BadHttpRequestException ex) { status = ex.StatusCode; response = Error("invalid_request", "The HTTP request is invalid or too large."); }
        catch (OperationCanceledException) { status = 503; response = Error("unavailable", "The monitor is busy or stopping; inspect status before retrying a change."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { status = 503; response = Error("storage_unavailable", "Could not persist the change. Check local storage and permissions."); }
        catch (Exception) { status = 500; response = Error("internal_error", "The operation failed. Inspect the monitor before retrying."); }
        finally { requests.Release(); }
        try { await Reply(context, status, response); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException) { /* A disconnected client must not stop supervision. */ }
    }

    private static object Error(string code, string message) => new { error = new { code, message } };
    private static async Task Reply(HttpContext context, int status, object value)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        context.Response.ContentLength = json.Length;
        await context.Response.Body.WriteAsync(json, context.RequestAborted);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        // Host shutdown must not capture the WPF dispatcher while it is blocked
        // waiting for disposal, especially after an offscreen test dispatcher exits.
        Task.Run(async () =>
        {
            try { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)); await server.StopAsync(timeout.Token).ConfigureAwait(false); } catch { }
            await server.DisposeAsync().ConfigureAwait(false);
        }).GetAwaiter().GetResult();
        try
        {
            if (File.Exists(ConnectionPath))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(ConnectionPath));
                if (document.RootElement.GetProperty("instanceId").GetString() == InstanceId) File.Delete(ConnectionPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException) { }
        lifetime.Dispose();
    }
}
