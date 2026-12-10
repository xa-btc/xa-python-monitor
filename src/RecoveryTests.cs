using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace PythonMonitor;

public static class RecoveryTests
{
    public static void Run(Action<bool, string> check)
    {
        var defaults = new Settings();
        check(defaults.Recovery.RestartOnExit && defaults.Recovery.RestartOnInactivity && defaults.Recovery.InactivitySeconds == 7200 && defaults.Recovery.RestartDelaySeconds == 30 && defaults.Recovery.RestartLimit == 3,
            "Global recovery defaults enable crash and two-hour inactivity recovery with bounded backoff");
        var legacy = JsonSerializer.Deserialize<Settings>("{\"Profiles\":[{\"Name\":\"legacy\",\"RestartOnExit\":false,\"RestartOnSilence\":false}]}")!;
        check(legacy.Profiles[0].UseGlobalRecovery && legacy.Profiles[0].GetRecoveryPolicy(legacy.Recovery).RestartOnExit && legacy.Profiles[0].GetRecoveryPolicy(legacy.Recovery).RestartOnInactivity,
            "Existing settings inherit newly enabled global recovery without changing script source");
        var custom = new Profile { UseGlobalRecovery = false, RestartOnExit = false, RestartOnSilence = true, InactivityRestartSeconds = 12000, RestartDelaySeconds = 17, RestartLimit = 2 };
        var roundTrip = JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(custom))!;
        check(roundTrip.GetRecoveryPolicy(defaults.Recovery) == new RecoveryPolicy(false, true, 12000, 17, 2), "Per-profile recovery override persists and replaces every global policy field");
        var invalid = new RecoverySettings { InactivitySeconds = 4 };
        bool rejected = false; try { invalid.Validate(); } catch (ArgumentException) { rejected = true; }
        check(rejected, "Reject inactivity thresholds shorter than five seconds");
        invalid.InactivitySeconds = 604801; rejected = false; try { invalid.Validate(); } catch (ArgumentException) { rejected = true; }
        check(rejected, "Reject inactivity thresholds longer than seven days");
        invalid.InactivitySeconds = 7200; invalid.RestartDelaySeconds = int.MaxValue; rejected = false; try { invalid.Validate(); } catch (ArgumentException) { rejected = true; }
        check(rejected, "Global policy rejects overflow-prone backoff");

