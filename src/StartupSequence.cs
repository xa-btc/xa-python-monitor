using System.Diagnostics;

namespace PythonMonitor;

// Typed process observations keep queue decisions independent of display labels.
internal readonly record struct StartupObservation(long Generation, bool HasProcess, bool IsAlive, bool Stopping,
    bool RestartPending, bool HasReadyOutput, bool ReadyStable, bool StartupError, bool ProgressOverdue);

internal interface IStartupTarget
{
    Profile Profile { get; }
    StartupObservation ObserveStartup();
    void StartForSequence(bool recoverLaunchFailure = false);
}

public sealed class StartupSequence
{
    private sealed class Entry(IStartupTarget target, StartupObservation baseline)
    {
        public IStartupTarget Target { get; } = target;
        public long Generation { get; set; } = baseline.Generation;
        public bool ExpectsProcess { get; set; } = baseline.HasProcess;
        public bool Activated { get; set; }
        public double Deadline { get; set; }
    }

    private readonly Func<double> seconds;
    private List<Entry> queue = [];
    private int index;
    private bool staggered;
    private double nextLaunchAt;
    private int launchGap;
    private readonly List<string> launchFailures = [];
    public bool IsActive { get; private set; }
    public string Status { get; private set; } = "Select ↻ to enable scripts. Start enabled follows table order with the configured delay.";
    public string? CurrentWorkerId => IsActive && index < queue.Count ? queue[index].Target.Profile.Id : null;

    public StartupSequence() : this(() => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency) { }
    internal StartupSequence(Func<double> monotonicSeconds) { seconds = monotonicSeconds; }

    public void Begin(IReadOnlyList<Worker> workers) => BeginTargets(workers.Cast<IStartupTarget>().ToArray());

    public void BeginAutoStart(IReadOnlyList<Worker> workers, MonitorOptions options) => BeginStaggeredTargets(workers.Where(w => w.Profile.AutoStart).Cast<IStartupTarget>().ToArray(), options);

    internal void BeginStaggeredTargets(IReadOnlyList<IStartupTarget> workers, MonitorOptions options)
    {
        options.Validate();
        if (IsActive) throw new InvalidOperationException("A startup sequence is already active.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var worker in workers)
        {
            worker.Profile.Validate();
            if (!ids.Add(worker.Profile.Id)) throw new ArgumentException("Duplicate profile in the startup list.");
        }
        queue = workers.Select(w => new Entry(w, w.ObserveStartup())).ToList(); index = 0;
        staggered = true; launchGap = options.AutoStartDelaySeconds; launchFailures.Clear();
        nextLaunchAt = seconds() + options.AutoStartInitialDelaySeconds;
        IsActive = queue.Count > 0;
        Status = IsActive ? $"Enabled startup: {queue.Count} selected script(s), {launchGap}s between launches." : "No enabled scripts to start. Select ↻ beside a script first.";
    }

    internal void BeginTargets(IReadOnlyList<IStartupTarget> workers)
    {
        if (IsActive) throw new InvalidOperationException("Start All is already active. Cancel it before starting another sequence.");
        var next = new List<Entry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            // Validate the entire stable list before any worker can launch.
            foreach (var worker in workers)
            {
                try
                {
                    worker.Profile.Validate();
                    if (!ids.Add(worker.Profile.Id)) throw new ArgumentException("Duplicate profile in the startup list.");
                    if (worker.Profile.GetStartupReadyMarkers().Length == 0) throw new ArgumentException("Configure Start All ready markers or Progress text in Edit first; ordinary output alone does not demonstrate readiness.");
                    var observed = worker.ObserveStartup();
                    var entry = new Entry(worker, observed);
                    string? failure = Check(entry, observed);
                    if (failure != null) throw new InvalidOperationException(failure);
                    next.Add(entry);
                }
                catch (Exception ex) { throw new InvalidOperationException($"{worker.Profile.Name}: {ex.Message}", ex); }
            }
        }
        catch (Exception ex)
        {
            Status = "Start All not started — " + ex.Message;
            throw;
        }
        queue = next; index = 0; staggered = false;
        IsActive = queue.Count > 0;
        Status = IsActive ? $"Start All queued {queue.Count} script(s); first: {queue[0].Target.Profile.Name}." : "No script profiles to start.";
    }

