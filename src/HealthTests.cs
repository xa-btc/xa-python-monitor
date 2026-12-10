using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace PythonMonitor;

internal static class HealthTests
{
    internal static void Run(Action<bool, string> check)
    {
        OutputViewTests.Run(check);
        OvernightHealthTests.Run(check);
        string root = Path.Combine(Path.GetTempPath(), "PythonMonitor-health-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        string python = Environment.GetEnvironmentVariable("PYTHON_MONITOR_TEST_PYTHON") ?? throw new InvalidOperationException("Set PYTHON_MONITOR_TEST_PYTHON.");
        Profile Make(string name, string code) { string script = Path.Combine(root, name + ".py"); File.WriteAllText(script, code); return new Profile { Name = name, Python = python, Script = script, WorkingDirectory = root, StartupGraceSeconds = 0, SilenceSeconds = 5, UseGlobalRecovery = false }; }
        void Pump(Worker worker, Func<bool> done, string name, int seconds = 8)
        {
            var timer = Stopwatch.StartNew();
            while (!done() && timer.Elapsed.TotalSeconds < seconds) { worker.Tick(); Thread.Sleep(20); }
            check(done(), name);
        }
        var legacy = JsonSerializer.Deserialize<Settings>("{\"Profiles\":[{\"Name\":\"legacy\"}]}")!;
        check(!legacy.Profiles[0].AutoStart && legacy.Profiles[0].MonitorInactivity && legacy.Options.AutoStartDelaySeconds == 3, "Legacy settings retain stopped startup selections and the default three-second gap");
        var reports = new List<Incident>();
        var profile = Make("benign-output", "import sys,time\nprint('INFO connected',file=sys.stderr,flush=True)\nprint('WARNING voice disabled',file=sys.stderr,flush=True)\nprint('[ERROR] known harmless command',flush=True)\nprint('Done: 0 errors',flush=True)\ntime.sleep(60)\n");
        profile.ErrorIgnoreContains = ["known harmless command"];
        using (var worker = new Worker(profile, root, reports.Add))
        {
            worker.Start(); Pump(worker, () => worker.GetTail().Contains("Done: 0 errors"), "Capture benign stderr and ignored error text"); worker.Tick();
            check(reports.Count == 0 && !worker.ObserveStartup().StartupError, "INFO, WARNING, zero-error summaries and ignored lines create no error incidents");
            worker.Stop(); Pump(worker, () => !worker.IsRunning, "Benign-output worker cleanup");
        }
        reports.Clear(); string allow = Path.Combine(root, "recover.flag");
        profile = Make("retry-recovered", "import os,time\nprint('[ERROR] temporary disconnect',flush=True)\nwhile not os.path.exists('recover.flag'): time.sleep(.01)\nprint('connection restored',flush=True)\ntime.sleep(60)\n");
        profile.TransientErrorContains = ["temporary disconnect"]; profile.ErrorRecoveryContains = ["connection restored"];
        var options = new MonitorOptions { TransientErrorGraceSeconds = 2 };
        using (var worker = new Worker(profile, root, reports.Add, options: options))
        {
            worker.Start(); Pump(worker, () => worker.GetTail().Contains("temporary disconnect"), "Observe retryable disconnect"); worker.Tick();
            check(reports.Count == 0 && !worker.ObserveStartup().StartupError && worker.GetSnapshot().State.Contains("Retrying"), "Retryable errors show pending recovery without immediate alerts or latched startup failure");
            File.WriteAllText(allow, "yes"); Pump(worker, () => worker.GetTail().Contains("connection restored"), "Observe actual recovery message");
            Thread.Sleep(2200); worker.Tick();
            check(reports.Count == 0 && worker.GetSnapshot().State == "Output active" && !worker.ObserveStartup().StartupError, "Recovery before grace cancels the error report and clears status");
            worker.Stop(); Pump(worker, () => !worker.IsRunning, "Recovered retry worker cleanup");
        }
        reports.Clear(); File.Delete(allow);
        profile = Make("retry-persistent", "import os,time\nwhile not os.path.exists('recover.flag'):\n print('[ERROR] temporary disconnect',flush=True)\n time.sleep(.1)\nprint('connection restored',flush=True)\ntime.sleep(60)\n");
        profile.TransientErrorContains = ["temporary disconnect"]; profile.ErrorRecoveryContains = ["connection restored"];
        options = new MonitorOptions { TransientErrorGraceSeconds = 1 };
        using (var worker = new Worker(profile, root, reports.Add, options: options))
        {
            worker.Start(); Pump(worker, () => reports.Any(r => r.Kind == "Error output observed"), "Persistent retry errors report after grace despite repeated retry output");
            check(worker.IsRunning && worker.ObserveStartup().StartupError, "Persistent retry failure remains visible without killing the process");
            Thread.Sleep(150); worker.Tick(); check(reports.Count == 1, "Persistent retry output does not flood repeated error incidents");
            File.WriteAllText(allow, "yes"); Pump(worker, () => worker.GetTail().Contains("connection restored"), "Persistent retry eventually recovers"); worker.Tick();
            check(!worker.ObserveStartup().StartupError && worker.GetSnapshot().State == "Output active", "Explicit recovery clears a confirmed transient error");
            worker.Stop(); Pump(worker, () => !worker.IsRunning, "Persistent retry worker cleanup");
        }
        reports.Clear();
        profile = Make("quiet-event-bot", "import time\nprint('Bot ready',flush=True)\ntime.sleep(60)\n"); profile.MonitorInactivity = false; profile.UseGlobalRecovery = true;
        var recovery = new RecoverySettings { InactivitySeconds = 5, RestartDelaySeconds = 1 };
        check(profile.GetRecoveryPolicy(recovery).RestartOnInactivity, "Quiet-bot test arms global inactivity recovery before verifying its per-profile opt-out");
        using (var worker = new Worker(profile, root, reports.Add, recovery))
        {
            worker.Start(); Pump(worker, () => worker.GetTail().Contains("Bot ready"), "Quiet bot starts"); Thread.Sleep(5200); worker.Tick();
            check(worker.GetSnapshot().Pid != null && reports.Count == 0 && !worker.ObserveStartup().ProgressOverdue && worker.GetSnapshot().Restarts == 0, "Inactivity-disabled event bots produce no overdue warnings or forced restarts");
            worker.Stop(); Pump(worker, () => !worker.IsRunning, "Quiet bot cleanup");
        }
        reports.Clear();
        profile = Make("real-error", "import time\nprint('[ERROR] invalid credential',flush=True)\nprint('INFO other task completed',flush=True)\ntime.sleep(60)\n");
        using (var worker = new Worker(profile, root, reports.Add))
        {
            worker.Start(); Pump(worker, () => reports.Any(r => r.Kind == "Error output observed"), "Real errors still report immediately");
            check(worker.ObserveStartup().StartupError && worker.GetSnapshot().State == "Error output observed", "Ordinary subsequent output does not conceal an unresolved real error");
            worker.Stop(); Pump(worker, () => !worker.IsRunning, "Real-error worker cleanup");
        }
        reports.Clear(); profile = Make("captured-flood", "for i in range(5000): print('completed-line-' + str(i),flush=True)\n");
        using (var worker = new Worker(profile, root, reports.Add))
        {
            worker.Start(); Pump(worker, () => reports.Any(r => r.Kind == "Process exited"), "Drain disposable high-volume output before producing its exit incident");
            check(worker.GetRecentOutput().Length <= 300 && worker.GetRecentOutput()[^1].Text.Contains("completed-line-4999"), "Structured output stays bounded and retains the final worker line");
            check(reports.Single(r => r.Kind == "Process exited").Tail.Any(line => line.Contains("completed-line-4999")), "Incident tails remain strings containing final drained output");
        }
        var incident = new Incident("fake", "fake", "Synthetic", "Error", "test", DateTimeOffset.UtcNow, [], []);
        options = new MonitorOptions { DiscordRetryDelaySeconds = 10, DiscordMaximumRetryDelaySeconds = 40 };
        check(NotificationQueue.RetryDelay(options, 1, 0) == 10 && NotificationQueue.RetryDelay(options, 2, 0) == 20 && NotificationQueue.RetryDelay(options, 10, 0) == 40, "Discord retry delay starts at the configured value and grows only to its configured cap");
        options.DiscordBackoffEnabled = false;
        check(NotificationQueue.RetryDelay(options, 10, 0) == 10 && NotificationQueue.RetryDelay(options, 10, 120) == 120, "Optional fixed Discord retries still honor longer server Retry-After values");
        reports.Clear(); profile = Make("missing-at-launch", "print('must not run')\n"); profile.UseGlobalRecovery = true; File.Delete(profile.Script);
        using (var worker = new Worker(profile, root, reports.Add, new RecoverySettings { RestartOnInactivity = false, RestartDelaySeconds = 1 }))
        {
            bool rejected = false;
            try { ((IStartupTarget)worker).StartForSequence(recoverLaunchFailure: true); } catch (ArgumentException) { rejected = true; }
            check(rejected && worker.ObserveStartup().RestartPending && reports.Any(r => r.Kind == "Start failed"), "Failed automatic initial launch schedules bounded exit recovery instead of silently remaining stopped");
            worker.Stop(); check(!worker.CanStop, "Explicit Stop cancels recovery after a failed initial launch");
        }
        string queueRoot = Path.Combine(root, "queue"); Directory.CreateDirectory(queueRoot);
        Files.AtomicJson(Path.Combine(queueRoot, "notifications.json"), new[] { new NotificationQueue.Pending { Incident = incident, Attempts = 1, Next = DateTimeOffset.UtcNow.AddSeconds(-1) } });
        using (var queue = new NotificationQueue(queueRoot))
        {
            queue.Dispatch(new Settings { ProtectedWebhook = "unused", Options = new MonitorOptions { DiscordRetryEnabled = false } }).GetAwaiter().GetResult();
            check(queue.Status.Contains("paused") && JsonSerializer.Deserialize<List<NotificationQueue.Pending>>(File.ReadAllText(Path.Combine(queueRoot, "notifications.json")))!.Count == 1, "Disabled Discord retries retain reports without attempting delivery");
            queue.Dispatch(new Settings { ProtectedWebhook = "unused", Options = new MonitorOptions { DiscordMaximumAttempts = 1 } }).GetAwaiter().GetResult();
            check(queue.Status.Contains("limit reached"), "Discord attempt limit pauses exhausted reports");
        }
    }

    internal static int RunBehaviorSuite()
    {
        var checks = new List<string>();
        try
        {
            void Check(bool condition, string name) { if (!condition) throw new Exception(name); checks.Add(name); }
            StartupSequenceTests.Run(Check); RecoveryTests.Run(Check); Run(Check);
            Files.AtomicJson(Path.Combine(AppContext.BaseDirectory, "behavior-test-results.json"), new { passed = true, checks }); return 0;
        }
        catch (Exception ex) { Files.AtomicJson(Path.Combine(AppContext.BaseDirectory, "behavior-test-results.json"), new { passed = false, checks, error = ex.ToString() }); return 1; }
    }
}
