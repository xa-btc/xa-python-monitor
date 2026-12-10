using System.ComponentModel;

namespace PythonMonitor;

public sealed class WorkerRow(Worker worker) : INotifyPropertyChanged
{
    public Worker Worker { get; } = worker;
    public Snapshot Snapshot { get; private set; } = worker.GetSnapshot();
    private bool controlsEnabled = true;
    public bool CanStart => controlsEnabled && !Worker.IsRunning;
    public bool CanStop => controlsEnabled && Worker.CanStop;
    public bool CanMoveUp { get; private set; }
    public bool CanMoveDown { get; private set; }
    public bool AutoStart => Worker.Profile.AutoStart;
    public bool CanToggleAutoStart { get; private set; }
    public int Priority { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    private bool previousStart, previousStop, previousAutoStart;
    public void Refresh(int index, int count, bool orderingEnabled, bool controlsEnabled = true)
    {
        this.controlsEnabled = controlsEnabled;
        var next = Worker.GetSnapshot();
        if (next != Snapshot) { Snapshot = next; Changed(nameof(Snapshot)); }
        if (previousStart != CanStart) { previousStart = CanStart; Changed(nameof(CanStart)); }
        if (previousStop != CanStop) { previousStop = CanStop; Changed(nameof(CanStop)); }
        if (previousAutoStart != AutoStart) { previousAutoStart = AutoStart; Changed(nameof(AutoStart)); }
        if (CanToggleAutoStart != orderingEnabled) { CanToggleAutoStart = orderingEnabled; Changed(nameof(CanToggleAutoStart)); }
        if (Priority != index + 1) { Priority = index + 1; Changed(nameof(Priority)); }
        bool up = orderingEnabled && index > 0, down = orderingEnabled && index < count - 1;
        if (up != CanMoveUp) { CanMoveUp = up; Changed(nameof(CanMoveUp)); }
        if (down != CanMoveDown) { CanMoveDown = down; Changed(nameof(CanMoveDown)); }
    }
    private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
