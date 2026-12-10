namespace PythonMonitor;

internal static class OutputViewTests
{
    internal static void Run(Action<bool, string> check)
    {
        string text = OutputView.Combine([
            ("first", new CapturedOutput[] { new(1, "earliest"), new(3, "latest") }),
            ("second", new CapturedOutput[] { new(2, "middle") })]);
        check(text.Split(Environment.NewLine).SequenceEqual(["[first] earliest", "[second] middle", "[first] latest"]), "Combined logs preserve capture order and label every script source");
        check(OutputView.Combine([]) == "", "Combined log view handles an empty source list");
        var flood = Enumerable.Range(0, OutputView.MaximumLines + 20).Select(i => new CapturedOutput(i, "line-" + i)).ToArray();
        var bounded = OutputView.Combine([("flood", flood)]).Split(Environment.NewLine);
        check(bounded.Length == OutputView.MaximumLines && bounded[0] == "[flood] line-20" && bounded[^1] == "[flood] line-3019", "Combined log rendering retains only its bounded most recent lines");
        check(OutputView.Combine([("line\nbreak", new CapturedOutput[] { new(1, "safe") })]) == "[line break] safe", "Script names cannot insert forged source-label lines");
    }
}
