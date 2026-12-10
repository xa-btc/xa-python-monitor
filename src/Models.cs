using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PythonMonitor;

public sealed record RecoveryPolicy(bool RestartOnExit, bool RestartOnInactivity, int InactivitySeconds, int RestartDelaySeconds, int RestartLimit)
{
    public void Validate()
    {
        if (InactivitySeconds < 5 || InactivitySeconds > 604800 || RestartDelaySeconds < 1 || RestartDelaySeconds > 3600 || RestartLimit < 0 || RestartLimit > 20)
            throw new ArgumentException("Inactivity recovery must be 5–604800 seconds; restart delay 1–3600; restart budget 0–20 per hour.");
    }
}

public sealed class RecoverySettings
{
    public bool RestartOnExit { get; set; } = true;
    public bool RestartOnInactivity { get; set; } = true;
    public int InactivitySeconds { get; set; } = 7200;
    public int RestartDelaySeconds { get; set; } = 30;
    public int RestartLimit { get; set; } = 3;

    public RecoveryPolicy GetPolicy() => new(RestartOnExit, RestartOnInactivity, InactivitySeconds, RestartDelaySeconds, RestartLimit);
    public void Validate() => GetPolicy().Validate();
    public void CopyFrom(RecoverySettings source)
    {
        source.Validate();
        RestartOnExit = source.RestartOnExit;
        RestartOnInactivity = source.RestartOnInactivity;
        InactivitySeconds = source.InactivitySeconds;
        RestartDelaySeconds = source.RestartDelaySeconds;
        RestartLimit = source.RestartLimit;
    }
}

public sealed class Profile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New script";
    public string Python { get; set; } = "";
    public string Script { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public List<string> Arguments { get; set; } = [];
    public int SilenceSeconds { get; set; } = 900;
    public int StartupGraceSeconds { get; set; } = 120;
    public string ProgressContains { get; set; } = "";
    public List<string> StartupReadyContains { get; set; } = [];
    public int StartupTimeoutSeconds { get; set; } = 180;
    public List<string> ErrorContains { get; set; } = ["Traceback (most recent call last):", "[ERROR]"];
    public List<string> ErrorIgnoreContains { get; set; } = [];
    public List<string> TransientErrorContains { get; set; } = [];
    public List<string> ErrorRecoveryContains { get; set; } = [];
    public List<string> ErrorGroupContains { get; set; } = [];
    public bool MonitorInactivity { get; set; } = true;
    public bool AutoStart { get; set; }
    public bool UseGlobalRecovery { get; set; } = true;
    public bool RestartOnExit { get; set; }
    public bool RestartOnSilence { get; set; }
    public int InactivityRestartSeconds { get; set; } = 7200;
    public int RestartLimit { get; set; } = 3;
    public int RestartDelaySeconds { get; set; } = 30;
    public string CrashLogDirectory { get; set; } = "";
    public string CrashLogPattern { get; set; } = "*.log";
    public List<string> RedactValues { get; set; } = [];

    public RecoveryPolicy GetRecoveryPolicy(RecoverySettings global) => UseGlobalRecovery ? global.GetPolicy() : new(RestartOnExit, RestartOnSilence, InactivityRestartSeconds, RestartDelaySeconds, RestartLimit);

    public string[] GetStartupReadyMarkers()
    {
        var markers = StartupReadyContains.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        return markers.Length > 0 ? markers : string.IsNullOrWhiteSpace(ProgressContains) ? [] : [ProgressContains];
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) throw new ArgumentException("Give this profile a name.");
        HealthRules.Validate(this);
        foreach (var list in new[] { Arguments, StartupReadyContains, ErrorContains, ErrorIgnoreContains, TransientErrorContains, ErrorRecoveryContains, RedactValues })
            if (list == null || list.Any(value => value == null)) throw new ArgumentException("Profile lists must contain strings.");
        if (!Path.IsPathFullyQualified(Python) || !File.Exists(Python)) throw new ArgumentException("Choose the full path to a Python executable.");
        if (!Path.IsPathFullyQualified(Script) || !File.Exists(Script)) throw new ArgumentException("Choose an existing script using its full path.");
        if (!Directory.Exists(WorkingDirectory)) throw new ArgumentException("Choose an existing working directory.");
        if (StartupTimeoutSeconds < 5 || StartupTimeoutSeconds > 3600) throw new ArgumentException("Start All readiness timeout must be 5–3600 seconds.");
        if (SilenceSeconds < 5 || SilenceSeconds > 604800 || StartupGraceSeconds < 0 || StartupGraceSeconds > 604800 || RestartDelaySeconds < 1 || RestartDelaySeconds > 3600 || RestartLimit < 0 || RestartLimit > 20)
            throw new ArgumentException("Silence must be 5–604800 seconds; grace 0–604800; restart delay 1–3600; restart budget 0–20 per hour.");
        if (InactivityRestartSeconds < 5 || InactivityRestartSeconds > 604800) throw new ArgumentException("Inactivity recovery must be 5–604800 seconds.");
        if (CrashLogDirectory.Length > 0 && !Directory.Exists(CrashLogDirectory)) throw new ArgumentException("Crash-log directory does not exist.");
        if (CrashLogPattern.IndexOfAny(['/', '\\']) >= 0) throw new ArgumentException("Crash-log pattern must be a filename pattern, not a path.");
    }
}

