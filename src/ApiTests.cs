using System.IO;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace PythonMonitor;

internal static class ApiTests
{
    internal static async Task RunAsync(LocalApi api, string root, List<string> checks)
    {
        void Check(bool condition, string name) { if (!condition) throw new Exception(name); checks.Add(name); }
        using var connection = JsonDocument.Parse(File.ReadAllText(api.ConnectionPath));
        string token = connection.RootElement.GetProperty("token").GetString()!;
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(api.BaseUrl), Timeout = TimeSpan.FromSeconds(15) };
        async Task<JsonElement> Send(HttpMethod method, string path, object? body = null, int expected = 200, string? credential = null, string? origin = null, string? host = null, string? raw = null, string contentType = "application/json")
        {
            using var request = new HttpRequestMessage(method, "/api/v1/" + path);
            if (credential != "omit") request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + (credential ?? token));
            if (origin != null) request.Headers.TryAddWithoutValidation("Origin", origin);
            if (host != null) request.Headers.Host = host;
            if (body != null || raw != null) request.Content = new StringContent(raw ?? JsonSerializer.Serialize(body, LocalApi.Json), Encoding.UTF8, contentType);
            using var response = await client.SendAsync(request);
            string json = await response.Content.ReadAsStringAsync();
            Check((int)response.StatusCode == expected, $"{method} {path}: HTTP {expected} (actual {(int)response.StatusCode})");
            Check(response.Headers.CacheControl?.NoStore == true, "API responses prohibit caching");
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        var status = await Send(HttpMethod.Get, "status");
        Check(status.GetProperty("profileCount").GetInt32() == 0 && status.GetProperty("runningCount").GetInt32() == 0, "Isolated API begins empty and starts no scripts");
        Check(status.GetProperty("pid").GetInt32() == Environment.ProcessId, "Status identifies the actual monitor process");
        await Send(HttpMethod.Get, "status", expected: 401, credential: "omit");
        await Send(HttpMethod.Get, "status", expected: 401, credential: new string('0', 64));
        await Send(HttpMethod.Get, "status", expected: 403, origin: "https://example.invalid");
        await Send(HttpMethod.Get, "status", expected: 403, host: "evil.invalid");
        await Send(HttpMethod.Post, "profiles", expected: 415, raw: "{}", contentType: "text/plain");
        await Send(HttpMethod.Post, "profiles", expected: 400, raw: "{");
        await Send(HttpMethod.Post, "profiles", expected: 413, raw: new string('x', LocalApi.MaxBodyBytes + 1));
        await Send(HttpMethod.Get, "unknown", expected: 404);
        await Send(HttpMethod.Get, "profiles/does-not-exist", expected: 404);
        await Send(HttpMethod.Post, "profiles", new { id = "../../escape" }, expected: 400);
        await Send(HttpMethod.Post, "profiles", new { name = (string?)null }, expected: 400);
        await Send(HttpMethod.Post, "profiles", new { arguments = new string?[] { null } }, expected: 400);
        await Send(HttpMethod.Post, "profiles", new { name = "bad path", python = "missing.exe", script = "missing.py" }, expected: 400);
        await Send(HttpMethod.Post, "profiles", expected: 400, raw: "{\"name\":\"a\",\"name\":\"b\"}");
        var options = await Send(HttpMethod.Get, "options");
        Check(options.GetProperty("autoStartDelaySeconds").GetInt32() == 3, "Startup gap defaults to three seconds");
        await Send(HttpMethod.Put, "options", new { autoStartDelaySeconds = 0, errorReportIntervalSeconds = 12 });
        options = await Send(HttpMethod.Put, "options", new { transientErrorGraceSeconds = 10 });
        Check(options.GetProperty("errorReportIntervalSeconds").GetInt32() == 12 && options.GetProperty("autoStartDelaySeconds").GetInt32() == 0, "Partial timing edits preserve omitted options");
        await Send(HttpMethod.Put, "options", new { autoStartDelaySeconds = -1 }, expected: 400);
        await Send(HttpMethod.Put, "options", new { unknownSetting = true }, expected: 400);
        await Send(HttpMethod.Put, "options", expected: 400, raw: "{\"autoStartDelaySeconds\":1,\"autoStartDelaySeconds\":2}");

