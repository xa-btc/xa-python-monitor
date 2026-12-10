using System.Diagnostics;
using System.IO;

namespace PythonMonitor;

internal static class ShutdownTests
{
    internal static int RunForcedHost(string[] args)
    {
        if (args.Length != 2) return 2;
        string root = Path.GetFullPath(args[1]);
        if (Path.GetDirectoryName(root) != Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar) || !Path.GetFileName(root).StartsWith("PythonMonitor-shutdown-", StringComparison.Ordinal)) return 2;
        string script = Path.Combine(root, "forced-worker.py");
        File.WriteAllText(script, """
            import json, os, subprocess, sys, time
            child = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(120)"])
            with open("forced-owned.tmp", "w") as handle:
                json.dump([os.getpid(), child.pid], handle)
            os.replace("forced-owned.tmp", "forced-owned.json")
            try:
                while True:
                    time.sleep(.1)
            finally:
                with open("forced-clean.flag", "w") as handle:
                    handle.write("cleanup")
            """);
        using var worker = new Worker(new Profile { Python = Environment.GetEnvironmentVariable("PYTHON_MONITOR_TEST_PYTHON")!, Script = script, WorkingDirectory = root, MonitorInactivity = false }, root, _ => { });
        worker.Start(); while (true) { worker.Tick(); Thread.Sleep(20); }
    }

    internal static int Run()
    {
        var checks = new List<string>();
        void Check(bool value, string name) { if (!value) throw new InvalidOperationException(name); checks.Add(name); }
        string root = Path.Combine(Path.GetTempPath(), "PythonMonitor-shutdown-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        string python = Environment.GetEnvironmentVariable("PYTHON_MONITOR_TEST_PYTHON") ?? "";
        Profile Make(string name, string code)
        {
            string folder = Path.Combine(root, name); Directory.CreateDirectory(folder); string script = Path.Combine(folder, "worker.py"); File.WriteAllText(script, code);
            return new Profile { Name = name, Python = python, Script = script, WorkingDirectory = folder, MonitorInactivity = false, UseGlobalRecovery = true, ErrorContains = ["Traceback (most recent call last):", "[ERROR]"] };
        }
        void Pump(Worker worker, Func<bool> done, string name)
        {
            var timer = Stopwatch.StartNew();
            do { worker.Tick(); if (done()) break; Thread.Sleep(20); } while (timer.Elapsed.TotalSeconds < 8);
            Check(done(), name);
        }
        const string clean = "import time,ctypes,sqlite3\nwindow=ctypes.windll.kernel32.GetConsoleWindow()\nprint('console-exists='+str(int(bool(window))),flush=True)\nprint('console-visible='+str(int(bool(ctypes.windll.user32.IsWindowVisible(window)))),flush=True)\ndb=sqlite3.connect('state.db')\ndb.execute('create table if not exists events(value text)')\nprint('READY',flush=True)\ntry:\n while True: time.sleep(.05)\nfinally:\n time.sleep(.15)\n db.execute(\"insert into events values('clean shutdown')\")\n db.commit()\n db.close()\n open('clean.flag','w').write('committed and closed')\n print('CLEANUP FINISHED',flush=True)\n";
        try
        {
            var reports = new List<Incident>();
            using var first = new Worker(Make("clean", clean), root, reports.Add);
            using var second = new Worker(Make("untouched", "import time\nprint('READY',flush=True)\nwhile True:\n print('heartbeat',flush=True)\n time.sleep(.1)\n"), root, reports.Add);
            first.Start(); second.Start();
            Pump(first, () => first.GetTail().Contains("READY"), "Disposable cleanup worker ready");
            Pump(second, () => second.GetTail().Contains("READY"), "Independent worker ready");
            Check(first.GetTail().Contains("console-exists=1") && first.GetTail().Contains("console-visible=0"), "Worker has an isolated hidden console for cooperative Python interruption");
            int secondPid = second.GetSnapshot().Pid!.Value;
            var remaining = ShutdownCoordinator.RequestAsync([first], 5).GetAwaiter().GetResult();
            Check(remaining.Length == 0 && !first.IsRunning, "Graceful request waits until the script exits and output drains");
            Check(File.ReadAllText(Path.Combine(first.Profile.WorkingDirectory, "clean.flag")) == "committed and closed" && first.GetTail().Contains("CLEANUP FINISHED"), "Python finally commits its database, closes it and preserves final captured output");
            Check(second.IsRunning && second.GetSnapshot().Pid == secondPid, "Shutdown signal leaves a different script and its console untouched");
            Check(reports.Count == 0 && !first.CanStop && first.GetSnapshot().Restarts == 0, "Intentional KeyboardInterrupt creates no false crash/error report or automatic replacement");

            using var ignore = new Worker(Make("ignore", "import signal,time\nsignal.signal(signal.SIGINT,signal.SIG_IGN)\nprint('READY',flush=True)\nwhile True: time.sleep(.05)\n"), root, reports.Add);
            ignore.Start(); Pump(ignore, () => ignore.GetTail().Contains("READY"), "Shutdown-ignoring disposable worker ready");
            int ignorePid = ignore.GetSnapshot().Pid!.Value;
            remaining = ShutdownCoordinator.RequestAsync([ignore], 1).GetAwaiter().GetResult();
            Check(remaining.SequenceEqual([ignore]) && ignore.IsRunning && ignore.GetSnapshot().Pid == ignorePid, "Expired grace period returns the still-running worker without forcibly terminating it");
            Check(ignore.GetSnapshot().Restarts == 0 && second.IsRunning, "Shutdown timeout does not restart a worker or affect another script");
            ignore.Stop(); Pump(ignore, () => !ignore.IsRunning, "Explicitly forced disposable worker cleanup");
            second.Stop(); Pump(second, () => !second.IsRunning, "Independent disposable worker cleanup");

            using var bulkA = new Worker(Make("bulk-a", clean), root, reports.Add);
            using var bulkB = new Worker(Make("bulk-b", clean), root, reports.Add);
            bulkA.Start(); bulkB.Start();
            Pump(bulkA, () => bulkA.GetTail().Contains("READY"), "Bulk worker A ready"); Pump(bulkB, () => bulkB.GetTail().Contains("READY"), "Bulk worker B ready");
            remaining = ShutdownCoordinator.RequestAsync([bulkA, bulkB], 5).GetAwaiter().GetResult();
            Check(remaining.Length == 0 && File.Exists(Path.Combine(bulkA.Profile.WorkingDirectory, "clean.flag")) && File.Exists(Path.Combine(bulkB.Profile.WorkingDirectory, "clean.flag")), "Bulk shutdown lets independent scripts complete their own cleanup");
            Check(new MonitorOptions().ShutdownGraceSeconds == 60, "Default graceful shutdown wait is sixty seconds");
            new MonitorOptions { ShutdownGraceSeconds = 0 }.Validate();
            bool invalid = false; try { new MonitorOptions { ShutdownGraceSeconds = 601 }.Validate(); } catch (ArgumentException) { invalid = true; }
            Check(invalid, "Shutdown wait is optional and rejects out-of-range settings");

            using var shared = new Worker(Make("shared", clean), root, reports.Add); shared.Start();
            Pump(shared, () => shared.GetTail().Contains("READY"), "Shared-console guard worker ready");
            string attached = Path.Combine(root, "attached.flag");
            var externalInfo = new ProcessStartInfo(python) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            foreach (string arg in new[] { "-c", "import ctypes,sys,time\nctypes.windll.kernel32.FreeConsole()\nassert ctypes.windll.kernel32.AttachConsole(int(sys.argv[1]))\nopen(sys.argv[2],'w').write('attached')\ntime.sleep(120)\n", shared.GetSnapshot().Pid!.Value.ToString(), attached }) externalInfo.ArgumentList.Add(arg);
            using (var external = Process.Start(externalInfo)!)
            {
                try
                {
                    var clock = Stopwatch.StartNew(); while (!File.Exists(attached) && clock.Elapsed.TotalSeconds < 5) Thread.Sleep(20);
                    Check(File.Exists(attached), "Unowned disposable console client attached for isolation check");
                    remaining = ShutdownCoordinator.RequestAsync([shared], 1).GetAwaiter().GetResult();
                    Check(remaining.Length == 1 && shared.IsRunning && !external.HasExited && shared.GetTail().Contains("shared with an unrelated process"), "Graceful shutdown refuses a shared console without signaling an unowned process");
                }
                finally { if (!external.HasExited) { external.Kill(); external.WaitForExit(5000); } }
            }
            shared.Stop(); Pump(shared, () => !shared.IsRunning, "Shared-console guard worker cleanup");

            var hostInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            hostInfo.ArgumentList.Add("--shutdown-forced-host-test"); hostInfo.ArgumentList.Add(root);
            using (var host = Process.Start(hostInfo)!)
            {
                try
                {
                    var clock = Stopwatch.StartNew(); string idsPath = Path.Combine(root, "forced-owned.json");
                    while (!File.Exists(idsPath) && clock.Elapsed.TotalSeconds < 8) Thread.Sleep(20);
                    Check(File.Exists(idsPath), "Disposable supervisor established its owned script and descendant");
                    int[] ids = System.Text.Json.JsonSerializer.Deserialize<int[]>(File.ReadAllText(idsPath))!;
                    using var owned = Process.GetProcessById(ids[0]); using var descendant = Process.GetProcessById(ids[1]);
                    host.Kill(); host.WaitForExit(5000); clock.Restart();
                    while ((!owned.HasExited || !descendant.HasExited) && clock.Elapsed.TotalSeconds < 5) Thread.Sleep(20);
                    Check(owned.HasExited && descendant.HasExited, "Abrupt supervisor termination closes its private jobs and leaves no owned orphan processes");
                    Check(!File.Exists(Path.Combine(root, "forced-clean.flag")), "Forced supervisor termination bypasses script cleanup and cannot be represented as graceful");
                }
                finally { if (!host.HasExited) { host.Kill(true); host.WaitForExit(5000); } }
            }
            Files.AtomicJson(Path.Combine(AppContext.BaseDirectory, "shutdown-test-results.json"), new { passed = true, checks }); return 0;
        }
        catch (Exception ex) { Files.AtomicJson(Path.Combine(AppContext.BaseDirectory, "shutdown-test-results.json"), new { passed = false, checks, error = ex.ToString(), root }); return 1; }
    }
}
