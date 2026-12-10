namespace PythonMonitor;

internal sealed record RunningOutput(int RunningCount, string Output);

internal static class OutputView
{
    internal const int MaximumLines = 3000;

    internal static RunningOutput CaptureRunning(IEnumerable<Worker> workers)
    {
        var sources = workers.Where(worker => worker.GetSnapshot().Pid != null)
            .Select(worker => (worker.Profile.Name, Lines: worker.GetRecentOutput())).ToArray();
        return new(sources.Length, Combine(sources));
    }

    internal static string Combine(IEnumerable<(string Name, CapturedOutput[] Lines)> sources) => string.Join(Environment.NewLine,
        sources.SelectMany(source => source.Lines.Select(line => (source.Name, Line: line)))
            .OrderBy(item => item.Line.Sequence).TakeLast(MaximumLines)
            .Select(item => $"[{item.Name.Replace('\r', ' ').Replace('\n', ' ')}] {item.Line.Text}"));
}
