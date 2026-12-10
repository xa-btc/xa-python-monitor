using System.Diagnostics;
using System.Windows;

namespace PythonMonitor;

public sealed partial class MainWindow
{
    private bool shutdownInProgress;
    private string shutdownStatus = "";
    private void RequireNotShuttingDown() { if (shutdownInProgress) throw new InvalidOperationException("Wait for the current shutdown request to finish."); }

    private void BeginShutdown(Worker[] targets, bool exitAfter) => _ = RunShutdownAsync(targets, exitAfter);

    private async Task RunShutdownAsync(Worker[] targets, bool exitAfter, Func<string, string, MessageBoxImage, bool>? confirmation = null)
    {
        if (shutdownInProgress) return;
        shutdownInProgress = true; interactionDepth++;
        startup.Cancel("Startup sequence canceled by shutdown.");
        var holds = targets.Select(worker => worker.SuspendAutomaticRecovery()).ToArray();
        try
        {
            confirmation ??= (message, title, image) => System.Windows.MessageBox.Show(this, message, title, MessageBoxButton.YesNo, image) == MessageBoxResult.Yes;
            RefreshRows();
            if (targets.Any(worker => worker.CanStop) && !confirmation(
                (exitAfter ? "Exit XA Python Monitor and request shutdown of its scripts?" : "Request shutdown of the selected script(s)?") +
                $"\n\nScripts get up to {settings.Options.ShutdownGraceSeconds} seconds to clean up. You will be asked before any forced termination.",
                exitAfter ? "Exit XA Python Monitor" : "Stop scripts", MessageBoxImage.Question)) return;
            var remaining = await ShutdownCoordinator.RequestAsync(targets, settings.Options.ShutdownGraceSeconds, count =>
            {
                shutdownStatus = $"Shutting down • waiting for {count} script(s) to finish cleanup…"; RefreshRows();
            });
            if (remaining.Length > 0)
            {
                shutdownStatus = "Shutdown needs attention • some scripts are still running"; RefreshRows(); ShowWindow();
                string names = string.Join("\n", remaining.Select(worker => worker.Profile.Name));
                if (!confirmation(
                    "These scripts have not finished shutting down:\n\n" + names +
                    "\n\nForce stop them? This can interrupt writes and skip their cleanup. Choose No to keep the monitor open and allow more time.",
                    "Force stop remaining scripts?", MessageBoxImage.Warning)) return;
                foreach (var worker in remaining) worker.Stop();
                var clock = Stopwatch.StartNew();
                while (remaining.Any(worker => worker.CanStop) && clock.Elapsed.TotalSeconds < settings.Options.ShutdownForceWaitSeconds)
                {
                    foreach (var worker in remaining) worker.Tick();
                    await Task.Delay(50);
                }
                if (remaining.Any(worker => worker.CanStop)) throw new InvalidOperationException("Process cleanup has not completed. The monitor will remain open.");
            }
            if (exitAfter) CompleteQuit();
        }
        catch (Exception ex) { monitorIssue = "Shutdown did not complete: " + Files.Redact(ex.Message); ShowWindow(); }
        finally
        {
            foreach (var hold in holds) hold.Dispose();
            interactionDepth--; shutdownInProgress = false; shutdownStatus = "";
            if (!quitting) RefreshRows();
        }
    }

    private void CompleteQuit()
    {
        if (workers.Any(worker => worker.CanStop)) throw new InvalidOperationException("Scripts are still running; shutdown was not completed.");
        Save(); timer.Stop(); localApi?.Dispose(); CloseOutputWindows(); outputFollower.Dispose();
        foreach (var worker in workers) worker.Dispose();
        notifications.Dispose(); tray.Dispose(); trayIcon.Dispose(); quitting = true; Close();
    }
}
