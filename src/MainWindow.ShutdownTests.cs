using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace PythonMonitor;

public sealed partial class MainWindow
{
    private void VerifyShutdownUi(Action<bool, string> check)
    {
        string folder = Path.Combine(App.DataRoot, "shutdown-ui"); Directory.CreateDirectory(folder);
        string script = Path.Combine(folder, "worker.py");
        File.WriteAllText(script, "import signal,time\nsignal.signal(signal.SIGINT,signal.SIG_IGN)\nprint('READY',flush=True)\nwhile True: time.sleep(.05)\n");
        var profile = new Profile { Name = "Shutdown UI check", Python = Environment.GetEnvironmentVariable("PYTHON_MONITOR_TEST_PYTHON")!, Script = script, WorkingDirectory = folder, MonitorInactivity = false };
        SaveNewProfile(profile); var worker = workers.Last(); worker.Start();
        void Pump()
        { worker.Tick(); RefreshRows(); Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); }
        var clock = Stopwatch.StartNew(); while (!worker.GetTail().Contains("READY") && clock.Elapsed.TotalSeconds < 5) { Pump(); Thread.Sleep(20); }
        check(worker.GetTail().Contains("READY"), "Disposable shutdown UI worker ready");
        int pid = worker.GetSnapshot().Pid!.Value;
        Close(); Pump();
        check(!IsVisible && worker.IsRunning && worker.GetSnapshot().Pid == pid, "Window X and ordinary WM_CLOSE hide to tray without terminating owned scripts"); Show();
        bool guarded = false; try { CompleteQuit(); } catch (InvalidOperationException) { guarded = true; }
        check(guarded && worker.IsRunning, "Final application cleanup refuses to dispose running workers");
        Task cancelled = RunShutdownAsync([worker], true, (_, _, _) => false); cancelled.GetAwaiter().GetResult();
        check(!shutdownInProgress && worker.IsRunning && worker.GetSnapshot().Pid == pid, "Declining initial Exit confirmation leaves the monitor and script running");
        int previous = settings.Options.ShutdownGraceSeconds; settings.Options.ShutdownGraceSeconds = 1;
        int confirmations = 0;
        Task shutdown = RunShutdownAsync([worker], true, (_, _, _) => ++confirmations == 1);
        check(shutdownInProgress && !startEnabled.IsEnabled && !stopAll.IsEnabled && rows.All(row => !row.CanStart && !row.CanStop && !row.CanToggleAutoStart), "Shutdown disables conflicting UI process/startup controls while cleanup is pending");
        bool apiBlocked = false;
        try { using var body = JsonDocument.Parse("{}"); HandleApi("PUT", "/api/v1/options", body.RootElement); } catch (ApiException ex) { apiBlocked = ex.Status == 409; }
        check(apiBlocked, "Conflicting API mutations are rejected while shutdown is in progress");
        var frame = new DispatcherFrame(); _ = shutdown.ContinueWith(_ => Dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
        Dispatcher.PushFrame(frame); shutdown.GetAwaiter().GetResult();
        settings.Options.ShutdownGraceSeconds = previous; RefreshRows();
        check(confirmations == 2 && !quitting && !shutdownInProgress && IsVisible && worker.IsRunning && worker.GetSnapshot().Pid == pid, "Declining force after timeout cancels Exit and preserves the still-running script");
        worker.Stop(); clock.Restart(); while (worker.IsRunning && clock.Elapsed.TotalSeconds < 5) { Pump(); Thread.Sleep(20); }
        check(!worker.IsRunning, "Disposable shutdown UI worker forced cleanup only when explicitly requested by the test");
        DeleteProfile(worker); RefreshRows();
    }
}
