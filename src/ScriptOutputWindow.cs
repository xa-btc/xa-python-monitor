using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace PythonMonitor;

internal sealed class ScriptOutputWindow : Window
{
    internal TextBox Output { get; } = new();
    internal CheckBox AutoScrolling { get; } = new();
    private readonly TextBlock status = new();
    private readonly OutputFollower follower;

    internal ScriptOutputWindow(Worker worker, bool autoScroll)
    {
        Width = 940; Height = 600; MinWidth = 480; MinHeight = 240; Icon = AppIcon.Image;
        Background = new SolidColorBrush(Color.FromRgb(16, 21, 30)); Foreground = Brushes.White;
        FontFamily = new FontFamily("Segoe UI"); FontSize = 13;
        var root = new DockPanel { Margin = new Thickness(14), Background = Background }; Content = root;
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        status.Foreground = new SolidColorBrush(Color.FromRgb(117, 203, 185)); header.Children.Add(status);
        header.Children.Add(new TextBlock { Text = "Closing this window keeps the script running.", Foreground = new SolidColorBrush(Color.FromRgb(157, 171, 192)), Margin = new Thickness(0, 5, 0, 8) });
        AutoScrolling.Content = "Enable Auto-Scrolling"; AutoScrolling.Foreground = Foreground; AutoScrolling.IsChecked = autoScroll;
        AutomationProperties.SetName(AutoScrolling, "Enable Auto-Scrolling"); header.Children.Add(AutoScrolling);
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        Output.IsReadOnly = true; Output.IsUndoEnabled = false; Output.FontFamily = new FontFamily("Cascadia Mono, Consolas"); Output.FontSize = 12;
        Output.Background = new SolidColorBrush(Color.FromRgb(11, 16, 24)); Output.Foreground = new SolidColorBrush(Color.FromRgb(190, 208, 228));
        Output.BorderBrush = new SolidColorBrush(Color.FromRgb(44, 59, 80)); Output.Padding = new Thickness(10);
        Output.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; Output.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        AutomationProperties.SetName(Output, "Script output"); root.Children.Add(Output);
        follower = new OutputFollower(Output) { Enabled = autoScroll };
        AutoScrolling.Checked += (_, _) => follower.Enabled = true;
        AutoScrolling.Unchecked += (_, _) => follower.Enabled = false;
        Closed += (_, _) => follower.Dispose();
        Refresh(worker);
    }

    internal void Refresh(Worker worker)
    {
        var snapshot = worker.GetSnapshot();
        Title = snapshot.Name + " — Output";
        status.Text = snapshot.Name + "  •  " + snapshot.State + (snapshot.Pid is { } pid ? "  •  PID " + pid : "");
        follower.SetText(worker.GetTail());
    }
}
