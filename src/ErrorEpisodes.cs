using System.Text.RegularExpressions;

namespace PythonMonitor;

public sealed record ErrorEvidence(string Group, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, int Occurrences, string Source, string Line);

internal sealed class ErrorEpisodes
{
    private sealed class Episode(ErrorEvidence evidence)
    {
        internal ErrorEvidence Evidence = evidence;
        internal int ReportedOccurrences;
        internal double ReportedAt = double.NegativeInfinity;
    }
    private readonly Dictionary<string, Episode> episodes = new(StringComparer.OrdinalIgnoreCase);
    private double lastReportAt = double.NegativeInfinity;

    internal void Observe(Profile profile, string source, string text, DateTimeOffset at)
    {
        string line = Files.Redact(text, profile);
        string? configured = profile.ErrorGroupContains.FirstOrDefault(marker => marker.Length > 0 && text.Contains(marker, StringComparison.OrdinalIgnoreCase));
        string key = configured ?? Regex.Replace(line, @"^\s*\[?\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}(?:[.,]\d+)?\]?\s*", "");
        key = Regex.Replace(key, @"0x[0-9a-fA-F]+", "[address]");
        if (!episodes.TryGetValue(key, out var episode))
        {
            if (episodes.Count >= 128) episodes.Remove(episodes.MinBy(item => item.Value.Evidence.LastSeen).Key);
            episodes[key] = new(new(Files.Redact(configured ?? "Configured error", profile), at, at, 1, source, line));
        }
        else episode.Evidence = episode.Evidence with { LastSeen = at, Occurrences = Math.Min(int.MaxValue - 1, episode.Evidence.Occurrences) + 1, Source = source, Line = line };
    }

    internal ErrorEvidence? TakeDue(double elapsed, MonitorOptions options)
    {
        if (elapsed - lastReportAt < options.ErrorReportIntervalSeconds) return null;
        var episode = episodes.Values.OrderBy(item => item.Evidence.FirstSeen).FirstOrDefault(item =>
            item.ReportedOccurrences == 0 || (options.RepeatErrorAlertsEnabled && item.Evidence.Occurrences > item.ReportedOccurrences && elapsed - item.ReportedAt >= options.ErrorReportIntervalSeconds));
        if (episode == null) return null;
        episode.ReportedOccurrences = episode.Evidence.Occurrences; episode.ReportedAt = elapsed; lastReportAt = elapsed;
        return episode.Evidence;
    }

    internal void Clear() { episodes.Clear(); lastReportAt = double.NegativeInfinity; }
}
