using System.Diagnostics;
using System.IO;
using System.Text;

namespace PythonMonitor;

public sealed record Snapshot(string Name, string State, int? Pid, string Uptime, string LastOutput, string LastProgress, int Restarts, string CrashLogging, double MemoryMb);
public sealed record Incident(string Id, string ProfileId, string Name, string Kind, string Detail, DateTimeOffset At, string[] Tail, string[] CrashFiles, ErrorEvidence? Error = null);
public sealed record CapturedOutput(long Sequence, string Text);

public sealed partial class Worker : IDisposable, IStartupTarget
{
    private enum RecoveryCause { Exit, Inactivity }
    private readonly object gate = new();
    private readonly Queue<CapturedOutput> tail = new();
    private static long outputSequence;
    private readonly Queue<DateTimeOffset> restarts = new();
    private readonly Stopwatch clock = new();
    private Process? process;
    private ProcessJob? job;
    private Task? stdout, stderr;
    private bool stopRequested, silenceReported, disposed, inactivityRecovery, recoveryKillFailed;
    private bool errorObserved;
    private readonly ErrorEpisodes errors = new();
    private ErrorEvidence? transientEvidence;
    private double? transientErrorAt;
    private bool transientReported;
    private bool startupError;
    private int automaticRecoveryHolds;
    private long generation;
    private double? startupReadyAt;
    private double errorReportedAt = double.NegativeInfinity;
    private double outputAt, progressAt;
    private DateTimeOffset startedUtc, lastOutputUtc, lastProgressUtc;
    private DateTimeOffset? restartAt;
    private RecoveryCause? pendingRecoveryCause;
    private string state = "Stopped";
    private bool logDegraded;
    private readonly string directory;
    private readonly Action<Incident> incident;
    private int linesSinceFlush;
    private StreamWriter? log;
    private readonly RecoverySettings globalRecovery;
    private readonly MonitorOptions options;
    public Profile Profile { get; }

    public Worker(Profile profile, string root, Action<Incident> onIncident, RecoverySettings? globalRecovery = null, MonitorOptions? options = null)
    {
        Profile = profile; incident = onIncident;
        this.globalRecovery = globalRecovery ?? new RecoverySettings();
        this.options = options ?? new MonitorOptions();
        directory = Path.Combine(root, "workers", profile.Id);
        Directory.CreateDirectory(directory);
    }

