using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace PythonMonitor;

public sealed partial class MainWindow
{
    private void VerifyLogInteractions(Action<bool, string> check)
    {
        static IEnumerable<T> Children<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) yield return match;
                foreach (var nested in Children<T>(child)) yield return nested;
            }
        }
        void Layout() { Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); ((FrameworkElement)Content).UpdateLayout(); }
        static void Capture(FrameworkElement root, string name)
        {
            root.UpdateLayout();
            int width = (int)Math.Ceiling(root.ActualWidth + root.Margin.Left + root.Margin.Right), height = (int)Math.Ceiling(root.ActualHeight + root.Margin.Top + root.Margin.Bottom);
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(root);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder(); png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(AppContext.BaseDirectory, name)); png.Save(file);
        }
        static bool AtEnd(TextBox box) => box.VerticalOffset + box.ViewportHeight >= box.ExtentHeight - 2;
        static void Click(UIElement element) => element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent });
        bool timerWasEnabled = timer.IsEnabled; timer.Stop();
        Worker? testWorker = null;
        try
        {
            check(JsonSerializer.Deserialize<Settings>("{}")!.OutputAutoScrollEnabled && autoScrolling.IsChecked == true, "New and legacy settings enable auto-scrolling by default");
            string python = Environment.GetEnvironmentVariable("PYTHON_MONITOR_TEST_PYTHON") ?? throw new InvalidOperationException("Set PYTHON_MONITOR_TEST_PYTHON for disposable log-window UI checks.");
            string directory = Path.Combine(App.DataRoot, "log-ui-worker"); Directory.CreateDirectory(directory);
            string script = Path.Combine(directory, "viewer.py");
            File.WriteAllText(script, "import os,time\nfor i in range(260): print('line-'+str(i),flush=True)\nprint('view-secret',flush=True)\nfor stage in range(1,4):\n while not os.path.exists('append-'+str(stage)+'.flag'): time.sleep(.01)\n for i in range(260+(stage-1)*20,260+stage*20): print('line-'+str(i),flush=True)\ntime.sleep(120)\n");
            var profile = new Profile { Name = "Log viewer check", Python = python, Script = script, WorkingDirectory = directory, MonitorInactivity = false, UseGlobalRecovery = false, RedactValues = ["view-secret"] };
            SaveNewProfile(profile); testWorker = workers.Last(); RefreshRows(); Layout();
            var item = rows.Last(); grid.ScrollIntoView(item); Layout();
            var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(item);
            var popButton = Children<System.Windows.Controls.Button>(row).Single(b => AutomationProperties.GetName(b) == "Pop out script output");
            Click(popButton);
            check(Selected == testWorker, "Row control clicks preserve selection instead of toggling it off");
            popButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); Layout();
            var popup = outputWindows[profile.Id];
            check(!testWorker.IsRunning && popup.IsVisible && popup.Output.IsReadOnly && !popup.Output.IsUndoEnabled, "Pop out opens a bounded read-only viewer without starting a stopped script");
            OpenScriptOutput(testWorker); Layout();
            check(outputWindows.Count == 1 && ReferenceEquals(popup, outputWindows[profile.Id]), "Opening the same script again reuses its existing pop-out");
            var otherWorker = rows[0].Worker; OpenScriptOutput(otherWorker); Layout();
            var otherPopup = outputWindows[otherWorker.Profile.Id];
            check(outputWindows.Count == 2 && !ReferenceEquals(otherPopup, popup) && !otherWorker.IsRunning, "Different scripts can have independent pop-outs without launching another worker");
            otherPopup.Close(); Layout();
            check(outputWindows.Count == 1 && popup.IsVisible, "Closing one script's pop-out leaves another script's viewer open");
            void Pump(Func<bool> done, string name)
            {
                var clock = Stopwatch.StartNew();
                do { testWorker!.Tick(); RefreshRows(); Layout(); if (done()) break; Thread.Sleep(20); } while (clock.Elapsed.TotalSeconds < 8);
                check(done(), name);
            }
            testWorker.Start();
            Pump(() => popup.Output.Text.Contains("[hidden]") && output.Text.Contains("line-259"), "Main and popped-out views receive the existing worker's live output");
            int pid = testWorker.GetSnapshot().Pid!.Value;
            check(!popup.Output.Text.Contains("view-secret") && popup.Output.Text.Contains("[hidden]"), "Pop-out output preserves the worker's secret redaction");
            output.ScrollToHome(); popup.Output.ScrollToHome(); Layout();
            File.WriteAllText(Path.Combine(directory, "append-1.flag"), "go");
            Pump(() => output.Text.Contains("line-279") && popup.Output.Text.Contains("line-279"), "Fresh output reaches both views after manually scrolling upward");
            check(AtEnd(output) && AtEnd(popup.Output), "Enabled auto-scrolling always follows fresh lines even after scrolling up");
            autoScrolling.IsChecked = false; Layout();
            check(popup.AutoScrolling.IsChecked == true, "Main and pop-out auto-scrolling controls are independent");
            popup.AutoScrolling.IsChecked = false;
            output.ScrollToVerticalOffset(80); popup.Output.ScrollToVerticalOffset(80); Layout();
            double mainOffset = output.VerticalOffset, popupOffset = popup.Output.VerticalOffset;
            File.WriteAllText(Path.Combine(directory, "append-2.flag"), "go");
            Pump(() => output.Text.Contains("line-299") && popup.Output.Text.Contains("line-299"), "Disabling auto-scrolling continues receiving fresh output");
            check(Math.Abs(output.VerticalOffset - mainOffset) < 2 && Math.Abs(popup.Output.VerticalOffset - popupOffset) < 2 && !AtEnd(output) && !AtEnd(popup.Output), "Disabled auto-scrolling holds both reading positions while messages arrive");
            check(!JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath))!.OutputAutoScrollEnabled, "Main auto-scrolling preference persists when disabled");
            autoScrolling.IsChecked = true; popup.AutoScrolling.IsChecked = true; Layout();
            check(AtEnd(output) && AtEnd(popup.Output) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath))!.OutputAutoScrollEnabled, "Re-enabling auto-scrolling immediately follows newest output and saves the main preference");
            Capture((FrameworkElement)Content, "preview-live-logs.png"); Capture((FrameworkElement)popup.Content, "preview-script-popout.png");
            showAllOutput.IsChecked = true; Layout();
            var cell = Children<DataGridCell>(row).First(c => c.Column is DataGridTextColumn);
            Click(cell); RefreshRows(); Layout();
            check(Selected == null && output.Text == "" && !settings.OutputShowAllRunning, "A normal single click deselects the active row and clears the lower log, including combined mode");
            check(popup.IsVisible && popup.Output.Text.Contains("line-299"), "Clearing the lower log leaves the script's pop-out open");
            grid.SelectedItem = item; RefreshRows(); Layout();
            check(output.Text.Contains("line-299"), "Selecting a script again restores its captured output");
            Hide(); Layout();
            check(popup.IsVisible && testWorker.IsRunning, "Pop-outs continue showing output while the dashboard is hidden to tray");
            Show(); Layout();
            popup.Close(); Layout();
            check(outputWindows.Count == 0 && testWorker.IsRunning && testWorker.GetSnapshot().Pid == pid, "Closing a pop-out keeps the same owned worker running");
            File.WriteAllText(Path.Combine(directory, "append-3.flag"), "go");
            Pump(() => testWorker.GetTail().Contains("line-319"), "The script continues producing output after its pop-out closes");
            OpenScriptOutput(testWorker); Layout(); popup = outputWindows[profile.Id];
            check(popup.Output.Text.Contains("line-319") && testWorker.GetSnapshot().Pid == pid, "Reopening the pop-out shows latest retained output without another process");
            testWorker.Stop(); Pump(() => !testWorker.IsRunning, "Disposable log-view worker cleanup");
            var edited = JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(profile))!; edited.Name = "Renamed log viewer";
            SaveUpdatedProfile(testWorker, edited); testWorker = workers.Single(w => w.Profile.Id == profile.Id); RefreshRows(); Layout();
            check(popup.Title.Contains(edited.Name) && popup.Output.Text == "", "Pop-outs follow replaced profiles by stable identity without showing old-worker output");
            DeleteProfile(testWorker); testWorker = null; RefreshRows(); Layout();
            check(outputWindows.Count == 0, "Removing a stopped profile closes its viewer without retaining a stale window");
        }
        finally
        {
            CloseOutputWindows(); testWorker?.Dispose();
            if (timerWasEnabled) timer.Start();
        }
    }
}
