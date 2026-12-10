using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace PythonMonitor;

public static class StartupSequenceTests
{
    private sealed class FakeWorker(Profile profile) : IStartupTarget
    {
        public Profile Profile { get; } = profile;
        public StartupObservation State { get; set; }
        public int Starts { get; private set; }
        public bool RejectStart { get; set; }
        public StartupObservation ObserveStartup() => State;
        public void StartForSequence(bool recoverLaunchFailure = false)
        {
            if (RejectStart) throw new IOException("Synthetic launch failure");
            if (State.HasProcess) throw new InvalidOperationException("Duplicate launch");
            Starts++;
            State = new(State.Generation + 1, true, true, false, false, false, false, false, false);
        }
        public void Ready() => State = State with { HasReadyOutput = true, ReadyStable = true };
    }

    public static void Run(Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "PythonMonitor-sequence-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string script = Path.Combine(root, "fake.py");
        File.WriteAllText(script, "# Queue tests never execute this file.\n");
        FakeWorker Make(string name) => new(new Profile { Name = name, Python = Environment.ProcessPath!, Script = script, WorkingDirectory = root, StartupReadyContains = ["READY"], StartupTimeoutSeconds = 5 });
        double now = 0;
        var first = Make("first"); var second = Make("second");
        var sequence = new StartupSequence(() => now);
        sequence.BeginTargets([first, second]);
        check(sequence.IsActive && first.Starts == 0 && second.Starts == 0, "Start All preflight launches no processes");
        sequence.Tick();
        check(first.Starts == 1 && second.Starts == 0 && sequence.CurrentWorkerId == first.Profile.Id, "Start All starts only first profile in table order");
        first.State = first.State with { HasReadyOutput = true, ReadyStable = false };
        sequence.Tick();
        check(second.Starts == 0 && sequence.CurrentWorkerId == first.Profile.Id, "Readiness must survive its stable interval");
        first.Ready(); sequence.Tick();
        check(second.Starts == 0 && sequence.CurrentWorkerId == second.Profile.Id, "Next launch is deferred until a later tick");
        sequence.Tick(); second.Ready(); sequence.Tick();
        check(!sequence.IsActive && first.Starts == 1 && second.Starts == 1 && sequence.Status.Contains("complete"), "Ordered startup completes without duplicate starts");

        first = Make("preflight-first"); second = Make("missing-marker"); second.Profile.StartupReadyContains = [];
        sequence = new StartupSequence(() => now);
        bool rejected = false; try { sequence.BeginTargets([first, second]); } catch (InvalidOperationException) { rejected = true; }
        check(rejected && first.Starts == 0 && !sequence.IsActive, "Missing readiness configuration rejects whole queue before launch");
        second.Profile.ProgressContains = "completed";
        sequence.BeginTargets([first, second]);
        check(sequence.IsActive && second.Profile.GetStartupReadyMarkers().SequenceEqual(["completed"]), "Explicit Progress text supplies fallback readiness marker");
        sequence.Cancel("test"); second.Profile.StartupTimeoutSeconds = 4; rejected = false;
        try { sequence.BeginTargets([first, second]); } catch (InvalidOperationException) { rejected = true; }
        check(rejected && first.Starts == 0, "All profile settings are validated before any launch");

        first = Make("timeout-first"); second = Make("timeout-next"); now = 0;
        sequence = new StartupSequence(() => now); sequence.BeginTargets([first, second]); sequence.Tick(); now = 5; sequence.Tick();
        check(!sequence.IsActive && sequence.Status.Contains("timed out") && second.Starts == 0 && first.State.IsAlive, "Timeout halts queue without killing already-started worker");

        first = Make("cancel-first"); second = Make("cancel-next"); now = 0;
        sequence = new StartupSequence(() => now); sequence.BeginTargets([first, second]); sequence.Tick(); sequence.Cancel("manual stop"); first.Ready(); sequence.Tick();
        check(!sequence.IsActive && first.State.IsAlive && second.Starts == 0, "Cancel prevents remaining launches and leaves existing workers untouched");

        first = Make("already-running"); second = Make("after-running"); first.StartForSequence();
        sequence = new StartupSequence(() => now); sequence.BeginTargets([first, second]); sequence.Tick(); sequence.Tick();
        check(first.Starts == 1 && second.Starts == 0, "Already-running process still needs readiness and is never relaunched");
        first.Ready(); sequence.Tick(); sequence.Tick();
        check(second.Starts == 1 && first.Starts == 1, "Current-instance readiness accepts an already-running worker");
        first.State = first.State with { Generation = first.State.Generation + 1 };
        sequence.Tick();
        check(!sequence.IsActive && sequence.Status.Contains("instance changed"), "Recovered replacement of an earlier worker cannot inherit readiness");

        foreach (string kind in new[] { "error", "exit", "overdue", "recovery" })
        {
            first = Make("fault-" + kind); second = Make("must-not-launch-" + kind);
            sequence = new StartupSequence(() => now); sequence.BeginTargets([first, second]); sequence.Tick(); first.Ready(); sequence.Tick();
            first.State = kind switch
            {
                "error" => first.State with { StartupError = true },
                "exit" => first.State with { IsAlive = false },
                "overdue" => first.State with { ProgressOverdue = true },
                _ => first.State with { HasProcess = false, IsAlive = false, RestartPending = true }
            };
            sequence.Tick();
            check(!sequence.IsActive && second.Starts == 0, "Previously-ready " + kind + " stops remaining queue");
        }

        first = Make("error-while-waiting"); second = Make("after-error");
        sequence = new StartupSequence(() => now); sequence.BeginTargets([first, second]); sequence.Tick(); first.State = first.State with { StartupError = true, HasReadyOutput = true, ReadyStable = true }; sequence.Tick();
        check(!sequence.IsActive && second.Starts == 0, "Error takes precedence over matching readiness");

        first = Make("failed-start"); first.RejectStart = true; second = Make("after-launch-failure");
        sequence = new StartupSequence(() => now); sequence.BeginTargets([first, second]); sequence.Tick();
        check(!sequence.IsActive && second.Starts == 0 && sequence.Status.Contains("Could not start"), "Launch failure halts queue");

        first = Make("duplicate-profile"); sequence = new StartupSequence(() => now); rejected = false;
        try { sequence.BeginTargets([first, first]); } catch (InvalidOperationException) { rejected = true; }
        check(rejected && first.Starts == 0, "Duplicate profile IDs are rejected before startup");

        first = Make("pending-restart"); first.State = first.State with { RestartPending = true };
        sequence = new StartupSequence(() => now); rejected = false;
        try { sequence.BeginTargets([first]); } catch (InvalidOperationException) { rejected = true; }
        check(rejected && first.Starts == 0, "Pending automatic recovery cannot race Start All");

        first = Make("stagger-first"); second = Make("stagger-second");
        first.Profile.StartupReadyContains = []; second.Profile.StartupReadyContains = [];
        now = 0; sequence = new StartupSequence(() => now);
        sequence.BeginStaggeredTargets([first, second], new MonitorOptions { AutoStartInitialDelaySeconds = 2, AutoStartDelaySeconds = 3 });
        sequence.Tick(); check(first.Starts == 0, "Automatic startup honors the initial delay");
        now = 2; sequence.Tick(); check(first.Starts == 1 && second.Starts == 0, "Staggered startup launches only the first selected worker without requiring stdout readiness");
        now = 4.999; sequence.Tick(); check(second.Starts == 0, "Configured startup gap prevents premature second launch");
        now = 5; sequence.Tick(); check(second.Starts == 1 && !sequence.IsActive, "Second staggered launch occurs after the configured gap");

        first = Make("failed-auto"); first.RejectStart = true; second = Make("independent-auto"); now = 0;
        sequence = new StartupSequence(() => now); sequence.BeginStaggeredTargets([first, second], new MonitorOptions { AutoStartDelaySeconds = 0 });
        sequence.Tick(); check(second.Starts == 0, "Zero delay still defers each launch to a separate tick");
        sequence.Tick(); check(second.Starts == 1 && sequence.Status.Contains("launch failures: 1"), "A failed automatic launch is reported while independent scripts still start");

        first = Make("already-running-auto"); first.StartForSequence(); second = Make("recovering-auto"); second.State = second.State with { RestartPending = true };
        sequence = new StartupSequence(() => now); sequence.BeginStaggeredTargets([first, second], new MonitorOptions { AutoStartDelaySeconds = 0 });
        sequence.Tick(); sequence.Tick(); check(first.Starts == 1 && second.Starts == 0, "Auto start skips running and recovering workers without duplicate launches");

        first = Make("cancel-auto"); second = Make("cancel-next-auto"); sequence = new StartupSequence(() => now);
        sequence.BeginStaggeredTargets([first, second], new MonitorOptions()); sequence.Tick(); sequence.Cancel("test"); now += 10; sequence.Tick();
        check(first.Starts == 1 && second.Starts == 0 && first.State.IsAlive, "Cancel during a staggered delay prevents queued launches without stopping workers");

        first = Make("instance-reset"); second = Make("after-instance-reset");
        sequence = new StartupSequence(() => now); sequence.BeginTargets([first, second]); sequence.Tick();
        first.State = first.State with { Generation = first.State.Generation + 1, HasReadyOutput = true, ReadyStable = true }; sequence.Tick();
        check(!sequence.IsActive && second.Starts == 0, "Replacement during readiness wait halts the sequence");

        first = Make("persisted-settings"); first.Profile.StartupReadyContains = ["connected", "cycle completed"]; first.Profile.StartupTimeoutSeconds = 321;
        var saved = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(new Settings { Profiles = [first.Profile], OutputExpanded = false }))!;
        check(!saved.OutputExpanded && saved.Profiles[0].StartupTimeoutSeconds == 321 && saved.Profiles[0].StartupReadyContains.SequenceEqual(first.Profile.StartupReadyContains), "Readiness and output-collapse settings persist");
        var legacy = JsonSerializer.Deserialize<Settings>("{\"Profiles\":[{\"Name\":\"legacy\"}]}")!;
        check(legacy.OutputExpanded && legacy.Profiles[0].StartupReadyContains.Count == 0 && legacy.Profiles[0].StartupTimeoutSeconds == 180, "Legacy settings load safe readiness and expanded-output defaults");

