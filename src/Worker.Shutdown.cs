namespace PythonMonitor;

public sealed partial class Worker
{
    internal async Task RequestShutdownAsync()
    {
        int pid; long created; ProcessJob ownedJob;
        lock (gate)
        {
            ClearPendingRecovery(); inactivityRecovery = false;
            // A second interrupt can itself interrupt a script's finally/cleanup block.
            if (stopRequested) return;
            stopRequested = true;
            if (process == null) { state = "Stopped"; return; }
            if (process.HasExited) return;
            pid = process.Id; created = process.StartTime.ToUniversalTime().ToFileTimeUtc(); ownedJob = job!;
            state = "Stopping • cleanup requested"; AddLine("monitor", "Graceful shutdown requested. Waiting for script cleanup; no forced termination yet.");
        }
        string result;
        try { result = await ConsoleShutdown.RequestAsync(pid, created, ownedJob); }
        catch (Exception ex) { result = "Graceful shutdown request failed: " + ex.GetType().Name; }
        lock (gate) { if (!disposed) AddLine("monitor", result); }
    }
}
