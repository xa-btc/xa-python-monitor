using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace PythonMonitor;

public sealed class MonitorSettingsWindow : Window
{
    public MonitorOptions? Value { get; private set; }
    private readonly Dictionary<string, FrameworkElement> inputs = [];
    private static readonly (string Group, string Property, string Label)[] Fields =
    [
        ("Application startup", "AutoStartEnabled", "Enable selected scripts on application startup"),
        ("Application startup", "AutoStartInitialDelaySeconds", "Initial startup delay (seconds; 0 = none)"),
        ("Application startup", "AutoStartDelaySeconds", "Delay between script launches (seconds; 0 = none)"),
        ("Application startup", "ReadinessStableSeconds", "Readiness startup stability (seconds; 0 = none)"),
        ("Health reporting", "TransientErrorGraceSeconds", "Retryable error grace (seconds; 0 = immediate)"),
        ("Health reporting", "ErrorAlertsEnabled", "Report configured errors"),
        ("Health reporting", "RepeatErrorAlertsEnabled", "Repeat alerts for the same unresolved error group"),
        ("Health reporting", "ErrorReportIntervalSeconds", "Minimum error report interval (seconds; 0 = none)"),
        ("Health reporting", "ProgressAlertsEnabled", "Report overdue progress"),
        ("Health reporting", "MonitorIntervalMilliseconds", "Monitoring interval (milliseconds)"),
        ("Shutdown", "ShutdownGraceSeconds", "Wait for script cleanup (seconds; 0 = skip cleanup wait)"),
        ("Shutdown", "ShutdownForceWaitSeconds", "Wait for forced termination and final log drain (seconds)"),
        ("Recovery timing", "RecoveryBackoffEnabled", "Increase delay after repeated recovery attempts"),
        ("Recovery timing", "RecoveryMaximumDelaySeconds", "Maximum recovery delay (seconds)"),
        ("Recovery timing", "RecoveryBudgetWindowSeconds", "Recovery attempt budget window (seconds)"),
        ("Discord delivery", "DiscordRetryEnabled", "Retry failed Discord reports"),
        ("Discord delivery", "DiscordBackoffEnabled", "Increase delay after repeated Discord failures"),
        ("Discord delivery", "DiscordTimeoutSeconds", "Discord request timeout (seconds)"),
        ("Discord delivery", "DiscordRetryDelaySeconds", "Initial Discord retry delay (seconds)"),
        ("Discord delivery", "DiscordMaximumRetryDelaySeconds", "Maximum Discord retry delay (seconds)"),
        ("Discord delivery", "DiscordRateLimitFallbackSeconds", "Discord rate limit fallback (seconds)"),
        ("Discord delivery", "DiscordPermanentErrorDelaySeconds", "Delay after rejected Discord requests (seconds)"),
        ("Discord delivery", "DiscordMaximumAttempts", "Discord attempt limit per report (0 = unlimited)")
    ];

    public MonitorSettingsWindow(MonitorOptions current)
    {
        Title = "XA Python Monitor settings"; Width = 660; Height = 760; MinWidth = 550; MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; RecoverySettingsWindow.ApplyTheme(this);
        var root = new DockPanel { Margin = new Thickness(24) }; Content = root;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var save = new Button { Content = "Save settings", IsDefault = true };
        actions.Children.Add(new Button { Content = "Cancel", IsCancel = true }); actions.Children.Add(save);
        DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions);
        var fields = new StackPanel(); root.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        fields.Children.Add(new TextBlock { Text = "Select each script's ↻ button to enable startup. Start enabled and application startup launch only selected scripts in saved table order using these delays. These settings do not register the app with Windows. Per-script health filters and inactivity checks are in Edit; recovery toggles and initial retry budgets are in Recovery settings. Discord Retry-After always takes precedence.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSlateGray });
        string previousGroup = "";
        foreach (var field in Fields)
        {
            if (field.Group != previousGroup) { fields.Children.Add(new TextBlock { Text = field.Group, FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 20, 0, 8) }); previousGroup = field.Group; }
            var property = typeof(MonitorOptions).GetProperty(field.Property)!;
            FrameworkElement input;
            if (property.PropertyType == typeof(bool)) input = new CheckBox { Content = field.Label, IsChecked = (bool)property.GetValue(current)! };
            else
            {
                fields.Children.Add(new TextBlock { Text = field.Label, Margin = new Thickness(0, 10, 0, 5) });
                input = new TextBox { Text = ((int)property.GetValue(current)!).ToString(CultureInfo.CurrentCulture) };
            }
            AutomationProperties.SetName(input, field.Property); inputs.Add(field.Property, input); fields.Children.Add(input);
        }
        save.Click += (_, _) =>
        {
            try
            {
                var candidate = new MonitorOptions();
                foreach (var (name, input) in inputs)
                    typeof(MonitorOptions).GetProperty(name)!.SetValue(candidate, input is CheckBox toggle ? (object)(toggle.IsChecked == true) : int.Parse(((TextBox)input).Text.Trim(), CultureInfo.CurrentCulture));
                candidate.Validate(); Value = candidate; DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Check settings", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
    }

    internal static void VerifyUi(Action<bool, string> check)
    {
        var original = new MonitorOptions(); var cancelled = new MonitorSettingsWindow(original);
        RecoverySettingsWindow.RunOffscreen(cancelled, () =>
        {
            ((TextBox)cancelled.inputs["AutoStartDelaySeconds"]).Text = "8";
            check(original.AutoStartDelaySeconds == 3 && cancelled.Value == null, "Unsaved timing edits leave active settings unchanged");
            RecoverySettingsWindow.InvokeButton(cancelled, "Cancel");
        });
        check(cancelled.Value == null, "Timing dialog Cancel discards edits");
        var saved = new MonitorSettingsWindow(original);
        RecoverySettingsWindow.RunOffscreen(saved, () =>
        {
            ((TextBox)saved.inputs["AutoStartDelaySeconds"]).Text = "0";
            ((TextBox)saved.inputs["TransientErrorGraceSeconds"]).Text = "60";
            ((CheckBox)saved.inputs["DiscordRetryEnabled"]).IsChecked = false;
            RecoverySettingsWindow.InvokeButton(saved, "Save settings");
        });
        check(saved.Value is { AutoStartDelaySeconds: 0, TransientErrorGraceSeconds: 60, DiscordRetryEnabled: false } && original.AutoStartDelaySeconds == 3, "Timing Save validates zero-delay startup and retry options in a new settings object");
        check(Fields.Select(f => f.Property).Order().SequenceEqual(typeof(MonitorOptions).GetProperties().Select(p => p.Name).Order()), "All operational timing and retry options are exposed in Settings");
    }
}
