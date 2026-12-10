using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;

namespace PythonMonitor;

public sealed partial class MainWindow : Window
{
    private readonly Settings settings;
    private readonly List<Worker> workers = [];
    private readonly ObservableCollection<WorkerRow> rows = [];
    private readonly StartupSequence startup = new();
    private readonly NotificationQueue notifications;
    private readonly DataGrid grid = new();
    private readonly TextBox output = new();
    private readonly OutputFollower outputFollower;
    private readonly Expander outputPane = new();
    private readonly RowDefinition tableRow = new(), outputRow = new(), dividerRow = new();
    private readonly GridSplitter outputDivider = new();
    private readonly CheckBox showAllOutput = new();
    private readonly CheckBox autoScrolling = new();
    private readonly Button doubleOutputHeight = new();
    private readonly TextBlock status = new(), detail = new(), startupStatus = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Forms.NotifyIcon tray;
    private readonly System.Drawing.Icon trayIcon;
    private readonly Button startEnabled, stopAll;
    private readonly List<Button> profileButtons = [];
    private bool quitting, ticking, startupAttempted, updatingOutputView;
    private int interactionDepth;
    private string monitorIssue = "";
    private string ConfigPath => Path.Combine(App.DataRoot, "settings.json");
    private Worker? Selected => (grid.SelectedItem as WorkerRow)?.Worker;
    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private void ApplyDarkTitleBar()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        int enabled = 1;
        if (DwmSetWindowAttribute(hwnd, 20, ref enabled, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, 19, ref enabled, sizeof(int));
        // COLORREF uses BGR. Windows 11 supports explicit caption and text colors.
        int caption = 0x001E1510, text = 0x00F5ECE6;
        DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
        DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
    }