        string python = Environment.GetEnvironmentVariable("PYTHON_MONITOR_TEST_PYTHON") ?? throw new InvalidOperationException("Set PYTHON_MONITOR_TEST_PYTHON for API worker tests.");
        string firstScript = Path.Combine(root, "api-first.py"), secondScript = Path.Combine(root, "api-second.py");
        string firstSideEffect = Path.Combine(root, "first-started.txt");
        File.WriteAllText(firstScript, "import time\nfrom pathlib import Path\nPath('first-started.txt').write_text('started')\nprint('READY api-test-secret', flush=True)\ntime.sleep(60)\n");
        File.WriteAllText(secondScript, "import time\nprint('READY second', flush=True)\ntime.sleep(60)\n");
        var first = await Send(HttpMethod.Post, "profiles", new { name = "API first", python, script = firstScript, startupReadyContains = new[] { "READY" }, redactValues = new[] { "api-test-secret" }, useGlobalRecovery = false });
        string firstId = first.GetProperty("profile").GetProperty("id").GetString()!;
        Check(Guid.TryParseExact(firstId, "N", out _), "Profile identities are generated by the monitor");
        Check(!first.GetRawText().Contains("api-test-secret"), "Profile responses do not expose redaction secrets");
        Check(!File.Exists(firstSideEffect), "Adding a profile never runs its script");
        await Send(HttpMethod.Post, "profiles", new { name = "duplicate", python, script = firstScript }, expected: 409);
        var second = await Send(HttpMethod.Post, "profiles", new { name = "API second", python, script = secondScript, startupReadyContains = new[] { "READY" }, useGlobalRecovery = false });
        string secondId = second.GetProperty("profile").GetProperty("id").GetString()!;
        var moved = await Send(HttpMethod.Post, $"profiles/{secondId}/move", new { direction = "up" });
        Check(moved.GetProperty("priority").GetInt32() == 1, "API order changes preserve table startup priority");
        await Send(HttpMethod.Post, $"profiles/{firstId}/move", new { direction = "sideways" }, expected: 400);
        var edited = await Send(HttpMethod.Put, $"profiles/{firstId}", new { name = "API renamed" });
        Check(edited.GetProperty("profile").GetProperty("id").GetString() == firstId && edited.GetProperty("redactValueCount").GetInt32() == 1, "Partial edits preserve profile identity and omitted secrets");
        await Send(HttpMethod.Put, $"profiles/{firstId}", new { script = secondScript }, expected: 409);

