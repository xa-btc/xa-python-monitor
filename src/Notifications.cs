using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace PythonMonitor;

public static class Secret
{
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool CryptProtectData(ref Blob input, string description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);
    public static string Protect(string value) => Convert.ToBase64String(Transform(Encoding.UTF8.GetBytes(value), true));
    public static string Unprotect(string value) => value.Length == 0 ? "" : Encoding.UTF8.GetString(Transform(Convert.FromBase64String(value), false));
    private static byte[] Transform(byte[] data, bool protect)
    {
        var input = new Blob { Size = data.Length, Data = Marshal.AllocHGlobal(data.Length) };
        try
        {
            Marshal.Copy(data, 0, input.Data, data.Length);
            bool ok = protect ? CryptProtectData(ref input, "XA Python Monitor webhook", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output)
                              : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try { var result = new byte[output.Size]; Marshal.Copy(output.Data, result, 0, result.Length); return result; }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(input.Data); }
    }
}

public sealed class NotificationQueue : IDisposable
{
    public sealed class Pending
    {
        public Incident Incident { get; set; } = null!;
        public int Attempts { get; set; }
        public DateTimeOffset Next { get; set; }
    }
    private readonly object gate = new();
    private readonly string file;
    private readonly HttpClient http;
    private List<Pending> queue;
    private bool sending;
    public string Status { get; private set; } = "Discord disabled";
    public NotificationQueue(string root, HttpMessageHandler? transport = null)
    {
        http = new HttpClient(transport ?? new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 65536 };
        file = Path.Combine(root, "notifications.json");
        queue = File.Exists(file) ? JsonSerializer.Deserialize<List<Pending>>(File.ReadAllText(file)) ?? [] : [];
    }
    public void Enqueue(Incident report, bool enabled)
    {
        if (!enabled) return;
        lock (gate)
        {
            if (queue.Count >= 100) { Status = "Discord queue full; report retained locally"; return; }
            queue.Add(new Pending { Incident = report, Next = DateTimeOffset.UtcNow }); Save();
        }
    }
    private void Save() => Files.AtomicJson(file, queue);
    public static bool ValidWebhook(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host == "discord.com" && uri.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.Ordinal) && uri.UserInfo.Length == 0;
    public async Task Dispatch(Settings settings)
    {
        var options = JsonSerializer.Deserialize<MonitorOptions>(JsonSerializer.Serialize(settings.Options))!;
        Pending? pending;
        lock (gate)
        {
            if (sending) return;
            if (settings.ProtectedWebhook.Length == 0) { Status = "Discord disabled"; return; }
            if (queue.Count == 0) { Status = "Discord configured • queue empty"; return; }
            pending = queue.FirstOrDefault(item => (options.DiscordRetryEnabled || item.Attempts == 0) && (options.DiscordMaximumAttempts == 0 || item.Attempts < options.DiscordMaximumAttempts));
            if (pending == null) { Status = "Discord retries paused or attempt limit reached; reports retained"; return; }
            if (pending.Next > DateTimeOffset.UtcNow) { Status = $"Discord pending: {queue.Count} • next attempt {pending.Next.LocalDateTime:HH:mm:ss}"; return; }
            sending = true;
        }
        int delay = options.DiscordRetryDelaySeconds;
        try
        {
            string url = Secret.Unprotect(settings.ProtectedWebhook);
            if (!ValidWebhook(url)) throw new InvalidOperationException("Invalid webhook configuration");
            var report = pending.Incident;
            string content = FormatContent(report, settings.SendOutputToDiscord);
            using var request = new StringContent(JsonSerializer.Serialize(new { content, allowed_mentions = new { parse = Array.Empty<string>() } }), Encoding.UTF8, "application/json");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.DiscordTimeoutSeconds));
            using var response = await http.PostAsync(url, request, timeout.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            { lock (gate) { queue.Remove(pending); Save(); Status = "Discord report delivered"; } return; }
            if ((int)response.StatusCode == 429)
            {
                // Honor Retry-After; no rapid retry loop if headers are absent.
                double retryAfter = response.Headers.RetryAfter?.Delta?.TotalSeconds ??
                    (response.Headers.RetryAfter?.Date is { } date ? (date - DateTimeOffset.UtcNow).TotalSeconds : options.DiscordRateLimitFallbackSeconds);
                delay = (int)Math.Clamp(Math.Ceiling(retryAfter), 1, int.MaxValue);
                string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (body.Length < 65536)
                    try { using var json = JsonDocument.Parse(body); if (json.RootElement.TryGetProperty("retry_after", out var retry) && retry.TryGetDouble(out double seconds) && double.IsFinite(seconds)) delay = Math.Max(delay, (int)Math.Clamp(Math.Ceiling(seconds), 1, int.MaxValue)); } catch (JsonException) { }
            }
            else if ((int)response.StatusCode is 400 or 401 or 403 or 404) delay = options.DiscordPermanentErrorDelaySeconds;
            Status = $"Discord HTTP {(int)response.StatusCode}; report retained";
        }
        catch (Exception ex) { Status = "Discord unavailable: " + ex.GetType().Name + "; report retained"; }
        finally
        {
            lock (gate)
            {
                try
                {
                    if (queue.Contains(pending))
                    { pending.Attempts++; pending.Next = DateTimeOffset.UtcNow.AddSeconds(RetryDelay(options, pending.Attempts, delay)); Save(); }
                }
                finally { sending = false; }
            }
        }
    }
    internal static string FormatContent(Incident report, bool includeOutput)
    {
        string content = $"**XA Python Monitor — {report.Kind}**\nScript: {report.Name}\nUTC: {report.At:u}\n{report.Detail}\nNative crash files observed: {report.CrashFiles.Length}\nReport ID: {report.Id}";
        if (includeOutput)
        {
            if (report.Error is { } error) content += $"\nTrigger ({error.LastSeen:u}, {error.Source}): " + error.Line[..Math.Min(600, error.Line.Length)];
            content += "\nRecent output (review redaction settings):\n" + string.Join("\n", report.Tail.TakeLast(6));
        }
        return content[..Math.Min(1900, content.Length)];
    }
    internal static double RetryDelay(MonitorOptions options, int attempts, int minimum) => Math.Max(minimum,
        Math.Min(options.DiscordMaximumRetryDelaySeconds, options.DiscordRetryDelaySeconds *
            (options.DiscordBackoffEnabled ? Math.Pow(2, Math.Clamp(attempts - 1, 0, 20)) : 1)));
    public void Dispose() => http.Dispose();
}