    public void Start(bool automatic = false)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (process != null) throw new InvalidOperationException("The previous process has not finished cleanup.");
            var policy = Profile.GetRecoveryPolicy(globalRecovery);
            policy.Validate();
            // A fresh, explicitly requested start supersedes the previous manual Stop,
            // including when launch fails before a process can be established.
            stopRequested = false;
            if (automatic)
            {
                TrimRestartHistory();
                if (restarts.Count >= policy.RestartLimit) { state = "Restart limit reached"; ClearPendingRecovery(); return; }
                // Failed launches consume the same hourly budget as successful ones.
                restarts.Enqueue(DateTimeOffset.UtcNow);
            }
            Profile.Validate();
            var info = new ProcessStartInfo(Profile.Python) { WorkingDirectory = Profile.WorkingDirectory, UseShellExecute = false,
                CreateNoWindow = false, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            info.ArgumentList.Add("-u"); info.ArgumentList.Add(Profile.Script);
            foreach (var arg in Profile.Arguments) info.ArgumentList.Add(arg);
            info.Environment["PYTHONUNBUFFERED"] = "1"; info.Environment["PYTHONIOENCODING"] = "utf-8";
            var child = new Process { StartInfo = info };
            try
            {
                log = new StreamWriter(Path.Combine(directory, "output.log"), true, Encoding.UTF8) { AutoFlush = false };
                ConsoleShutdown.EnableChildInterrupts();
                if (!child.Start()) throw new InvalidOperationException("Windows did not start the process.");
                try { job = new ProcessJob(child.Handle); }
                catch { if (!child.HasExited) { child.Kill(true); child.WaitForExit(5000); } throw; }
                process = child; stopRequested = false; silenceReported = false; ClearPendingRecovery();
                inactivityRecovery = recoveryKillFailed = false;
                logDegraded = false;
                errorObserved = startupError = false; errors.Clear(); transientEvidence = null; errorReportedAt = double.NegativeInfinity;
                transientErrorAt = null; transientReported = false;
                generation++; startupReadyAt = null;
                startedUtc = DateTimeOffset.UtcNow; lastOutputUtc = default; lastProgressUtc = default;
                clock.Restart(); outputAt = progressAt = 0; state = "Starting";
                AddLine("monitor", "Started owned process " + child.Id);
                stdout = Drain(child.StandardOutput, "stdout", generation); stderr = Drain(child.StandardError, "stderr", generation);
            }
            catch { job?.Dispose(); job = null; child.Dispose(); log?.Dispose(); log = null; state = "Start failed"; throw; }
        }
    }

    private async Task Drain(StreamReader reader, string source, long sourceGeneration)
    {
        var buffer = new char[2048]; var pending = new StringBuilder();
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
                for (int i = 0; i < read; i++)
                {
                    char c = buffer[i];
                    if (c == '\n' || c == '\r' || pending.Length >= 4096)
                    { if (pending.Length > 0) { Record(source, pending.ToString(), sourceGeneration); pending.Clear(); } }
                    if (c != '\n' && c != '\r') pending.Append(c);
                }
            if (pending.Length > 0) Record(source, pending.ToString(), sourceGeneration);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { Record("monitor", "Output stream ended: " + ex.GetType().Name, sourceGeneration); }
    }

    private void Record(string source, string text, long sourceGeneration)
    {
        lock (gate)
        {
            if (disposed || sourceGeneration != generation) return;
            if (source != "monitor")
            {
                static bool Matches(IEnumerable<string> markers, string line) => markers.Any(marker => marker.Length > 0 && line.Contains(marker, StringComparison.OrdinalIgnoreCase));
                bool error = Matches(Profile.ErrorContains, text) && !Matches(Profile.ErrorIgnoreContains, text);
                bool transient = error && Matches(Profile.TransientErrorContains, text);
                outputAt = clock.Elapsed.TotalSeconds; lastOutputUtc = DateTimeOffset.UtcNow;
                if (Profile.ProgressContains.Length == 0 || text.Contains(Profile.ProgressContains, StringComparison.OrdinalIgnoreCase))
                {
                    progressAt = outputAt; lastProgressUtc = lastOutputUtc;
                    recoveryKillFailed = false;
                    if (silenceReported) { silenceReported = false; AddLine("monitor", "Progress resumed."); }
                    if (Profile.ProgressContains.Length > 0 && !error) { errorObserved = false; errors.Clear(); }
                }
                if (!error && Matches(Profile.ErrorRecoveryContains, text) && transientErrorAt != null)
                {
                    transientErrorAt = null; transientReported = false; transientEvidence = null;
                    AddLine("monitor", "Transient error recovered; matching recovery output observed.");
                }
                if (transient)
                {
                    transientErrorAt ??= outputAt; startupReadyAt = null;
                    transientEvidence = transientEvidence == null ? new("Retryable error", lastOutputUtc, lastOutputUtc, 1, source, Files.Redact(text, Profile)) :
                        transientEvidence with { LastSeen = lastOutputUtc, Occurrences = Math.Min(int.MaxValue - 1, transientEvidence.Occurrences) + 1, Source = source, Line = Files.Redact(text, Profile) };
                }
                else if (error) { errorObserved = true; startupError = true; errors.Observe(Profile, source, text, lastOutputUtc); }
                if (source == "stdout" && !error && !startupError && transientErrorAt == null && startupReadyAt == null && Profile.GetStartupReadyMarkers().Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase))) startupReadyAt = outputAt;
            }
            AddLine(source, text);
        }
    }

    private void AddLine(string source, string text)
    {
        string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} [{source}] {Files.Redact(text, Profile)}";
        tail.Enqueue(new CapturedOutput(Interlocked.Increment(ref outputSequence), line)); while (tail.Count > 300) tail.Dequeue();
        try
        {
            if (log?.BaseStream.Length >= 2 * 1024 * 1024)
            {
                log.Dispose();
                for (int i = 3; i >= 1; i--)
                { string previous = Path.Combine(directory, i == 1 ? "output.log" : $"output.{i - 1}.log"); if (File.Exists(previous)) File.Move(previous, Path.Combine(directory, $"output.{i}.log"), true); }
                log = new StreamWriter(Path.Combine(directory, "output.log"), false, Encoding.UTF8);
            }
            log?.WriteLine(line);
            if (++linesSinceFlush >= 20) { log?.Flush(); linesSinceFlush = 0; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { logDegraded = true; }
    }

    public void Tick()
    {
        lock (gate)
        {
            if (disposed) return;
            var policy = Profile.GetRecoveryPolicy(globalRecovery);
            if (pendingRecoveryCause is { } pendingCause && !RecoveryEnabled(policy, pendingCause))
            {
                ClearPendingRecovery();
                state = "Automatic recovery disabled";
                AddLine("monitor", "Pending automatic recovery cancelled by recovery settings.");
            }
            try { log?.Flush(); } catch (IOException) { logDegraded = true; }
            if (process != null && process.HasExited)
            {
                // A descendant can retain a pipe after its parent exits. End this
                // owned job before waiting for EOF, so cleanup cannot wait forever.
                job?.Dispose(); job = null;
                // Let both readers deliver trailing traceback bytes before producing the incident.
                if (!(stdout?.IsCompleted ?? true) || !(stderr?.IsCompleted ?? true)) return;
                int exit = process.ExitCode;
                process.Dispose(); process = null; job?.Dispose(); job = null; clock.Stop(); log?.Dispose(); log = null;
                if (stopRequested) { inactivityRecovery = false; state = "Stopped"; return; }
                state = $"Exited ({exit})";
                var cause = inactivityRecovery ? RecoveryCause.Inactivity : RecoveryCause.Exit;
                if (cause == RecoveryCause.Inactivity) Report("Inactivity recovery", $"Owned process stopped after {clock.Elapsed.TotalSeconds - progressAt:0} seconds without matching progress. Exit code {exit}.");
                else Report("Process exited", $"Unexpected exit code {exit}. Always-on profile stopped.");
                inactivityRecovery = false;
                ScheduleRestart(cause);
                return;
            }
            if (process == null)
            {
                if (automaticRecoveryHolds == 0 && restartAt is { } due && pendingRecoveryCause is { } cause && DateTimeOffset.UtcNow >= due)
                {
                    try { Start(true); }
                    catch (Exception ex) { state = "Start failed"; ClearPendingRecovery(); Report("Restart failed", ex.Message); ScheduleRestart(cause); }
                }
                return;
            }
            if (stopRequested) return;
            double elapsed = clock.Elapsed.TotalSeconds;
            bool transientDue = transientErrorAt is { } since && elapsed - since >= options.TransientErrorGraceSeconds;
            if (options.ErrorAlertsEnabled && elapsed - errorReportedAt >= options.ErrorReportIntervalSeconds)
            {
                var evidence = errors.TakeDue(elapsed, options);
                bool isTransient = evidence == null && transientDue && !transientReported;
                if (isTransient) evidence = transientEvidence;
                if (evidence != null)
                {
                    errorReportedAt = elapsed;
                    if (isTransient) transientReported = true;
                    Report("Error output observed", (isTransient
                        ? $"A retryable error has not shown configured recovery output for {elapsed - transientErrorAt:0} seconds. "
                        : "A configured error marker appeared. ") +
                        $"The process is still running. Group: {evidence.Group}. Occurrences: {evidence.Occurrences}. First seen: {evidence.FirstSeen:u}; last seen: {evidence.LastSeen:u}.", evidence);
                }
            }
            if (elapsed < Profile.StartupGraceSeconds) { state = "Starting"; return; }
            if (Profile.MonitorInactivity && elapsed - progressAt >= Profile.SilenceSeconds)
            {
                state = "No recent progress";
                if (!silenceReported && options.ProgressAlertsEnabled)
                {
                    silenceReported = true;
                    Report("Progress overdue", $"No matching output for {elapsed - progressAt:0} seconds. This is a heuristic, not proof of a deadlock.");
                }
            }
            else state = errorObserved || transientDue ? "Error output observed" : transientErrorAt != null ? "Retrying • awaiting recovery" : !Profile.MonitorInactivity ? "Running • inactivity checks off" : Profile.ProgressContains.Length == 0 ? "Output active" : "Progress observed";
            // Warning and recovery have independent thresholds. A previous warning,
            // temporary hold, or disabled policy must not suppress later recovery.
            if (Profile.MonitorInactivity && policy.RestartOnInactivity && elapsed - progressAt >= policy.InactivitySeconds && !inactivityRecovery)
            {
                TrimRestartHistory();
                if (restarts.Count >= policy.RestartLimit) { state = "Recovery budget exhausted • still running"; return; }
                if (automaticRecoveryHolds > 0) { state = "Inactivity recovery paused"; return; }
                if (recoveryKillFailed) { state = "Inactivity recovery failed • still running"; return; }
                try
                {
                    // Exit and pipe drainage must complete before a replacement starts.
                    process.Kill(entireProcessTree: true);
                    inactivityRecovery = true;
                    state = "Stopping for inactivity recovery";
                    AddLine("monitor", "Inactivity recovery terminated this owned process tree.");
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    if (process.HasExited) inactivityRecovery = true;
                    else { recoveryKillFailed = true; state = "Inactivity recovery failed • still running"; Report("Inactivity recovery failed", ex.Message); }
                }
            }
        }
    }

    private bool RecoveryEnabled(RecoveryPolicy policy, RecoveryCause cause) => cause == RecoveryCause.Exit ? policy.RestartOnExit : Profile.MonitorInactivity && policy.RestartOnInactivity;
    private void ClearPendingRecovery() { restartAt = null; pendingRecoveryCause = null; }
    private void TrimRestartHistory()
    {
        while (restarts.TryPeek(out var time) && DateTimeOffset.UtcNow - time >= TimeSpan.FromSeconds(options.RecoveryBudgetWindowSeconds)) restarts.Dequeue();
    }
    private void ScheduleRestart(RecoveryCause cause)
    {
        ClearPendingRecovery();
        if (stopRequested) return;
        var policy = Profile.GetRecoveryPolicy(globalRecovery);
        if (!RecoveryEnabled(policy, cause)) return;
        TrimRestartHistory();
        if (restarts.Count >= policy.RestartLimit) { state = "Restart limit reached"; Report("Recovery stopped", $"Restart budget exhausted for the {options.RecoveryBudgetWindowSeconds}s window; inspect this script."); return; }
        int delay = (int)Math.Min(options.RecoveryMaximumDelaySeconds, policy.RestartDelaySeconds * (options.RecoveryBackoffEnabled ? Math.Pow(2, restarts.Count) : 1));
        restartAt = DateTimeOffset.UtcNow.AddSeconds(delay); pendingRecoveryCause = cause; state = $"Restart in {delay}s";
    }

    private void Report(string kind, string detail, ErrorEvidence? evidence = null)
    {
        string[] crashFiles = [];
        if (Profile.CrashLogDirectory.Length > 0)
            try { crashFiles = new DirectoryInfo(Profile.CrashLogDirectory).EnumerateFiles(Profile.CrashLogPattern).Where(f => f.LastWriteTimeUtc >= startedUtc.UtcDateTime).OrderByDescending(f => f.LastWriteTimeUtc).Take(5).Select(f => f.Name).ToArray(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { detail += " Crash-log directory unavailable."; }
        var report = new Incident(Guid.NewGuid().ToString("N"), Profile.Id, Profile.Name, kind, Files.Redact(detail, Profile), DateTimeOffset.UtcNow, tail.TakeLast(40).Select(line => line.Text).ToArray(), crashFiles, evidence);
        try
        {
            Files.AtomicJson(Path.Combine(directory, $"incident-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{report.Id}.json"), report);
            Files.Retain(directory, "incident-*.json", 100);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AddLine("monitor", "Incident could not be saved: " + ex.GetType().Name); }
        try { incident(report); }
        catch (Exception ex) { AddLine("monitor", "Notification could not be queued: " + ex.GetType().Name); }
    }

    public void Stop()
    {
        lock (gate)
        {
            ClearPendingRecovery(); stopRequested = true; inactivityRecovery = false;
            if (process == null) { state = "Stopped"; return; }
            state = "Stopping";
            // No universal graceful-stop protocol exists for arbitrary Python scripts.
            // Closing stdin is harmless to readers waiting for EOF; explicit Stop is forced.
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
    public Snapshot GetSnapshot()
    {
        lock (gate)
        {
            double memory = 0; int? pid = null;
            try { if (process != null && !process.HasExited) { process.Refresh(); pid = process.Id; memory = process.WorkingSet64 / 1048576d; } } catch (InvalidOperationException) { }
            return new(Profile.Name, state + (logDegraded ? " • log storage degraded" : ""), pid, clock.Elapsed.ToString(@"dd\.hh\:mm\:ss"),
                lastOutputUtc == default ? "—" : lastOutputUtc.LocalDateTime.ToString("HH:mm:ss"),
                lastProgressUtc == default ? "—" : lastProgressUtc.LocalDateTime.ToString("HH:mm:ss"), restarts.Count,
                Profile.CrashLogDirectory.Length == 0 ? "Captured output only • native crash logs not configured" : "Crash directory configured • capability unverified", memory);
        }
    }
    public string GetTail() { lock (gate) return string.Join(Environment.NewLine, tail.Select(line => line.Text)); }
    internal void ApplyHealth(Profile candidate, Action persist)
    {
        lock (gate)
        {
            HealthRules.Validate(candidate); var previous = HealthRules.Snapshot(Profile); HealthRules.Copy(candidate, Profile);
            try { persist(); } catch { HealthRules.Copy(previous, Profile); throw; }
            errorObserved = startupError = transientReported = false; transientErrorAt = null; transientEvidence = null; errors.Clear();
            errorReportedAt = double.NegativeInfinity; startupReadyAt = null; silenceReported = false;
            if (!Profile.MonitorInactivity && pendingRecoveryCause == RecoveryCause.Inactivity) ClearPendingRecovery();
            if (process != null && !stopRequested && !inactivityRecovery) state = Profile.MonitorInactivity ? "Monitoring rules updated" : "Running • inactivity checks off";
            AddLine("monitor", "Health rules updated without restarting the owned process. Prior error classification was reset; new output uses the saved rules.");
        }
    }
    public CapturedOutput[] GetRecentOutput() { lock (gate) return tail.ToArray(); }
    public bool IsRunning { get { lock (gate) return process != null; } }
    public bool CanStop { get { lock (gate) return process != null || restartAt != null; } }
    public IDisposable SuspendAutomaticRecovery()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            automaticRecoveryHolds++;
            return new AutomaticRecoveryHold(this);
        }
    }
    private sealed class AutomaticRecoveryHold(Worker worker) : IDisposable
    {
        private Worker? owner = worker;
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref owner, null);
            if (current != null) lock (current.gate) current.automaticRecoveryHolds--;
        }
    }
    internal StartupObservation ObserveStartup()
    {
        lock (gate)
        {
            double elapsed = clock.Elapsed.TotalSeconds;
            return new(generation, process != null, process != null && !process.HasExited, stopRequested, restartAt != null,
                startupReadyAt != null, startupReadyAt is { } readyAt && elapsed - readyAt >= options.ReadinessStableSeconds,
                startupError || (transientErrorAt is { } since && elapsed - since >= options.TransientErrorGraceSeconds),
                Profile.MonitorInactivity && process != null && elapsed >= Profile.StartupGraceSeconds && elapsed - progressAt >= Profile.SilenceSeconds);
        }
    }
    StartupObservation IStartupTarget.ObserveStartup() => ObserveStartup();
    void IStartupTarget.StartForSequence(bool recoverLaunchFailure)
    {
        try { Start(); }
        catch (Exception ex)
        {
            if (recoverLaunchFailure) lock (gate)
            {
                state = "Start failed";
                Report("Start failed", ex.Message);
                ScheduleRestart(RecoveryCause.Exit);
            }
            throw;
        }
    }
    public void Dispose()
    {
        lock (gate) { if (disposed) return; Stop(); disposed = true; job?.Dispose(); job = null; log?.Dispose(); process?.Dispose(); }
    }
}