public sealed class MonitorOptions
{
    public bool AutoStartEnabled { get; set; } = true;
    public int AutoStartInitialDelaySeconds { get; set; }
    public int AutoStartDelaySeconds { get; set; } = 3;
    public int ReadinessStableSeconds { get; set; } = 2;
    public int TransientErrorGraceSeconds { get; set; } = 180;
    public bool ErrorAlertsEnabled { get; set; } = true;
    public bool RepeatErrorAlertsEnabled { get; set; }
    public int ErrorReportIntervalSeconds { get; set; } = 300;
    public bool ProgressAlertsEnabled { get; set; } = true;
    public bool RecoveryBackoffEnabled { get; set; } = true;
    public int RecoveryMaximumDelaySeconds { get; set; } = 3600;
    public int RecoveryBudgetWindowSeconds { get; set; } = 3600;
    public int MonitorIntervalMilliseconds { get; set; } = 1000;
    public int ShutdownGraceSeconds { get; set; } = 60;
    public int ShutdownForceWaitSeconds { get; set; } = 10;
    public bool DiscordRetryEnabled { get; set; } = true;
    public bool DiscordBackoffEnabled { get; set; } = true;
    public int DiscordTimeoutSeconds { get; set; } = 15;
    public int DiscordRetryDelaySeconds { get; set; } = 30;
    public int DiscordMaximumRetryDelaySeconds { get; set; } = 3600;
    public int DiscordRateLimitFallbackSeconds { get; set; } = 60;
    public int DiscordPermanentErrorDelaySeconds { get; set; } = 3600;
    public int DiscordMaximumAttempts { get; set; } // 0 keeps retrying; pending reports remain durable.

    public void Validate()
    {
        static void Range(int value, int min, int max, string name)
        { if (value < min || value > max) throw new ArgumentException($"{name} must be {min}–{max}."); }
        Range(AutoStartInitialDelaySeconds, 0, 3600, "Initial startup delay (seconds)");
        Range(AutoStartDelaySeconds, 0, 3600, "Startup gap (seconds)");
        Range(ReadinessStableSeconds, 0, 60, "Readiness stability (seconds)");
        Range(TransientErrorGraceSeconds, 0, 86400, "Transient error grace (seconds)");
        Range(ErrorReportIntervalSeconds, 0, 86400, "Error report interval (seconds)");
        Range(RecoveryMaximumDelaySeconds, 1, 86400, "Maximum recovery delay (seconds)");
        Range(RecoveryBudgetWindowSeconds, 1, 604800, "Recovery budget window (seconds)");
        Range(MonitorIntervalMilliseconds, 100, 10000, "Monitoring interval (milliseconds)");
        Range(ShutdownGraceSeconds, 0, 600, "Graceful shutdown wait (seconds)");
        Range(ShutdownForceWaitSeconds, 1, 120, "Forced shutdown cleanup wait (seconds)");
        Range(DiscordTimeoutSeconds, 1, 300, "Discord request timeout (seconds)");
        Range(DiscordRetryDelaySeconds, 1, 86400, "Discord retry delay (seconds)");
        Range(DiscordMaximumRetryDelaySeconds, DiscordRetryDelaySeconds, 604800, "Maximum Discord retry delay (seconds)");
        Range(DiscordRateLimitFallbackSeconds, 1, 86400, "Discord rate limit fallback (seconds)");
        Range(DiscordPermanentErrorDelaySeconds, 1, 604800, "Discord rejected request delay (seconds)");
        Range(DiscordMaximumAttempts, 0, 1000, "Discord attempt limit (0 = unlimited)");
    }
    public void CopyFrom(MonitorOptions source)
    {
        source.Validate();
        foreach (var property in typeof(MonitorOptions).GetProperties()) property.SetValue(this, property.GetValue(source));
    }
}

public sealed class Settings
{
    public List<Profile> Profiles { get; set; } = [];
    public RecoverySettings Recovery { get; set; } = new();
    public MonitorOptions Options { get; set; } = new();
    public bool OutputExpanded { get; set; } = true;
    public double OutputPaneRatio { get; set; } = 0.38;
    public bool OutputDoubleHeight { get; set; }
    public bool OutputShowAllRunning { get; set; }
    public bool OutputAutoScrollEnabled { get; set; } = true;
    public List<string> AppliedHealthTuning { get; set; } = [];
    public string ProtectedWebhook { get; set; } = "";
    public bool SendOutputToDiscord { get; set; }
}

public static class Files
{
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static void AtomicJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
        File.Move(temp, path, true);
    }
    public static string Redact(string text, Profile? profile = null)
    {
        text = Regex.Replace(text, @"https?://[^\s]+", "[URL hidden]", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"(?i)(token|password|secret|authorization|api[_-]?key)\s*[:=]\s*\S+", "$1=[hidden]");
        if (profile != null)
            foreach (string secret in profile.RedactValues.Where(s => !string.IsNullOrEmpty(s))) text = text.Replace(secret, "[hidden]", StringComparison.Ordinal);
        return text;
    }
    public static void Retain(string directory, string pattern, int count)
    {
        foreach (var file in new DirectoryInfo(directory).GetFiles(pattern).OrderByDescending(f => f.LastWriteTimeUtc).Skip(count)) file.Delete();
    }
}
