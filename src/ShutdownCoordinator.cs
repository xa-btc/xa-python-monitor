using System.Diagnostics;

namespace PythonMonitor;

internal static class ShutdownCoordinator
{
    internal static async Task<Worker[]> RequestAsync(Worker[] targets, int seconds, Action<int>? progress = null)
    {
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(targets.Select(worker => worker.RequestShutdownAsync()));
        do
        {
            foreach (var worker in targets) worker.Tick();
            var remaining = targets.Where(worker => worker.CanStop).ToArray();
            if (remaining.Length == 0 || clock.Elapsed.TotalSeconds >= seconds) return remaining;
            progress?.Invoke(remaining.Length);
            await Task.Delay(50);
        } while (true);
    }
}