        string config = Path.Combine(root, "settings.json"), backup = config + ".before-storage-test";
        File.Move(config, backup); Directory.CreateDirectory(config);
        try
        {
            await Send(HttpMethod.Put, $"profiles/{firstId}", new { name = "must roll back" }, expected: 503);
            var unchanged = await Send(HttpMethod.Get, $"profiles/{firstId}");
            Check(unchanged.GetProperty("profile").GetProperty("name").GetString() == "API renamed", "Persistence failure rolls back the live profile");
        }
        finally { Directory.Delete(config); File.Move(backup, config); }
        await Send(HttpMethod.Put, "recovery", new { restartOnExit = false, inactivitySeconds = 10800 });
        var recovery = await Send(HttpMethod.Put, "recovery", new { restartOnInactivity = false });
        Check(!recovery.GetProperty("restartOnExit").GetBoolean() && recovery.GetProperty("inactivitySeconds").GetInt32() == 10800, "Partial global recovery updates preserve omitted policy fields");
        await Send(HttpMethod.Put, "recovery", new { inactivitySeconds = 1 }, expected: 400);
        var saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(config))!;
        Check(saved.Profiles[0].Id == secondId && saved.Profiles[1].Id == firstId && saved.Profiles[1].Name == "API renamed", "API profiles and startup order are persisted to the UI's settings file");
        await Send(HttpMethod.Post, $"profiles/{firstId}/stop", expected: 400);
        await Send(HttpMethod.Post, "stop-all", expected: 400);
        await Send(HttpMethod.Put, $"profiles/{firstId}/auto-start", new { enabled = true });
        var selected = await Send(HttpMethod.Get, $"profiles/{firstId}");
        Check(selected.GetProperty("profile").GetProperty("autoStart").GetBoolean() && !File.Exists(firstSideEffect), "Selecting auto start persists a flag without launching a script");
        await Send(HttpMethod.Put, $"profiles/{firstId}/auto-start", new { enabled = "true" }, expected: 400);
        await Send(HttpMethod.Post, "startup/enabled");
        var autoStatus = await Send(HttpMethod.Get, "status");
        Check(autoStatus.GetProperty("runningCount").GetInt32() == 1, "Selected startup launches only opted-in workers");
        await Send(HttpMethod.Put, $"profiles/{firstId}/auto-start", new { enabled = false });
        await Send(HttpMethod.Post, "stop-all", new { confirm = true });
        var cleanupDeadline = DateTime.UtcNow.AddSeconds(10);
        while ((await Send(HttpMethod.Get, "status")).GetProperty("stoppableCount").GetInt32() != 0)
        { if (DateTime.UtcNow > cleanupDeadline) throw new Exception("Auto-start cleanup timed out"); await Task.Delay(150); }
        if (File.Exists(firstSideEffect)) File.Delete(firstSideEffect);

        await Send(HttpMethod.Post, "startup/start");
        var noEnabled = await Send(HttpMethod.Get, "status");
        Check(noEnabled.GetProperty("runningCount").GetInt32() == 0 && !noEnabled.GetProperty("startupActive").GetBoolean(), "Legacy Start All route also leaves disabled profiles stopped");
        await Send(HttpMethod.Put, $"profiles/{firstId}/auto-start", new { enabled = true });
        await Send(HttpMethod.Put, $"profiles/{secondId}/auto-start", new { enabled = true });
        await Send(HttpMethod.Put, "options", new { autoStartDelaySeconds = 10 });
        await Send(HttpMethod.Post, "startup/start");
        await Send(HttpMethod.Post, "profiles", new { name = "blocked", python, script = firstScript }, expected: 409);
        await Send(HttpMethod.Put, $"profiles/{firstId}", new { name = "blocked" }, expected: 409);
        await Send(HttpMethod.Delete, $"profiles/{firstId}", expected: 409);
        await Send(HttpMethod.Post, $"profiles/{firstId}/start", expected: 409);
        await Send(HttpMethod.Put, "options", new { autoStartDelaySeconds = 6 }, expected: 409);
        await Send(HttpMethod.Put, $"profiles/{firstId}/auto-start", new { enabled = true }, expected: 409);
        await Send(HttpMethod.Put, $"profiles/{firstId}/health", new { monitorInactivity = false }, expected: 409);
        await Send(HttpMethod.Post, "startup/cancel");
        await Send(HttpMethod.Post, "stop-all", new { confirm = true });
        async Task WaitFor(Func<JsonElement, bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(12);
            do
            {
                var value = await Send(HttpMethod.Get, "status");
                if (condition(value)) return;
                await Task.Delay(150);
            } while (DateTime.UtcNow < deadline);
            throw new Exception("API worker state deadline expired.");
        }
        await WaitFor(value => value.GetProperty("stoppableCount").GetInt32() == 0);
        await Send(HttpMethod.Post, "startup/ready");
        await Send(HttpMethod.Post, "startup/cancel");
        await Send(HttpMethod.Post, "stop-all", new { confirm = true });
        await WaitFor(value => value.GetProperty("stoppableCount").GetInt32() == 0);
        await Send(HttpMethod.Post, $"profiles/{firstId}/start");
        await Send(HttpMethod.Put, $"profiles/{firstId}", new { name = "cannot edit a running worker" }, expected: 409);
        await Send(HttpMethod.Delete, $"profiles/{firstId}", expected: 409);
        await Send(HttpMethod.Post, $"profiles/{firstId}/start", expected: 409);
        await Task.Delay(600);
        var output = await Send(HttpMethod.Get, $"profiles/{firstId}/output");
        Check(File.Exists(firstSideEffect) && output.GetProperty("output").GetString()!.Contains("READY"), "Explicit API start launches the disposable script and captures stdout");
        Check(!output.GetRawText().Contains("api-test-secret"), "API recent output retains configured redaction");
        var beforeHealth = await Send(HttpMethod.Get, $"profiles/{firstId}");
        var updatedHealth = await Send(HttpMethod.Put, $"profiles/{firstId}/health", new { monitorInactivity = false, errorGroupContains = new[] { "[OPTIONAL ERROR]" } });
        Check(updatedHealth.GetProperty("snapshot").GetProperty("pid").GetInt32() == beforeHealth.GetProperty("snapshot").GetProperty("pid").GetInt32() &&
            !updatedHealth.GetProperty("profile").GetProperty("monitorInactivity").GetBoolean() && updatedHealth.GetProperty("redactValueCount").GetInt32() == 1,
            "Live health updates preserve the owned PID, redaction secrets and worker identity");
        await Send(HttpMethod.Put, $"profiles/{firstId}/health", new { python = "other.exe" }, expected: 400);
        await Send(HttpMethod.Put, $"profiles/{firstId}/health", new { errorGroupContains = new string?[] { null } }, expected: 400);
        string healthRollback = config + ".before-health-storage-test"; File.Move(config, healthRollback); Directory.CreateDirectory(config);
        try
        {
            await Send(HttpMethod.Put, $"profiles/{firstId}/health", new { monitorInactivity = true }, expected: 503);
            var unchangedHealth = await Send(HttpMethod.Get, $"profiles/{firstId}");
            Check(!unchangedHealth.GetProperty("profile").GetProperty("monitorInactivity").GetBoolean() && unchangedHealth.GetProperty("snapshot").GetProperty("pid").GetInt32() == beforeHealth.GetProperty("snapshot").GetProperty("pid").GetInt32(), "Failed health persistence rolls back the rules without restarting the running worker");
        }
        finally { Directory.Delete(config); File.Move(healthRollback, config); }
        await Send(HttpMethod.Post, $"profiles/{secondId}/start");
        var bothDeadline = DateTime.UtcNow.AddSeconds(5);
        JsonElement both;
        do
        {
            both = await Send(HttpMethod.Get, "output/running");
            if (both.GetProperty("output").GetString()!.Contains("READY second")) break;
            if (DateTime.UtcNow >= bothDeadline) throw new Exception("Combined running output deadline expired");
            await Task.Delay(100);
        } while (true);
        Check(both.GetProperty("runningCount").GetInt32() == 2 && both.GetProperty("output").GetString()!.Contains("[API renamed]") && both.GetProperty("output").GetString()!.Contains("[API second]") && !both.GetRawText().Contains("api-test-secret"), "Combined view shows simultaneous running scripts with labels and redacted output");
        await Send(HttpMethod.Post, $"profiles/{secondId}/stop", new { confirm = true });
        await WaitFor(value => value.GetProperty("stoppableCount").GetInt32() == 1);
        var combined = await Send(HttpMethod.Get, "output/running");
        Check(combined.GetProperty("runningCount").GetInt32() == 1 && combined.GetProperty("output").GetString()!.Contains("[API renamed]") && !combined.GetRawText().Contains("api-test-secret"), "Combined running output labels its source and preserves redaction");
        Check(!combined.GetProperty("output").GetString()!.Contains("[API second]"), "Combined output excludes stopped scripts even when they have captured logs");
        await Send(HttpMethod.Post, $"profiles/{firstId}/stop", new { confirm = true });
        await WaitFor(value => value.GetProperty("stoppableCount").GetInt32() == 0);
        var noRunningOutput = await Send(HttpMethod.Get, "output/running");
        Check(noRunningOutput.GetProperty("runningCount").GetInt32() == 0 && noRunningOutput.GetProperty("output").GetString() == "", "Combined output updates membership after all scripts stop");
        await Send(HttpMethod.Delete, $"profiles/{firstId}");
        await Send(HttpMethod.Delete, $"profiles/{secondId}");
        var empty = await Send(HttpMethod.Get, "profiles");
        Check(empty.GetProperty("profiles").GetArrayLength() == 0 && Directory.Exists(Path.Combine(root, "workers", firstId)), "Removing profiles retains their local evidence and leaves no test profiles");
        Check(JsonSerializer.Deserialize<Settings>(File.ReadAllText(config))!.ProtectedWebhook == "", "The control API never changes Discord credentials");
        string accessRoot = Path.Combine(root, "access-check");
        Directory.CreateDirectory(accessRoot);
        string registeredSid = WindowsIdentity.GetCurrent().User!.AccountDomainSid!.Value + "-500";
        Files.AtomicJson(Path.Combine(accessRoot, "api-client-sids.json"), new { clientSids = new[] { registeredSid } });
        using (var permissionsApi = new LocalApi((_, _, _, _) => Task.FromResult<object>(new { ok = true }), Path.Combine(accessRoot, "control-api")))
        {
            var access = new DirectoryInfo(Path.GetDirectoryName(permissionsApi.ConnectionPath)!).GetAccessControl();
            var rules = access.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            Check(access.AreAccessRulesProtected, "API credential directories do not inherit broad workspace access");
            var registered = rules.Single(rule => rule.IdentityReference.Value == registeredSid);
            Check((registered.FileSystemRights & FileSystemRights.ReadData) != 0 && (registered.FileSystemRights & FileSystemRights.WriteData) == 0, "An explicitly registered client receives read access without write access");
            Check(rules.All(rule => rule.IdentityReference.Value == registeredSid || rule.IdentityReference.Value == WindowsIdentity.GetCurrent().User!.Value), "Only the monitor account and explicit client are granted token access");
        }
        for (var project = new DirectoryInfo(AppContext.BaseDirectory); project != null; project = project.Parent)
        {
            string clientPath = Path.Combine(project.FullName, "tools", "monitor_api.py");
            if (!File.Exists(clientPath)) continue;
            var info = new ProcessStartInfo(python) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in new[] { clientPath, "--connection", api.ConnectionPath, "status" }) info.ArgumentList.Add(argument);
            using var process = Process.Start(info)!;
            string stdout = await process.StandardOutput.ReadToEndAsync();
            string stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Check(process.ExitCode == 0 && string.IsNullOrWhiteSpace(stderr), "The shipped Python client connects from another process");
            using var clientStatus = JsonDocument.Parse(stdout);
            Check(clientStatus.RootElement.GetProperty("pid").GetInt32() == Environment.ProcessId, "The Python client controls the intended monitor instance");
            break;
        }
    }
}