    public MainWindow(bool applyLocalTuning = false)
    {
        Title = "XA Python Monitor"; Width = 1260; Height = 760; MinWidth = 1020; MinHeight = 450;
        SourceInitialized += (_, _) => ApplyDarkTitleBar();
        Icon = AppIcon.Image;
        Background = Brush("#10151E"); Foreground = Brush("#E6ECF5"); FontFamily = new FontFamily("Segoe UI"); FontSize = 13;
        settings = File.Exists(ConfigPath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath)) ?? throw new InvalidDataException("Empty configuration") : new();
        settings.Recovery.Validate();
        settings.Options.Validate(); timer.Interval = TimeSpan.FromMilliseconds(settings.Options.MonitorIntervalMilliseconds);
        if (settings.Profiles.Select(p => p.Id).Distinct().Count() != settings.Profiles.Count || settings.Profiles.Any(p => !Guid.TryParseExact(p.Id, "N", out _))) throw new InvalidDataException("Invalid or duplicate profile identity.");
        if (applyLocalTuning) settings = ReadTunedSettings(settings);
        notifications = new NotificationQueue(App.DataRoot);
        foreach (var profile in settings.Profiles) { var worker = CreateWorker(profile); workers.Add(worker); rows.Add(new WorkerRow(worker)); }
        ConfigureButtons();
        var root = new DockPanel { Margin = new Thickness(16), Background = Background }; Content = root;
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        profileButtons.Add(AddButton(actions, "＋ Add script", AddProfile)); profileButtons.Add(AddButton(actions, "Edit", EditProfile)); profileButtons.Add(AddButton(actions, "Remove…", RemoveSelected));
        startEnabled = AddButton(actions, "▶ Start enabled", StartEnabled); stopAll = AddButton(actions, "■ Stop all…", StopAll);
        profileButtons.Add(AddButton(actions, "Recovery settings", ConfigureRecovery));
        AddButton(actions, "Discord settings", DiscordSettings);
        AddButton(actions, "Local API", ShowApiDetails);
        AddButton(actions, "Open reports", () => Process.Start(new ProcessStartInfo("explorer.exe", App.DataRoot) { UseShellExecute = true }));
        profileButtons.Add(AddButton(actions, "Settings", ConfigureMonitor));
        DockPanel.SetDock(actions, Dock.Top); root.Children.Add(actions);
        startupStatus.Foreground = Brush("#A6B6CA"); startupStatus.Margin = new Thickness(0, 0, 0, 10); startupStatus.TextWrapping = TextWrapping.Wrap;
        DockPanel.SetDock(startupStatus, Dock.Top); root.Children.Add(startupStatus);
        status.Foreground = Brush("#A6B6CA"); status.Margin = new Thickness(0, 8, 0, 0); status.FontSize = 12;
        DockPanel.SetDock(status, Dock.Bottom); root.Children.Add(status);
        var body = new Grid(); body.RowDefinitions.Add(tableRow); body.RowDefinitions.Add(dividerRow); body.RowDefinitions.Add(outputRow); root.Children.Add(body);
        ConfigureGrid(); body.Children.Add(grid);
        outputPane.IsExpanded = settings.OutputExpanded; outputPane.Foreground = Foreground; outputPane.Background = Background;
        outputPane.HorizontalContentAlignment = HorizontalAlignment.Stretch; outputPane.VerticalContentAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(outputPane, "Recent output");
        detail.Foreground = Brush("#75CBB9"); detail.FontSize = 12; detail.Margin = new Thickness(6, 5, 0, 5); outputPane.Header = detail;
        output.IsReadOnly = true; output.IsUndoEnabled = false; output.FontFamily = new FontFamily("Cascadia Mono, Consolas"); output.FontSize = 12;
        output.Background = Brush("#0B1018"); output.Foreground = Brush("#BED0E4"); output.BorderBrush = Brush("#2C3B50"); output.Padding = new Thickness(10);
        output.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; output.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        outputFollower = new OutputFollower(output);
        var logContent = new DockPanel(); outputPane.Content = logContent;
        var logActions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 6) };
        showAllOutput.Content = "Show all running"; showAllOutput.Foreground = Foreground; showAllOutput.VerticalAlignment = VerticalAlignment.Center; showAllOutput.Margin = new Thickness(6, 0, 16, 0);
        AutomationProperties.SetName(showAllOutput, "Show output from all running scripts");
        showAllOutput.Checked += (_, _) => SaveOutputView(all: true); showAllOutput.Unchecked += (_, _) => SaveOutputView(all: false);
        logActions.Children.Add(showAllOutput);
        autoScrolling.Content = "Enable Auto-Scrolling"; autoScrolling.Foreground = Foreground; autoScrolling.VerticalAlignment = VerticalAlignment.Center; autoScrolling.Margin = new Thickness(0, 0, 16, 0);
        AutomationProperties.SetName(autoScrolling, "Enable Auto-Scrolling");
        autoScrolling.Checked += (_, _) => SaveOutputView(auto: true); autoScrolling.Unchecked += (_, _) => SaveOutputView(auto: false);
        logActions.Children.Add(autoScrolling);
        doubleOutputHeight.Padding = new Thickness(10, 4, 10, 4); doubleOutputHeight.Click += (_, _) => SaveOutputView(large: !settings.OutputDoubleHeight);
        AutomationProperties.SetName(doubleOutputHeight, "Toggle double log height"); logActions.Children.Add(doubleOutputHeight);
        logActions.Children.Add(new TextBlock { Text = "Drag the divider above to resize", Foreground = Brush("#9DABC0"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) });
        DockPanel.SetDock(logActions, Dock.Top); logContent.Children.Add(logActions); logContent.Children.Add(output);
        outputPane.Expanded += (_, _) => PersistOutputExpansion(true); outputPane.Collapsed += (_, _) => PersistOutputExpansion(false);
        outputDivider.Height = 6; outputDivider.HorizontalAlignment = HorizontalAlignment.Stretch; outputDivider.VerticalAlignment = VerticalAlignment.Center;
        outputDivider.Background = Brush("#2C3B50"); outputDivider.ResizeDirection = GridResizeDirection.Rows; outputDivider.ResizeBehavior = GridResizeBehavior.PreviousAndNext; outputDivider.ShowsPreview = true;
        outputDivider.ToolTip = "Drag to give the logs more or less space"; AutomationProperties.SetName(outputDivider, "Resize log pane");
        outputDivider.DragCompleted += (_, _) => PersistDividerPosition();
        Grid.SetRow(outputDivider, 1); body.Children.Add(outputDivider); Grid.SetRow(outputPane, 2); body.Children.Add(outputPane);
        ApplyOutputLayout();
        trayIcon = AppIcon.CreateTrayIcon(); tray = new Forms.NotifyIcon { Icon = trayIcon, Text = "XA Python Monitor", Visible = true };
        var menu = new Forms.ContextMenuStrip(); menu.Items.Add("Open XA Python Monitor", null, (_, _) => ShowWindow()); menu.Items.Add("Exit…", null, (_, _) => RunAction(Quit)); tray.ContextMenuStrip = menu; tray.DoubleClick += (_, _) => ShowWindow();
        Closing += (_, e) => { if (!quitting) { e.Cancel = true; Hide(); if (ShowInTaskbar) tray.ShowBalloonTip(2500, "XA Python Monitor", "Monitoring continues in the notification area. Use Exit to close.", Forms.ToolTipIcon.Info); } };
        timer.Tick += (_, _) =>
        {
            if (ticking) return; ticking = true;
            try
            {
                foreach (var worker in workers)
                    try { worker.Tick(); } catch (Exception ex) { monitorIssue = worker.Profile.Name + ": " + Files.Redact(ex.Message); startup.Cancel("Monitoring error; startup stopped for inspection."); }
                startup.Tick(); RefreshRows(); _ = DispatchNotifications();
            }
            catch (Exception ex) { monitorIssue = "Monitor issue: " + Files.Redact(ex.Message); startup.Cancel("Monitoring error; startup stopped for inspection."); }
            finally { ticking = false; }
        };
        timer.Start(); RefreshRows(); if (rows.Count > 0) grid.SelectedItem = rows[0];
    }

    private void ConfigureButtons()
    {
        var border = new FrameworkElementFactory(typeof(Border)); border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty)); border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var content = new FrameworkElementFactory(typeof(ContentPresenter)); content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center); content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center); border.AppendChild(content);
        Resources.Add(typeof(Button), new Style(typeof(Button))
        {
            Setters = { new Setter(Control.TemplateProperty, new ControlTemplate(typeof(Button)) { VisualTree = border }), new Setter(Control.BackgroundProperty, Brush("#26354B")), new Setter(Control.ForegroundProperty, Brush("#E6ECF5")), new Setter(Control.PaddingProperty, new Thickness(12, 7, 12, 7)), new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0)) },
            Triggers = { new Trigger { Property = UIElement.IsMouseOverProperty, Value = true, Setters = { new Setter(Control.BackgroundProperty, Brush("#36516F")) } }, new Trigger { Property = UIElement.IsEnabledProperty, Value = false, Setters = { new Setter(UIElement.OpacityProperty, 0.38) } } }
        });
    }
    private void ConfigureGrid()
    {
        grid.ItemsSource = rows; grid.AutoGenerateColumns = false; grid.IsReadOnly = true; grid.SelectionMode = DataGridSelectionMode.Single; grid.SelectionUnit = DataGridSelectionUnit.FullRow;
        grid.CanUserAddRows = false; grid.CanUserDeleteRows = false; grid.CanUserSortColumns = false; grid.CanUserReorderColumns = false; grid.HeadersVisibility = DataGridHeadersVisibility.Column;
        grid.Background = Brush("#171F2C"); grid.Foreground = Brush("#E6ECF5"); grid.AlternationCount = 2;
        grid.BorderBrush = Brush("#2C3B50"); grid.GridLinesVisibility = DataGridGridLinesVisibility.None; grid.RowHeight = 32; grid.ColumnHeaderHeight = 32;
        grid.Resources[SystemColors.HighlightBrushKey] = Brush("#29445E"); grid.Resources[SystemColors.HighlightTextBrushKey] = Brush("#F1F6FD");
        grid.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = Brush("#24394F"); grid.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = Brush("#E6ECF5");
        grid.ColumnHeaderStyle = new Style(typeof(DataGridColumnHeader)) { Setters = { new Setter(Control.BackgroundProperty, Brush("#223047")), new Setter(Control.ForegroundProperty, Brush("#BECDE1")), new Setter(Control.PaddingProperty, new Thickness(8, 4, 8, 4)) } };
        grid.RowStyle = new Style(typeof(DataGridRow)) { Setters = { new Setter(Control.BackgroundProperty, Brush("#171F2C")), new Setter(Control.ForegroundProperty, Brush("#E6ECF5")), new Setter(Control.BorderThicknessProperty, new Thickness(0)) }, Triggers = { new Trigger { Property = ItemsControl.AlternationIndexProperty, Value = 1, Setters = { new Setter(Control.BackgroundProperty, Brush("#1B2635")) } }, new Trigger { Property = DataGridRow.IsSelectedProperty, Value = true, Setters = { new Setter(Control.BackgroundProperty, Brush("#29445E")), new Setter(Control.ForegroundProperty, Brush("#F1F6FD")) } } } };
        grid.CellStyle = new Style(typeof(DataGridCell)) { Setters = { new Setter(Control.BackgroundProperty, Brushes.Transparent), new Setter(Control.ForegroundProperty, Brush("#E6ECF5")), new Setter(Control.BorderThicknessProperty, new Thickness(0)), new Setter(Control.PaddingProperty, new Thickness(6, 0, 6, 0)), new Setter(Control.FocusVisualStyleProperty, null) }, Triggers = { new Trigger { Property = DataGridCell.IsSelectedProperty, Value = true, Setters = { new Setter(Control.BackgroundProperty, Brush("#29445E")), new Setter(Control.ForegroundProperty, Brush("#F1F6FD")) } } } };
        grid.Columns.Add(ActionColumn("Enable / Run", 108, ("↻", "Enable this script for Start enabled and application startup", "CanToggleAutoStart", ToggleAutoStart), ("▶", "Start this script", "CanStart", StartWorker), ("■", "Stop this script", "CanStop", StopWorker)));
        var textStyle = new Style(typeof(TextBlock)) { Setters = { new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center), new Setter(FrameworkElement.MarginProperty, new Thickness(8, 0, 4, 0)), new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis) } };
        grid.Columns.Add(new DataGridTextColumn { Header = "#", Binding = new Binding("Priority"), Width = 35, ElementStyle = textStyle });
        foreach (var (title, binding, width) in new[] { ("Script", "Name", 190), ("Health", "State", 210), ("PID", "Pid", 66), ("Uptime", "Uptime", 110), ("Last output", "LastOutput", 94), ("Progress", "LastProgress", 90), ("Restarts", "Restarts", 65) })
            grid.Columns.Add(new DataGridTextColumn { Header = title, Binding = new Binding("Snapshot." + binding), Width = title == "Script" ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width), MinWidth = title == "Script" ? 140 : 40, ElementStyle = textStyle });
        grid.Columns.Add(ActionColumn("Order", 76, ("↑", "Move up in startup order", "CanMoveUp", w => MoveWorker(w, -1)), ("↓", "Move down in startup order", "CanMoveDown", w => MoveWorker(w, 1))));
        grid.SelectionChanged += (_, _) => RefreshOutput();
        grid.PreviewMouseDown += ToggleRowSelection;
        grid.Columns.Insert(grid.Columns.Count - 1, ActionColumn("Output", 54, ("↗", "Pop out script output", "", OpenScriptOutput)));
    }
    private DataGridTemplateColumn ActionColumn(string title, double width, params (string Glyph, string Tip, string Enabled, Action<Worker> Action)[] buttons)
    {
        var panel = new FrameworkElementFactory(typeof(StackPanel)); panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal); panel.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center); panel.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        foreach (var spec in buttons)
        {
            var button = new FrameworkElementFactory(typeof(Button)); button.SetValue(ContentControl.ContentProperty, spec.Glyph); button.SetValue(FrameworkElement.ToolTipProperty, spec.Tip); button.SetValue(AutomationProperties.NameProperty, spec.Tip);
            button.SetValue(Control.PaddingProperty, new Thickness(0)); button.SetValue(FrameworkElement.WidthProperty, 28d); button.SetValue(FrameworkElement.HeightProperty, 24d); button.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 2, 0));
            if (spec.Enabled.Length > 0) button.SetBinding(UIElement.IsEnabledProperty, new Binding(spec.Enabled));
            if (spec.Enabled == "CanToggleAutoStart")
            {
                var style = new Style(typeof(Button), (Style)Resources[typeof(Button)]);
                style.Triggers.Add(new DataTrigger { Binding = new Binding("AutoStart"), Value = true, Setters = { new Setter(Control.BackgroundProperty, Brush("#167966")), new Setter(Control.ForegroundProperty, Brushes.White) } });
                button.SetValue(FrameworkElement.StyleProperty, style);
                button.SetBinding(AutomationProperties.ItemStatusProperty, new Binding("AutoStart") { StringFormat = "Automatic start: {0}" });
            }
            button.AddHandler(Button.ClickEvent, new RoutedEventHandler((sender, e) => { if ((sender as FrameworkElement)?.DataContext is WorkerRow row) { grid.SelectedItem = row; RunAction(() => spec.Action(row.Worker)); } e.Handled = true; })); panel.AppendChild(button);
        }
        return new DataGridTemplateColumn { Header = title, Width = width, CellTemplate = new DataTemplate { VisualTree = panel } };
    }
    private Worker CreateWorker(Profile profile) => new(profile, App.DataRoot, report => notifications.Enqueue(report, settings.ProtectedWebhook.Length > 0), settings.Recovery, settings.Options);
    private void ToggleAutoStart(Worker worker) => SetAutoStart(worker, !worker.Profile.AutoStart);
    private void SetAutoStart(Worker worker, bool enabled)
    {
        RequireEditableOrder(); bool previous = worker.Profile.AutoStart; worker.Profile.AutoStart = enabled;
        try { Save(); } catch { worker.Profile.AutoStart = previous; throw; }
    }
    internal void StartConfiguredProfiles()
    {
        if (startupAttempted) return; startupAttempted = true;
        if (!settings.Options.AutoStartEnabled) return;
        try { startup.BeginAutoStart(workers, settings.Options); startup.Tick(); }
        catch (Exception ex) { monitorIssue = "Auto start could not begin: " + Files.Redact(ex.Message); }
        RefreshRows();
    }
    private void ConfigureMonitor()
    {
        RequireEditableOrder(); var dialog = new MonitorSettingsWindow(settings.Options) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Value is { } options) ApplyMonitorOptions(options);
    }
    private void ApplyMonitorOptions(MonitorOptions options)
    {
        RequireEditableOrder(); options.Validate(); var shared = settings.Options; settings.Options = options;
        try { Save(); } finally { settings.Options = shared; }
        shared.CopyFrom(options); timer.Interval = TimeSpan.FromMilliseconds(shared.MonitorIntervalMilliseconds);
    }
    private async Task DispatchNotifications() { try { await notifications.Dispatch(settings); } catch (Exception ex) { monitorIssue = "Notification storage issue: " + ex.GetType().Name; } }
    private void Save() => Files.AtomicJson(ConfigPath, settings);
    private void RunAction(Action action) { interactionDepth++; try { action(); RefreshRows(); } catch (Exception ex) { System.Windows.MessageBox.Show(this, ex.Message, "XA Python Monitor", MessageBoxButton.OK, MessageBoxImage.Warning); } finally { interactionDepth--; } }
    private Button AddButton(Panel panel, string label, Action action) { var button = new Button { Content = label }; button.Click += (_, _) => RunAction(action); panel.Children.Add(button); return button; }
    private void RequireEditableOrder() { RequireNotShuttingDown(); if (startup.IsActive) throw new InvalidOperationException("Cancel the startup sequence before changing profiles or priority."); }
    private void AddProfile()
    {
        RequireEditableOrder(); var editor = new ProfileWindow(new Profile(), settings.Recovery) { Owner = this }; if (editor.ShowDialog() != true) return;
        SaveNewProfile(editor.Value);
    }
    private void EditProfile()
    {
        RequireEditableOrder(); var worker = Selected; if (worker == null) return;
        if (worker.CanStop) throw new InvalidOperationException("Stop this script and cancel its pending recovery before editing.");
        var copy = JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(worker.Profile))!;
        var editor = new ProfileWindow(copy, settings.Recovery) { Owner = this }; if (editor.ShowDialog() != true) return;
        SaveUpdatedProfile(worker, editor.Value);
    }
    private void StartWorker(Worker worker) { RequireNotShuttingDown(); startup.Cancel("Startup sequence canceled by individual Start."); worker.Start(); }
    private void StopWorker(Worker worker)
    {
        BeginShutdown([worker], false);
    }
    private void StartEnabled()
    {
        if (startup.IsActive) { startup.Cancel("Startup sequence canceled. Already-running scripts remain running."); return; }
        BeginEnabledStartup();
    }
    private void BeginEnabledStartup() { RequireNotShuttingDown(); startup.BeginAutoStart(workers, settings.Options); startup.Tick(); }
    private void StopAll()
    {
        BeginShutdown(workers.ToArray(), false);
    }
    private void MoveWorker(Worker worker, int direction)
    {
        RequireEditableOrder(); int from = workers.IndexOf(worker), to = from + direction; if (from < 0 || to < 0 || to >= workers.Count) return;
        var profile = settings.Profiles[from]; settings.Profiles.RemoveAt(from); settings.Profiles.Insert(to, profile);
        try { Save(); } catch { settings.Profiles.RemoveAt(to); settings.Profiles.Insert(from, profile); throw; }
        workers.RemoveAt(from); workers.Insert(to, worker); rows.Move(from, to); grid.SelectedItem = rows[to];
    }
    private void RemoveSelected()
    {
        RequireEditableOrder(); var worker = Selected; if (worker == null) return;
        if (worker.CanStop) throw new InvalidOperationException("Stop this script and cancel its pending recovery first.");
        if (System.Windows.MessageBox.Show(this, "Remove this profile? Saved logs and incident reports will remain.", "Remove", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        DeleteProfile(worker);
    }
    private void PersistOutputExpansion(bool expanded)
    {
        SaveOutputView(expanded: expanded);
    }
    private void SaveOutputView(bool? expanded = null, bool? large = null, bool? all = null, double? ratio = null, bool? auto = null)
    {
        if (updatingOutputView) return;
        var previous = (settings.OutputExpanded, settings.OutputDoubleHeight, settings.OutputShowAllRunning, settings.OutputPaneRatio, settings.OutputAutoScrollEnabled);
        settings.OutputExpanded = expanded ?? settings.OutputExpanded; settings.OutputDoubleHeight = large ?? settings.OutputDoubleHeight;
        settings.OutputShowAllRunning = all ?? settings.OutputShowAllRunning; settings.OutputPaneRatio = ratio ?? settings.OutputPaneRatio;
        settings.OutputAutoScrollEnabled = auto ?? settings.OutputAutoScrollEnabled;
        try { Save(); }
        catch (Exception ex) { (settings.OutputExpanded, settings.OutputDoubleHeight, settings.OutputShowAllRunning, settings.OutputPaneRatio, settings.OutputAutoScrollEnabled) = previous; monitorIssue = "Could not save log view: " + Files.Redact(ex.Message); }
        ApplyOutputLayout(); RefreshOutput();
    }
    private void ApplyOutputLayout()
    {
        updatingOutputView = true;
        try
        {
            double ratio = double.IsFinite(settings.OutputPaneRatio) ? Math.Clamp(settings.OutputPaneRatio, 0.1, 0.85) : 0.38;
            ratio = Math.Clamp(ratio * (settings.OutputDoubleHeight ? 2 : 1), 0.1, 0.85);
            bool expanded = settings.OutputExpanded;
            tableRow.Height = new GridLength(expanded ? 1 - ratio : 1, GridUnitType.Star); tableRow.MinHeight = 96;
            outputRow.Height = expanded ? new GridLength(ratio, GridUnitType.Star) : GridLength.Auto; outputRow.MinHeight = expanded ? 100 : 0;
            dividerRow.Height = new GridLength(expanded ? 6 : 0); outputDivider.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            outputPane.IsExpanded = expanded; showAllOutput.IsChecked = settings.OutputShowAllRunning;
            autoScrolling.IsChecked = settings.OutputAutoScrollEnabled; outputFollower.Enabled = settings.OutputAutoScrollEnabled;
            doubleOutputHeight.Content = settings.OutputDoubleHeight ? "Normal height" : "2× height";
        }
        finally { updatingOutputView = false; }
    }
    private void PersistDividerPosition()
    {
        if (!settings.OutputExpanded || tableRow.ActualHeight + outputRow.ActualHeight <= 0) return;
        double ratio = outputRow.ActualHeight / (tableRow.ActualHeight + outputRow.ActualHeight);
        SaveOutputView(ratio: Math.Clamp(ratio / (settings.OutputDoubleHeight ? 2 : 1), 0.1, 0.85));
    }
    private void DiscordSettings()
    {
        var dialog = new Window { Title = "Discord reporting", Icon = AppIcon.Image, Owner = this, Width = 570, Height = 340, Background = Background, Foreground = Foreground, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var stack = new StackPanel { Margin = new Thickness(24) }; dialog.Content = stack;
        stack.Children.Add(new TextBlock { Text = "Discord webhook (stored encrypted for this Windows user)", TextWrapping = TextWrapping.Wrap });
        var password = new PasswordBox { Margin = new Thickness(0, 12, 0, 14), Password = Secret.Unprotect(settings.ProtectedWebhook) }; stack.Children.Add(password);
        var include = new CheckBox { Content = "Include recent redacted output (may contain private data)", Foreground = Foreground, IsChecked = settings.SendOutputToDiscord }; stack.Children.Add(include);
        stack.Children.Add(new TextBlock { Text = "Leave empty to disable. Incident summaries are queued automatically; no test message is sent here. Native crash-file contents are not uploaded.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 18, 0, 20) });
        var save = new Button { Content = "Save", Padding = new Thickness(10) }; stack.Children.Add(save);
        save.Click += (_, _) => { if (password.Password.Length > 0 && !NotificationQueue.ValidWebhook(password.Password)) { System.Windows.MessageBox.Show("Use an HTTPS discord.com/api/webhooks/ URL."); return; } settings.ProtectedWebhook = password.Password.Length == 0 ? "" : Secret.Protect(password.Password); settings.SendOutputToDiscord = include.IsChecked == true; Save(); dialog.Close(); };
        dialog.ShowDialog();
    }
    private void ConfigureRecovery()
    {
        RequireEditableOrder();
        var dialog = new RecoverySettingsWindow(settings.Recovery) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Value is { } recovery) ApplyRecoverySettings(recovery);
    }
    private void ApplyRecoverySettings(RecoverySettings recovery)
    {
        recovery.Validate();
        var shared = settings.Recovery;
        settings.Recovery = recovery;
        try { Save(); }
        finally { settings.Recovery = shared; }
        // Workers share this instance, so only apply policy after persistence succeeds.
        shared.CopyFrom(recovery);
    }
    private void RefreshRows()
    {
        for (int i = 0; i < rows.Count; i++) rows[i].Refresh(i, rows.Count, !startup.IsActive && !shutdownInProgress, !shutdownInProgress);
        startupStatus.Text = $"{workers.Count} profiles - {workers.Count(w => w.IsRunning)} running | {(shutdownInProgress ? shutdownStatus : startup.Status)}";
        startEnabled.Content = startup.IsActive ? "Cancel startup" : "▶ Start enabled";
        startEnabled.IsEnabled = !shutdownInProgress && (startup.IsActive || workers.Any(w => w.Profile.AutoStart)); stopAll.IsEnabled = !shutdownInProgress && (startup.IsActive || workers.Any(w => w.CanStop));
        foreach (var button in profileButtons) button.IsEnabled = !startup.IsActive && !shutdownInProgress;
        status.Text = monitorIssue.Length > 0 ? monitorIssue : notifications.Status + (healthTuningStatus.Length > 0 ? "    |    " + healthTuningStatus : "") + "    |    Close → tray    |    " + apiStatus; RefreshOutput(); RefreshOutputWindows();
    }
    private void RefreshOutput()
    {
        if (settings.OutputShowAllRunning)
        {
            if (!outputPane.IsExpanded) { detail.Text = "RECENT OUTPUT  •  All running scripts  •  Click to expand"; return; }
            var combined = OutputView.CaptureRunning(workers);
            detail.Text = $"RECENT OUTPUT  •  All running scripts ({combined.RunningCount})";
            SetOutputText(combined.RunningCount == 0 ? "No scripts are running. Start an enabled script to see combined logs." : combined.Output); return;
        }
        if (Selected is not { } worker) { detail.Text = "RECENT OUTPUT  •  Select a script  •  Click to collapse/expand"; SetOutputText(""); return; }
        var snapshot = worker.GetSnapshot(); detail.Text = $"RECENT OUTPUT  •  {snapshot.Name}  •  {snapshot.MemoryMb:0.0} MB  •  {snapshot.CrashLogging}";
        if (!outputPane.IsExpanded) return;
        SetOutputText(worker.GetTail());
    }
    private void SetOutputText(string text)
    {
        outputFollower.SetText(text);
    }
    internal void PreparePreview(bool collapsed, bool large = false, bool all = false) { SaveOutputView(expanded: !collapsed, large: large, all: all); if (rows.Count > 0) grid.SelectedItem = rows[0]; RefreshRows(); }
    internal void VerifyUi(Action<bool, string> check)
    {
        static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) yield return match;
                foreach (var nested in Descendants<T>(child)) yield return nested;
            }
        }
        if (rows.Count < 3) throw new InvalidOperationException("UI checks require isolated example profiles.");
        var original = rows[0]; var before = grid.ItemsSource; grid.SelectedItem = original; RefreshRows();
        check(ReferenceEquals(before, grid.ItemsSource) && ReferenceEquals(grid.SelectedItem, original), "Timer refresh preserves rows and selected worker identity");
        check(grid.RowHeight == 32 && !grid.CanUserSortColumns, "Compact rows preserve startup-order display");
        check(grid.Columns[0] is DataGridTemplateColumn && grid.Columns[^1] is DataGridTemplateColumn, "Left process controls and right ordering controls exist");
        check(startEnabled.Content.ToString()!.Contains("Start enabled") && !startEnabled.IsEnabled, "Bulk start is labeled Start enabled and disables when no scripts are selected");
        MoveWorker(original.Worker, 1); RefreshRows();
        check(ReferenceEquals(rows[1], original) && ReferenceEquals(Selected, original.Worker), "Move down preserves selected worker identity");
        var saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath))!;
        check(saved.Profiles[1].Id == original.Worker.Profile.Id, "Startup priority is saved in profile order");
        MoveWorker(original.Worker, -1); RefreshRows();
        check(ReferenceEquals(rows[0], original) && !rows[0].CanMoveUp && !rows[^1].CanMoveDown, "Move up restores order and boundary arrows disable");
        Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        grid.UpdateLayout(); var row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(original);
        check(row != null && row.IsSelected && ((SolidColorBrush)row.Background).Color == ((SolidColorBrush)Brush("#29445E")).Color, "Inactive selected row uses the dark selection color (actual " + row?.Background + ", selected " + row?.IsSelected + ")");
        var cells = Descendants<DataGridCell>(row!).ToArray();
        check(cells.Length == grid.Columns.Count && cells.All(cell => cell.IsSelected && cell.Background is SolidColorBrush brush && brush.Color == ((SolidColorBrush)Brush("#29445E")).Color), "Every selected cell retains the dark theme when focus is outside the table");
        var arrow = Descendants<Button>(row!).Single(button => AutomationProperties.GetName(button) == "Move down in startup order");
        arrow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); grid.UpdateLayout();
        check(ReferenceEquals(rows[1], original) && ReferenceEquals(Selected, original.Worker), "Actual row arrow routes to its bound worker and preserves selection");
        row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(original);
        Descendants<Button>(row).Single(button => AutomationProperties.GetName(button) == "Move up in startup order").RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); grid.UpdateLayout();
        check(ReferenceEquals(rows[0], original) && rows.Select(r => r.Worker.Profile.Id).SequenceEqual(settings.Profiles.Select(p => p.Id)), "Actual up arrow restores matching table and saved startup order");
        double expandedTable = grid.ActualHeight; outputPane.IsExpanded = false; ((FrameworkElement)Content).UpdateLayout();
        check(grid.ActualHeight > expandedTable + 150, "Collapsing output returns its space to the script table");
        saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath))!;
        check(!saved.OutputExpanded, "Collapsed output preference persists");
        outputPane.IsExpanded = true; ((FrameworkElement)Content).UpdateLayout();
        check(Math.Abs(grid.ActualHeight - expandedTable) < 2, "Expanding output restores its original table allocation");
        VerifyOutputUi(check);
        var sharedRecovery = settings.Recovery;
        var originalRecovery = JsonSerializer.Deserialize<RecoverySettings>(JsonSerializer.Serialize(sharedRecovery))!;
        ApplyRecoverySettings(new RecoverySettings { RestartOnExit = false, RestartOnInactivity = false, InactivitySeconds = 10800 });
        saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath))!;
        check(ReferenceEquals(settings.Recovery, sharedRecovery) && !sharedRecovery.RestartOnExit && !sharedRecovery.RestartOnInactivity && saved.Recovery.InactivitySeconds == 10800, "Global recovery changes persist and preserve the live worker policy reference");
        ApplyRecoverySettings(originalRecovery);
        RecoverySettingsWindow.VerifyUi(check);
        MonitorSettingsWindow.VerifyUi(check);
        grid.UpdateLayout(); row = (DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(original);
        var auto = Descendants<Button>(row).Single(button => AutomationProperties.GetName(button) == "Enable this script for Start enabled and application startup");
        auto.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); RefreshRows(); grid.UpdateLayout();
        saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath))!;
        check(original.AutoStart && saved.Profiles[0].AutoStart && !original.Worker.IsRunning, "Row recycle button persists startup selection without launching a worker");
        check(startEnabled.IsEnabled, "Enabling a script makes Start enabled available");
        check(((SolidColorBrush)auto.Background).Color == ((SolidColorBrush)Brush("#167966")).Color, "Enabled startup button has a visible selected color");
        auto.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); RefreshRows();
        check(!original.AutoStart, "Row startup selection toggles off");
        check(!startEnabled.IsEnabled, "Disabling the final selected script disables Start enabled");
        var sharedOptions = settings.Options; ApplyMonitorOptions(new MonitorOptions { AutoStartDelaySeconds = 7 });
        saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath))!;
        check(ReferenceEquals(sharedOptions, settings.Options) && saved.Options.AutoStartDelaySeconds == 7 && sharedOptions.AutoStartDelaySeconds == 7, "Monitor settings persist before updating the shared live policy");
        ApplyMonitorOptions(new MonitorOptions());
        VerifyLogInteractions(check);
        VerifyShutdownUi(check);
    }
    private void VerifyOutputUi(Action<bool, string> check)
    {
        void Layout() { Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); ((FrameworkElement)Content).UpdateLayout(); }
        Layout(); double normalHeight = output.ActualHeight;
        doubleOutputHeight.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout();
        var saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath))!;
        check(output.ActualHeight > normalHeight * 1.8 && settings.OutputDoubleHeight && saved.OutputDoubleHeight, "Double-height logs visibly expand and persist the preference");
        doubleOutputHeight.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Layout();
        check(Math.Abs(output.ActualHeight - normalHeight) < 2, "Normal height restores the original log allocation");
        double originalHeight = Height; Height += 320; Layout();
        check(output.ActualHeight > normalHeight + 90, "Log viewport grows when the window grows instead of retaining a fixed pixel height");
        Height = originalHeight; Layout();
        tableRow.Height = new GridLength(0.45, GridUnitType.Star); outputRow.Height = new GridLength(0.55, GridUnitType.Star); Layout();
        outputDivider.RaiseEvent(new DragCompletedEventArgs(0, -80, false) { RoutedEvent = Thumb.DragCompletedEvent }); Layout();
        saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath))!;
        check(outputDivider.IsVisible && Math.Abs(saved.OutputPaneRatio - 0.55) < 0.02, "Divider resize stores the chosen relative log-pane height");
        showAllOutput.IsChecked = true; Layout();
        saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath))!;
        check(saved.OutputShowAllRunning && detail.Text.Contains("All running scripts (0)") && output.Text.Contains("No scripts are running"), "Show all running persists and displays a clear empty-running state");
        grid.SelectedItem = rows[1]; Layout();
        check(settings.OutputShowAllRunning && detail.Text.Contains("All running"), "Selecting another table row does not cancel the combined-output view");
        showAllOutput.IsChecked = false; Layout();
        check(detail.Text.Contains(rows[1].Worker.Profile.Name), "Turning off Show all running restores the selected script's log view");
        grid.SelectedItem = rows[0]; SaveOutputView(ratio: 0.38); Layout();
    }
    private void ShowWindow() { Show(); WindowState = WindowState.Normal; Activate(); }
    private void Quit()
    {
        BeginShutdown(workers.ToArray(), true);
    }
}
