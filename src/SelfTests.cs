using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Net;
using System.Net.Http;

namespace PythonMonitor;

public static class SelfTests
{
    private sealed class FakeDiscord(HttpStatusCode status) : HttpMessageHandler
    {
        public string Body { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent("{\"retry_after\":60}") };
        }
    }
    public static int Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "PythonMonitor-tests-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var results = new List<string>();
        try
        {
            string python = Environment.GetEnvironmentVariable("PYTHON_MONITOR_TEST_PYTHON") ?? throw new InvalidOperationException("Set PYTHON_MONITOR_TEST_PYTHON to an isolated test interpreter.");
            void Check(bool condition, string name) { if (!condition) throw new Exception("FAIL: " + name); results.Add("PASS: " + name); }
            StartupSequenceTests.Run(Check);
            RecoveryTests.Run(Check);
            HealthTests.Run(Check);
            Profile Make(string code, string name)
            {
                string file = Path.Combine(root, name + ".py"); File.WriteAllText(file, code);
                return new Profile { Name = name, Python = python, Script = file, WorkingDirectory = root, SilenceSeconds = 5, StartupGraceSeconds = 0, RestartDelaySeconds = 1, UseGlobalRecovery = false };
            }
            void Pump(Worker worker, Func<bool> done, int milliseconds = 10000)
            {
                var clock = Stopwatch.StartNew();
                while (!done() && clock.ElapsedMilliseconds < milliseconds) { worker.Tick(); Thread.Sleep(30); }
                Check(done(), "deadline: " + worker.Profile.Name);
            }
            Check(Files.Redact("token=abc https://discord.com/api/webhooks/a/b").Contains("[hidden]"), "redact credentials");
            Check(!NotificationQueue.ValidWebhook("https://discord.com.evil.invalid/api/webhooks/a/b"), "reject impostor webhook host");
            Check(Secret.Unprotect(Secret.Protect("test-only secret")) == "test-only secret", "Windows user encryption round trip");
            var reports = new List<Incident>();
            using (var worker = new Worker(Make("import sys\nprint('tail marker', flush=True)\nraise RuntimeError('synthetic crash')\n", "crash"), root, reports.Add))
            {
                worker.Start(); Pump(worker, () => reports.Any(r => r.Kind == "Process exited"));
                Check(reports.Last().Tail.Any(s => s.Contains("synthetic crash")), "capture trailing traceback before incident");
                Check(!worker.IsRunning, "release exited owner");
            }
            reports.Clear();
            var restart = Make("raise RuntimeError('retry test')\n", "restart-budget"); restart.RestartOnExit = true; restart.RestartLimit = 1;
            using (var worker = new Worker(restart, root, reports.Add))
            {
                worker.Start(); Pump(worker, () => worker.GetSnapshot().State == "Restart limit reached");
                Check(worker.GetSnapshot().Restarts == 1, "bounded restart budget");
            }
            reports.Clear();
            var quiet = Make("import time\nprint('boot', flush=True)\ntime.sleep(60)\n", "quiet"); quiet.ProgressContains = "completed";
            using (var worker = new Worker(quiet, root, reports.Add))
            {
                worker.Start(); Pump(worker, () => reports.Any(r => r.Kind == "Progress overdue"));
                Check(worker.IsRunning, "silence warns without termination when profile recovery is disabled");
                worker.Stop(); Pump(worker, () => !worker.IsRunning);
                Check(reports.Count == 1, "intentional stop does not report crash");
            }
            reports.Clear();
            using (var worker = new Worker(Make("for i in range(2000): print('completed ' + str(i), flush=True)\n", "output-flood"), root, reports.Add))
            {
                worker.Start(); Pump(worker, () => reports.Count > 0);
                Check(worker.GetTail().Split('\n').Length <= 300, "bounded recent output");
                Check(reports[0].Tail.Any(s => s.Contains("1999")), "drain flood through final output");
            }
            Files.AtomicJson(Path.Combine(root, "settings.json"), restart);
            Check(JsonSerializer.Deserialize<Profile>(File.ReadAllText(Path.Combine(root, "settings.json")))!.Name == restart.Name, "profile persistence");
            reports.Clear();
            var recovery = Make("import time\nprint('boot', flush=True)\ntime.sleep(60)\n", "silence-recovery"); recovery.RestartOnSilence = true; recovery.InactivityRestartSeconds = 5; recovery.RestartLimit = 1;
            using (var worker = new Worker(recovery, root, reports.Add))
            {
                worker.Start(); Pump(worker, () => worker.GetSnapshot().Restarts == 1, 12000);
                Check(worker.IsRunning, "silence-only recovery starts replacement after exit");
                worker.Stop(); Pump(worker, () => !worker.IsRunning);
            }
            reports.Clear();
            var orphan = Make("import subprocess,sys,time\ntime.sleep(0.3)\np=subprocess.Popen([sys.executable,'-c','import time; time.sleep(60)'])\nprint('child='+str(p.pid),flush=True)\n", "descendant");
            using (var worker = new Worker(orphan, root, reports.Add))
            {
                worker.Start(); Pump(worker, () => reports.Count > 0);
                var line = reports[0].Tail.First(s => s.Contains("child=")); int childPid = int.Parse(line.Split("child=")[1]);
                bool alive; try { using var child = Process.GetProcessById(childPid); alive = !child.HasExited; } catch (ArgumentException) { alive = false; }
                Check(!alive, "owned descendant terminated and pipes drained on parent exit");
            }
            var incident = new Incident("test", "test", "Synthetic", "Crash", "Synthetic only", DateTimeOffset.UtcNow, ["private output"], []);
            reports.Clear();
            using (var worker = new Worker(Make("import time\nprint('[ERROR] synthetic retry failure',flush=True)\ntime.sleep(60)\n", "error-marker"), root, reports.Add))
            {
                worker.Start(); Pump(worker, () => reports.Any(r => r.Kind == "Error output observed"));
                Check(worker.IsRunning && worker.GetSnapshot().State == "Error output observed", "error marker flags a live process without terminating it");
                worker.Stop(); Pump(worker, () => !worker.IsRunning);
            }
            var config = new Settings { ProtectedWebhook = Secret.Protect("https://discord.com/api/webhooks/fake/fake") };
            using (var first = new Worker(Make("import time\ntime.sleep(60)\n", "owned-first"), root, _ => { }))
            using (var second = new Worker(Make("import time\ntime.sleep(60)\n", "owned-second"), root, _ => { }))
            {
                first.Start(); second.Start(); first.Stop(); Pump(first, () => !first.IsRunning);
                Check(second.IsRunning && second.GetSnapshot().Pid != null, "stopping one profile preserves another owned process");
                bool refused = false; try { second.Start(); } catch (InvalidOperationException) { refused = true; }
                Check(refused, "refuse overlapping instance for a profile");
                second.Stop(); Pump(second, () => !second.IsRunning);
            }
            var invalid = Make("print('must not run')\n", "invalid-profile"); invalid.RestartDelaySeconds = int.MaxValue;
            bool rejected = false; try { invalid.Validate(); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "reject overflow-prone recovery settings");
            var fake = new FakeDiscord(HttpStatusCode.NoContent);
            using (var queue = new NotificationQueue(Path.Combine(root, "discord-success"), fake))
            {
                queue.Enqueue(incident, true); queue.Dispatch(config).GetAwaiter().GetResult();
                Check(queue.Status == "Discord report delivered", "Discord acknowledged only on successful response (fake transport)");
                Check(!fake.Body.Contains("private output"), "Discord excludes output by default");
                Check(fake.Body.Contains("allowed_mentions"), "Discord suppresses mentions");
            }
            using (var queue = new NotificationQueue(Path.Combine(root, "discord-rate-limit"), new FakeDiscord(HttpStatusCode.TooManyRequests)))
            {
                queue.Enqueue(incident, true); queue.Dispatch(config).GetAwaiter().GetResult();
                var pending = JsonSerializer.Deserialize<List<NotificationQueue.Pending>>(File.ReadAllText(Path.Combine(root, "discord-rate-limit", "notifications.json")))!;
                Check(pending.Count == 1 && pending[0].Next > DateTimeOffset.UtcNow.AddSeconds(50), "429 retains durable incident and schedules backoff");
            }
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "self-test-results.json"), JsonSerializer.Serialize(new { passed = true, results, evidence = root }, Files.Json)); return 0;
        }
        catch (Exception ex)
        { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "self-test-results.json"), JsonSerializer.Serialize(new { passed = false, results, error = ex.ToString(), evidence = root }, Files.Json)); return 1; }
    }
}