    public void Tick()
    {
        if (!IsActive) return;
        if (staggered) { TickStaggered(); return; }
        // A previously accepted or already-running worker must stay healthy while
        // the queue is active. A replacement generation cannot inherit readiness.
        foreach (var entry in queue)
        {
            string? failure = Check(entry, entry.Target.ObserveStartup());
            if (failure != null) { Fail(entry, failure); return; }
        }
        var current = queue[index];
        if (!current.Activated)
        {
            if (!current.ExpectsProcess)
            {
                try
                {
                    current.Target.StartForSequence();
                    var observed = current.Target.ObserveStartup();
                    if (observed.Generation <= current.Generation) { Fail(current, "A new owned process instance was not established."); return; }
                    current.Generation = observed.Generation; current.ExpectsProcess = true;
                    string? failure = Check(current, observed);
                    if (failure != null) { Fail(current, failure); return; }
                }
                catch (Exception ex) { Fail(current, "Could not start: " + ex.Message); return; }
            }
            current.Activated = true;
            current.Deadline = seconds() + current.Target.Profile.StartupTimeoutSeconds;
            Status = $"Start All {index + 1}/{queue.Count}: waiting for {current.Target.Profile.Name} readiness (up to {current.Target.Profile.StartupTimeoutSeconds}s).";
            return;
        }
        var state = current.Target.ObserveStartup();
        string? latestFailure = Check(current, state);
        if (latestFailure != null) { Fail(current, latestFailure); return; }
        if (seconds() >= current.Deadline) { Fail(current, "Readiness timed out. Check output and the configured ready markers; remaining scripts were not started."); return; }
        if (!state.HasReadyOutput || !state.ReadyStable) return;
        index++;
        if (index == queue.Count)
        {
            IsActive = false;
            Status = $"Start All complete — {queue.Count} script(s) demonstrated configured readiness.";
        }
        else Status = $"{current.Target.Profile.Name} ready; next: {queue[index].Target.Profile.Name}.";
        // The next worker starts on a later UI tick, never in this completion tick.
    }

    private void TickStaggered()
    {
        if (seconds() < nextLaunchAt) return;
        var entry = queue[index];
        var state = entry.Target.ObserveStartup();
        // Running workers and their scheduled recovery already have an owner.
        // A transient failure in one independent script must not block the others.
        if (!state.HasProcess && !state.RestartPending)
        {
            try { entry.Target.StartForSequence(recoverLaunchFailure: true); }
            catch (Exception ex) { launchFailures.Add(entry.Target.Profile.Name + ": " + Files.Redact(ex.Message)); }
        }
        index++;
        if (index == queue.Count)
        {
            IsActive = false;
            Status = $"Enabled startup complete — {queue.Count} selected script(s) processed; launch failures: {launchFailures.Count}.";
            if (launchFailures.Count > 0) Status += " " + string.Join("; ", launchFailures);
        }
        else
        {
            nextLaunchAt = seconds() + launchGap;
            Status = $"Enabled startup {index}/{queue.Count}; next: {queue[index].Target.Profile.Name} after {launchGap}s. Launch failures: {launchFailures.Count}.";
        }
    }

    public void Cancel(string reason)
    {
        if (!IsActive) return;
        IsActive = false;
        Status = (staggered ? "Enabled startup canceled — " : "Readiness startup canceled — ") + reason;
    }

    private void Fail(Entry entry, string reason)
    {
        IsActive = false;
        Status = $"Start All stopped at {entry.Target.Profile.Name} — {reason} Already-running scripts were left running.";
    }

    private static string? Check(Entry entry, StartupObservation state)
    {
        if (state.Generation != entry.Generation) return "Its process instance changed; readiness must be reviewed before retrying Start All.";
        if (state.RestartPending) return "Automatic recovery is pending. Stop that profile to cancel recovery, then review it before retrying Start All.";
        // A normally stopped worker retains StopRequested until its next Start.
        if (state.HasProcess && state.Stopping) return "Its process is stopping; wait for cleanup before retrying Start All.";
        if (entry.ExpectsProcess && (!state.HasProcess || !state.IsAlive)) return "Its process exited or is awaiting cleanup.";
        if (!entry.ExpectsProcess && state.HasProcess) return "It was started outside this sequence.";
        if (entry.ExpectsProcess && state.StartupError) return "A configured error marker was observed in this process instance. Inspect its output before continuing.";
        if (entry.ExpectsProcess && state.ProgressOverdue) return "Its expected progress is overdue.";
        return null;
    }
}