        RunWorkerChecks(root, check);
    }

    private static void RunWorkerChecks(string root, Action<bool, string> check)
    {
        string python = Environment.GetEnvironmentVariable("PYTHON_MONITOR_TEST_PYTHON") ?? throw new InvalidOperationException("Set PYTHON_MONITOR_TEST_PYTHON to the isolated test interpreter.");
        Profile Make(string name, string code)
        {
            string file = Path.Combine(root, name + ".py"); File.WriteAllText(file, code);
            return new Profile { Name = name, Python = python, Script = file, WorkingDirectory = root, StartupReadyContains = ["READY"], StartupGraceSeconds = 0, SilenceSeconds = 60, UseGlobalRecovery = false };
        }
        void Pump(Worker worker, Func<bool> done)
        {
            var timer = Stopwatch.StartNew();
            while (!done() && timer.Elapsed.TotalSeconds < 8) { worker.Tick(); Thread.Sleep(20); }
            check(done(), "readiness deadline: " + worker.Profile.Name);
        }
        string stdoutGate = Path.Combine(root, "allow-stdout.flag");
        var profile = Make("stdout-readiness", "import os,sys,time\nprint('READY stderr',file=sys.stderr,flush=True)\nwhile not os.path.exists(" + JsonSerializer.Serialize(stdoutGate) + "):\n    time.sleep(0.01)\nprint('READY stdout',flush=True)\ntime.sleep(60)\n");
        using (var worker = new Worker(profile, root, _ => { }))
        {
            worker.Start(); Pump(worker, () => worker.GetTail().Contains("READY stderr"));
            check(!worker.ObserveStartup().HasReadyOutput, "stderr output cannot establish startup readiness");
            File.WriteAllText(stdoutGate, "continue");
            Pump(worker, () => worker.ObserveStartup().HasReadyOutput);
            check(!worker.ObserveStartup().ReadyStable, "Matching stdout starts a real two-second stability interval");
            Pump(worker, () => worker.ObserveStartup().ReadyStable);
            long generation = worker.ObserveStartup().Generation;
            worker.Stop(); Pump(worker, () => !worker.IsRunning);
            File.WriteAllText(profile.Script, "import time\nprint('ordinary output',flush=True)\ntime.sleep(60)\n");
            worker.Start(); Pump(worker, () => worker.GetTail().Contains("ordinary output"));
            check(worker.ObserveStartup().Generation > generation && !worker.ObserveStartup().HasReadyOutput, "New Worker instance discards previous readiness evidence");
            worker.Stop(); Pump(worker, () => !worker.IsRunning);
        }
        profile = Make("error-readiness", "import time\nprint('[ERROR] READY',flush=True)\nprint('READY',flush=True)\ntime.sleep(60)\n");
        profile.ProgressContains = "READY";
        using (var worker = new Worker(profile, root, _ => { }))
        {
            worker.Start(); Pump(worker, () => worker.ObserveStartup().StartupError);
            check(!worker.ObserveStartup().HasReadyOutput, "Configured error remains startup failure even when later output matches progress");
            worker.Stop(); Pump(worker, () => !worker.IsRunning);
        }
        profile = Make("cancel-restart", "raise RuntimeError('synthetic exit')\n"); profile.RestartOnExit = true; profile.RestartDelaySeconds = 60;
        using (var worker = new Worker(profile, root, _ => { }))
        {
            worker.Start(); Pump(worker, () => !worker.IsRunning && worker.CanStop);
            check(worker.ObserveStartup().RestartPending, "Pending recovery remains stoppable after process cleanup");
            worker.Stop();
            check(!worker.CanStop && !worker.ObserveStartup().RestartPending, "Stop cancels pending automatic restart");
        }
        profile = Make("held-restart", "raise RuntimeError('synthetic held recovery')\n"); profile.RestartOnExit = true; profile.RestartDelaySeconds = 1;
        using (var worker = new Worker(profile, root, _ => { }))
        {
            using var firstHold = worker.SuspendAutomaticRecovery();
            using var secondHold = worker.SuspendAutomaticRecovery();
            worker.Start(); Pump(worker, () => !worker.IsRunning && worker.CanStop);
            long generation = worker.ObserveStartup().Generation;
            Thread.Sleep(1200); worker.Tick();
            check(!worker.IsRunning && worker.ObserveStartup().RestartPending && worker.ObserveStartup().Generation == generation, "Recovery hold permits exit cleanup but blocks due automatic launch");
            firstHold.Dispose(); firstHold.Dispose(); worker.Tick();
            check(!worker.IsRunning && worker.ObserveStartup().RestartPending, "Nested recovery holds are independent and disposal is idempotent");
            worker.Stop(); secondHold.Dispose(); worker.Tick();
            check(!worker.IsRunning && !worker.CanStop && worker.ObserveStartup().Generation == generation, "Stop during confirmation hold cancels pending restart permanently");
        }
        profile = Make("released-restart", "raise RuntimeError('synthetic resumed recovery')\n"); profile.RestartOnExit = true; profile.RestartDelaySeconds = 1;
        using (var worker = new Worker(profile, root, _ => { }))
        {
            using var hold = worker.SuspendAutomaticRecovery();
            worker.Start(); Pump(worker, () => !worker.IsRunning && worker.CanStop);
            long generation = worker.ObserveStartup().Generation;
            Thread.Sleep(1200); worker.Tick(); hold.Dispose(); worker.Tick();
            check(worker.ObserveStartup().Generation > generation, "Releasing a confirmation hold resumes due configured recovery");
            worker.Stop(); Pump(worker, () => !worker.IsRunning);
        }
    }
}
