using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace PythonMonitor;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, ScriptOutputWindow> outputWindows = [];

    private void ToggleRowSelection(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var element = e.OriginalSource as DependencyObject;
        while (element != null && element != grid)
        {
            if (element is ButtonBase or ScrollBar or Thumb or DataGridColumnHeader) return;
            if (element is DataGridRow row)
            {
                if (row.IsSelected)
                {
                    e.Handled = true; grid.UnselectAll(); grid.CurrentCell = default;
                    if (settings.OutputShowAllRunning) SaveOutputView(all: false);
                    RefreshOutput();
                }
                return;
            }
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
    }

    private void OpenScriptOutput(Worker worker)
    {
        string id = worker.Profile.Id;
        if (!outputWindows.TryGetValue(id, out var window))
        {
            window = new ScriptOutputWindow(worker, settings.OutputAutoScrollEnabled) { ShowInTaskbar = ShowInTaskbar, ShowActivated = ShowActivated };
            if (double.IsFinite(Left)) window.Left = Left + 36;
            if (double.IsFinite(Top)) window.Top = Top + 36;
            outputWindows.Add(id, window);
            window.Closed += (_, _) => outputWindows.Remove(id);
            window.Show();
        }
        window.Refresh(worker);
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (ShowActivated) window.Activate();
    }

    private void RefreshOutputWindows()
    {
        foreach (var (id, window) in outputWindows.ToArray())
        {
            var worker = workers.FirstOrDefault(w => w.Profile.Id == id);
            if (worker == null) window.Close(); else window.Refresh(worker);
        }
    }

    private void CloseOutputWindows() { foreach (var window in outputWindows.Values.ToArray()) window.Close(); }
}
