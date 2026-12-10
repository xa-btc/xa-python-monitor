using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace PythonMonitor;

public sealed class RecoverySettingsWindow : Window
{
    public RecoverySettings? Value { get; private set; }

    public RecoverySettingsWindow(RecoverySettings current)
    {
        Title = "Global automatic recovery"; Width = 570; Height = 535; MinWidth = 500; MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ApplyTheme(this);
        var root = new DockPanel { Margin = new Thickness(24) }; Content = root;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var save = new Button { Content = "Save recovery settings", IsDefault = true };
        actions.Children.Add(cancel); actions.Children.Add(save); DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions);
        var fields = new StackPanel(); root.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        fields.Children.Add(new TextBlock { Text = "Automatic recovery", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        fields.Children.Add(Note("These settings apply to every script using global recovery. New profiles use them by default."));
        var exits = Toggle("Restart after an unexpected exit (including exit code 0)", current.RestartOnExit);
        var inactivity = Toggle("Restart after extended inactivity", current.RestartOnInactivity);
        fields.Children.Add(exits); fields.Children.Add(inactivity);
        var hours = Field(fields, "Inactivity before restart (hours)", FormatHours(current.InactivitySeconds));
        var delay = Field(fields, "Restart delay (seconds)", current.RestartDelaySeconds.ToString(CultureInfo.CurrentCulture));
        var limit = Field(fields, "Maximum automatic restarts per script per budget window", current.RestartLimit.ToString(CultureInfo.CurrentCulture));
        fields.Children.Add(Note("Inactivity means no matching progress message, or no output when a profile has no progress filter. Recovery force-stops the process and its children before relaunching; choose a timeout longer than normal quiet periods."));
        fields.Children.Add(Note("Manual Stop keeps a script stopped. The budget window in Settings limits repeated restart loops; 0 disables automatic attempts."));
        inactivity.Checked += (_, _) => hours.IsEnabled = true;
        inactivity.Unchecked += (_, _) => hours.IsEnabled = false;
        hours.IsEnabled = inactivity.IsChecked == true;
        save.Click += (_, _) =>
        {
            try
            {
                var candidate = new RecoverySettings
                {
                    RestartOnExit = exits.IsChecked == true,
                    RestartOnInactivity = inactivity.IsChecked == true,
                    InactivitySeconds = ParseHours(hours.Text),
                    RestartDelaySeconds = int.Parse(delay.Text.Trim(), CultureInfo.CurrentCulture),
                    RestartLimit = int.Parse(limit.Text.Trim(), CultureInfo.CurrentCulture)
                };
                candidate.Validate(); Value = candidate; DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Check recovery settings", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
    }

    internal static string FormatHours(int seconds) => (seconds / 3600m).ToString("0.########", CultureInfo.CurrentCulture);

    internal static int ParseHours(string text)
    {
        if (!decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.CurrentCulture, out var hours) || hours <= 0 || hours > 168)
            throw new ArgumentException("Inactivity timeout must be greater than 0 and at most 168 hours.");
        return checked((int)decimal.Round(hours * 3600m, 0, MidpointRounding.AwayFromZero));
    }

    internal static string Describe(RecoverySettings settings) =>
        $"Global settings: exit recovery {(settings.RestartOnExit ? "on" : "off")}; inactivity recovery {(settings.RestartOnInactivity ? "on" : "off")} after {FormatHours(settings.InactivitySeconds)} hours; {settings.RestartDelaySeconds}-second delay; up to {settings.RestartLimit} restarts per script per configured budget window.";

    internal static void VerifyUi(Action<bool, string> check)
    {
        var original = new RecoverySettings();
        var cancelled = new RecoverySettingsWindow(original);
        bool? cancelResult = RunOffscreen(cancelled, () =>
        {
            var exits = Named<CheckBox>(cancelled, "Restart after an unexpected exit (including exit code 0)");
            var inactivity = Named<CheckBox>(cancelled, "Restart after extended inactivity");
            var hours = Named<TextBox>(cancelled, "Inactivity before restart (hours)");
            check(exits.IsChecked == true && inactivity.IsChecked == true && ParseHours(hours.Text) == 7200 && cancelled.Value == null, "Recovery dialog defaults both automatic recovery toggles on with a two-hour timeout");
            inactivity.IsChecked = false;
            check(!hours.IsEnabled, "Turning inactivity recovery off disables its timeout field");
            exits.IsChecked = false;
            Named<TextBox>(cancelled, "Restart delay (seconds)").Text = "45";
            check(original.RestartOnExit && original.RestartOnInactivity && original.RestartDelaySeconds == 30 && cancelled.Value == null, "Unsaved recovery edits do not mutate the active policy");
            InvokeButton(cancelled, "Cancel");
        });
        check(cancelResult == false && cancelled.Value == null && original.RestartOnExit && original.RestartOnInactivity && original.RestartDelaySeconds == 30, "Recovery Cancel discards edits without changing the active policy");

        var saved = new RecoverySettingsWindow(original);
        bool? saveResult = RunOffscreen(saved, () =>
        {
            Named<CheckBox>(saved, "Restart after an unexpected exit (including exit code 0)").IsChecked = false;
            var inactivity = Named<CheckBox>(saved, "Restart after extended inactivity");
            inactivity.IsChecked = false; inactivity.IsChecked = true;
            var hours = Named<TextBox>(saved, "Inactivity before restart (hours)");
            check(hours.IsEnabled, "Turning inactivity recovery back on enables its timeout field");
            hours.Text = 2.5m.ToString(CultureInfo.CurrentCulture);
            Named<TextBox>(saved, "Restart delay (seconds)").Text = "60";
            Named<TextBox>(saved, "Maximum automatic restarts per script per budget window").Text = "7";
            InvokeButton(saved, "Save recovery settings");
        });
        check(saveResult == true && saved.Value is { RestartOnExit: false, RestartOnInactivity: true, InactivitySeconds: 9000, RestartDelaySeconds: 60, RestartLimit: 7 } && !ReferenceEquals(saved.Value, original), "Recovery Save returns validated toggle, hours, delay, and budget edits in a new policy");
        check(original.RestartOnExit && original.RestartOnInactivity && original.InactivitySeconds == 7200 && original.RestartDelaySeconds == 30 && original.RestartLimit == 3, "Saving recovery settings leaves the caller's original policy unchanged");

        var disabled = new RecoverySettingsWindow(saved.Value!);
        bool? disabledResult = RunOffscreen(disabled, () =>
        {
            Named<CheckBox>(disabled, "Restart after extended inactivity").IsChecked = false;
            InvokeButton(disabled, "Save recovery settings");
        });
        check(disabledResult == true && disabled.Value is { RestartOnInactivity: false, InactivitySeconds: 9000 }, "Saving with inactivity recovery off preserves its configured timeout");

        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            foreach (string culture in new[] { "en-US", "fr-FR" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                check(new[] { 5, 6, 60, 7200, 604800 }.All(seconds => ParseHours(FormatHours(seconds)) == seconds), $"Recovery hours preserve exact second thresholds in {culture}");
                check(ParseHours(2.5m.ToString(CultureInfo.CurrentCulture)) == 9000, $"Recovery hours accept the current decimal separator in {culture}");
                string wrongSeparator = culture == "en-US" ? "2,5" : "2.5";
                bool rejected = false;
                try { ParseHours(wrongSeparator); } catch (ArgumentException) { rejected = true; }
                check(rejected, $"Recovery hours reject a foreign decimal separator in {culture}");
            }
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }

        var profile = new Profile();
        var profileWindow = new ProfileWindow(profile, new RecoverySettings { InactivitySeconds = 14400 });
        RunOffscreen(profileWindow, () =>
        {
            var inherit = Controls<CheckBox>(profileWindow).Single(control => Equals(control.Content, "Use global recovery settings"));
            var localTimeout = Named<TextBox>(profileWindow, "Inactivity before restart (hours)");
            var warning = Named<TextBox>(profileWindow, "Missing progress warning in seconds (does not restart)");
            var grace = Named<TextBox>(profileWindow, "Startup grace in seconds");
            check(inherit.IsChecked == true && !localTimeout.IsEnabled && warning.IsEnabled && grace.IsEnabled, "Profile inheritance disables recovery overrides while leaving warning and startup grace editable");
            check(Controls<TextBlock>(profileWindow).Any(text => text.Text.Contains("Using global recovery.", StringComparison.Ordinal) && text.Text.Contains("after 4 hours", StringComparison.Ordinal)), "Profile displays the supplied global recovery policy");
            inherit.IsChecked = false;
            check(localTimeout.IsEnabled && Named<TextBox>(profileWindow, "Restart delay in seconds").IsEnabled, "Disabling profile inheritance enables per-script recovery overrides");
            inherit.IsChecked = true;
            check(!localTimeout.IsEnabled && profile.UseGlobalRecovery, "Restoring profile inheritance disables overrides without saving profile edits");
            profileWindow.Close();
        });
    }

    internal static bool? RunOffscreen(Window window, Action interact)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -10000; window.Top = -10000; window.ShowInTaskbar = false; window.ShowActivated = false;
        Exception? failure = null;
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        timeout.Tick += (_, _) => { failure = new TimeoutException("Recovery UI interaction did not close its dialog."); window.Close(); };
        window.Loaded += (_, _) => window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            try { interact(); }
            catch (Exception ex) { failure = ex; window.Close(); }
        }));
        bool? result;
        timeout.Start();
        try { result = window.ShowDialog(); }
        finally { timeout.Stop(); if (window.IsVisible) window.Close(); }
        if (failure != null) throw new InvalidOperationException("Recovery UI check failed: " + failure.Message, failure);
        return result;
    }

    internal static void InvokeButton(Window window, string label)
    {
        var button = Controls<Button>(window).Single(control => Equals(control.Content, label));
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static T Named<T>(DependencyObject root, string label) where T : DependencyObject => Controls<T>(root).Single(control => AutomationProperties.GetName(control) == label);

    private static IEnumerable<T> Controls<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T matching) yield return matching;
        foreach (object child in LogicalTreeHelper.GetChildren(root))
            if (child is DependencyObject dependency)
                foreach (T control in Controls<T>(dependency)) yield return control;
    }

    internal static void ApplyTheme(Window window)
    {
        window.Icon = AppIcon.Image; window.Background = Brush("#10151E"); window.Foreground = Brush("#E6ECF5"); window.FontFamily = new FontFamily("Segoe UI"); window.FontSize = 13;
        var border = new FrameworkElementFactory(typeof(Border)); border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty)); border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        var content = new FrameworkElementFactory(typeof(ContentPresenter)); content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center); content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center); border.AppendChild(content);
        window.Resources.Add(typeof(Button), new Style(typeof(Button))
        {
            Setters = { new Setter(Control.TemplateProperty, new ControlTemplate(typeof(Button)) { VisualTree = border }), new Setter(Control.BackgroundProperty, Brush("#26354B")), new Setter(Control.ForegroundProperty, Brush("#E6ECF5")), new Setter(Control.PaddingProperty, new Thickness(12, 8, 12, 8)), new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0)) },
            Triggers = { new Trigger { Property = UIElement.IsMouseOverProperty, Value = true, Setters = { new Setter(Control.BackgroundProperty, Brush("#36516F")) } }, new Trigger { Property = UIElement.IsEnabledProperty, Value = false, Setters = { new Setter(UIElement.OpacityProperty, 0.4) } } }
        });
        window.Resources.Add(typeof(TextBox), new Style(typeof(TextBox))
        {
            Setters = { new Setter(Control.BackgroundProperty, Brush("#1E2939")), new Setter(Control.ForegroundProperty, Brush("#E6ECF5")), new Setter(Control.BorderBrushProperty, Brush("#425770")), new Setter(Control.PaddingProperty, new Thickness(8)), new Setter(TextBox.CaretBrushProperty, Brushes.White), new Setter(Control.MinHeightProperty, 32d) },
            Triggers = { new Trigger { Property = UIElement.IsEnabledProperty, Value = false, Setters = { new Setter(UIElement.OpacityProperty, 0.45) } } }
        });
        window.Resources.Add(typeof(CheckBox), new Style(typeof(CheckBox))
        {
            Setters = { new Setter(Control.ForegroundProperty, Brush("#E6ECF5")), new Setter(FrameworkElement.MarginProperty, new Thickness(0, 12, 0, 3)) },
            Triggers = { new Trigger { Property = UIElement.IsEnabledProperty, Value = false, Setters = { new Setter(UIElement.OpacityProperty, 0.45) } } }
        });
    }

    private static CheckBox Toggle(string label, bool value)
    {
        var toggle = new CheckBox { Content = label, IsChecked = value };
        AutomationProperties.SetName(toggle, label); return toggle;
    }

    private static TextBox Field(Panel parent, string label, string value)
    {
        parent.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 10, 0, 5) });
        var input = new TextBox { Text = value }; AutomationProperties.SetName(input, label); parent.Children.Add(input); return input;
    }

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brush("#9DABC0"), Margin = new Thickness(0, 8, 0, 4), LineHeight = 19 };
    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));
}