        string root = Path.Combine(Path.GetTempPath(), "PythonMonitor-recovery-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string python = Environment.GetEnvironmentVariable("PYTHON_MONITOR_TEST_PYTHON") ?? throw new InvalidOperationException("Set PYTHON_MONITOR_TEST_PYTHON to an isolated test interpreter.");
        Profile Make(string name, string code)
        {
            string path = Path.Combine(root, name + ".py"); File.WriteAllText(path, code);
            return new Profile { Name = name, Python = python, Script = path, WorkingDirectory = root, SilenceSeconds = 5, StartupGraceSeconds = 0 };
        }
        void Pump(Worker worker, Func<bool> done, int seconds = 12)
        {
            var timer = Stopwatch.StartNew();
            while (!done() && timer.Elapsed.TotalSeconds < seconds) { worker.Tick(); Thread.Sleep(20); }
            check(done(), "recovery deadline: " + worker.Profile.Name);
        }
        const string Crash = "raise RuntimeError('synthetic recovery crash')\n";
        const string Quiet = "import time\nprint('boot',flush=True)\ntime.sleep(60)\n";
        var reports = new List<Incident>();

        var global = new RecoverySettings { RestartDelaySeconds = 60 };
        using (var worker = new Worker(Make("global-crash-cancel", Crash), root, reports.Add, global))
        {
            worker.Start(); Pump(worker, () => worker.ObserveStartup().RestartPending);
            check(worker.GetSnapshot().State == "Restart in 60s", "Global crash policy applies despite legacy local recovery switches being false");
            global.RestartOnInactivity = false; worker.Tick();
            check(worker.ObserveStartup().RestartPending, "Disabling inactivity recovery preserves a pending crash recovery");
            global.RestartOnExit = false; worker.Tick();
            check(!worker.IsRunning && !worker.CanStop && !worker.ObserveStartup().RestartPending, "Disabling crash recovery cancels its pending restart");
            global.RestartOnExit = true; worker.Tick();
            check(!worker.CanStop, "Re-enabling global recovery does not resurrect a stopped historical incident");
        }

        var overridden = Make("local-crash-disabled", Crash); overridden.UseGlobalRecovery = false;
        using (var worker = new Worker(overridden, root, _ => { }, new RecoverySettings()))
        {
            worker.Start(); Pump(worker, () => !worker.IsRunning);
            check(!worker.CanStop, "Explicit local recovery disabled overrides enabled global policy");
        }
        overridden = Make("local-crash-enabled", Crash); overridden.UseGlobalRecovery = false; overridden.RestartOnExit = true; overridden.RestartDelaySeconds = 60;
        using (var worker = new Worker(overridden, root, _ => { }, new RecoverySettings { RestartOnExit = false, RestartOnInactivity = false }))
        {
            worker.Start(); Pump(worker, () => worker.ObserveStartup().RestartPending);
            check(worker.CanStop, "Explicit local crash recovery overrides disabled global policy");
            worker.Stop(); worker.Tick();
            check(!worker.CanStop, "Manual Stop clears pending recovery even when its policy remains enabled");
        }

        reports.Clear(); global = new RecoverySettings { InactivitySeconds = 7, RestartDelaySeconds = 60 };
        using (var worker = new Worker(Make("warning-hold-and-cancel", Quiet), root, reports.Add, global))
        {
            using var hold = worker.SuspendAutomaticRecovery();
            worker.Start(); Pump(worker, () => reports.Any(report => report.Kind == "Progress overdue"));
            int? initialPid = worker.GetSnapshot().Pid;
            check(initialPid != null && worker.GetSnapshot().Restarts == 0, "Silence warning precedes the independent inactivity recovery threshold");
            Pump(worker, () => worker.GetSnapshot().State == "Inactivity recovery paused");
            check(worker.GetSnapshot().Pid == initialPid && reports.Count(report => report.Kind == "Progress overdue") == 1, "Confirmation hold prevents inactivity termination after the warning is latched");
            hold.Dispose(); worker.Tick(); Pump(worker, () => worker.ObserveStartup().RestartPending);
            check(!worker.IsRunning, "Releasing hold permits overdue inactivity termination and waits for process cleanup");
            global.RestartOnExit = false; worker.Tick();
            check(worker.ObserveStartup().RestartPending, "Inactivity recovery is independent of the crash recovery switch");
            global.RestartOnInactivity = false; worker.Tick();
            check(!worker.CanStop && !worker.ObserveStartup().RestartPending, "Disabling inactivity recovery cancels its pending replacement");
        }

        reports.Clear(); global = new RecoverySettings { RestartOnExit = false, RestartOnInactivity = false, InactivitySeconds = 5, RestartDelaySeconds = 1, RestartLimit = 1 };
        using (var worker = new Worker(Make("warning-then-enable", Quiet), root, reports.Add, global))
        {
            worker.Start(); Pump(worker, () => reports.Any(report => report.Kind == "Progress overdue"));
            long generation = worker.ObserveStartup().Generation;
            check(worker.GetSnapshot().Pid != null && !worker.ObserveStartup().RestartPending, "Disabled inactivity recovery leaves an overdue worker running");
            global.RestartOnInactivity = true;
            Pump(worker, () => worker.ObserveStartup().Generation > generation);
            check(worker.IsRunning && worker.GetSnapshot().Restarts == 1, "Enabling inactivity recovery after an earlier warning starts exactly one replacement");
            Pump(worker, () => worker.GetSnapshot().State == "Recovery budget exhausted • still running");
            check(worker.GetSnapshot().Pid != null && worker.GetSnapshot().Restarts == 1 && worker.ObserveStartup().Generation == generation + 1, "Exhausted inactivity budget preserves the current worker and prevents restart loops");
            worker.Stop(); Pump(worker, () => !worker.IsRunning); worker.Tick();
            check(!worker.CanStop && !worker.ObserveStartup().RestartPending, "Manual Stop after automatic recovery never schedules another restart");
        }

        reports.Clear(); global = new RecoverySettings { RestartDelaySeconds = 1, RestartLimit = 2 };
        var failedLaunch = Make("failed-auto-launch-budget", Crash);
        using (var worker = new Worker(failedLaunch, root, reports.Add, global))
        {
            worker.Start(); Pump(worker, () => worker.ObserveStartup().RestartPending);
            File.Delete(failedLaunch.Script);
            Pump(worker, () => reports.Any(report => report.Kind == "Restart failed"));
            check(worker.GetSnapshot().Restarts == 1 && worker.GetSnapshot().State == "Restart in 2s", "Failed automatic launch consumes an attempt and increases backoff");
            Pump(worker, () => worker.GetSnapshot().State == "Restart limit reached");
            check(worker.GetSnapshot().Restarts == 2 && reports.Count(report => report.Kind == "Restart failed") == 2 && !worker.CanStop, "Repeated failed automatic launches stop at the hourly budget");
        }

        reports.Clear();
        using (var worker = new Worker(Make("global-error-is-not-crash", "import time\nprint('[ERROR] synthetic live error',flush=True)\ntime.sleep(60)\n"), root, reports.Add))
        {
            worker.Start(); Pump(worker, () => reports.Any(report => report.Kind == "Error output observed"));
            check(worker.GetSnapshot().Pid != null && worker.GetSnapshot().Restarts == 0 && !worker.ObserveStartup().RestartPending, "Error output alone does not restart a running script under enabled global defaults");
            worker.Stop(); Pump(worker, () => !worker.IsRunning);
            check(reports.All(report => report.Kind != "Process exited") && !worker.CanStop, "Manual Stop under global defaults reports no crash and leaves no recovery pending");
        }
    }
}
