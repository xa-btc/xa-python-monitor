using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace PythonMonitor;

public sealed class ProfileWindow : Window
{
    public Profile Value { get; }
    private readonly Dictionary<string, TextBox> fields = [];
    public ProfileWindow(Profile profile, RecoverySettings? globalRecovery = null)
    {
        Value = profile; Title = "Script profile"; Width = 740; Height = 820; MinHeight = 500;
        globalRecovery ??= new RecoverySettings();
        RecoverySettingsWindow.ApplyTheme(this);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var stack = new StackPanel { Margin = new Thickness(24) }; Content = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        stack.Children.Add(new TextBlock { Text = "Script settings and recovery", FontSize = 20, Margin = new Thickness(0, 0, 0, 16) });
        Field(stack, "Name", profile.Name);
        var autoStart = new CheckBox { Content = "Enable Start enabled and application startup (↻)", IsChecked = profile.AutoStart, Margin = new Thickness(0, 10, 0, 8) }; stack.Children.Add(autoStart);
        Field(stack, "Python executable", profile.Python, true);
        Field(stack, "Script path", profile.Script, true);
        Field(stack, "Working directory", profile.WorkingDirectory);
        Field(stack, "Arguments (one argument per line)", string.Join("\n", profile.Arguments), multiline: true);
        Field(stack, "Progress text (optional; empty means any output)", profile.ProgressContains);
        Field(stack, "Readiness markers (optional; any one literal substring per line)", string.Join("\n", profile.StartupReadyContains), multiline: true);
        stack.Children.Add(new TextBlock { Text = "Start enabled uses the configured time gap and does not require these markers. The optional readiness startup API waits for a matching non-error stdout message and the stability period in Settings. Empty markers use Progress text.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSlateGray, Margin = new Thickness(0, 4, 0, 8) });
        Field(stack, "Readiness startup timeout in seconds (5–3600)", profile.StartupTimeoutSeconds.ToString());
        Field(stack, "Error markers (one literal substring per line)", string.Join("\n", profile.ErrorContains), multiline: true);
        Field(stack, "Ignore error lines containing (one literal substring per line)", string.Join("\n", profile.ErrorIgnoreContains), multiline: true);
        Field(stack, "Retryable error lines containing (one literal substring per line)", string.Join("\n", profile.TransientErrorContains), multiline: true);
        Field(stack, "Recovery messages clearing retryable errors (one literal substring per line)", string.Join("\n", profile.ErrorRecoveryContains), multiline: true);
        Field(stack, "Error alert groups (one identifying substring per line)", string.Join("\n", profile.ErrorGroupContains), multiline: true);
        stack.Children.Add(new TextBlock { Text = "Ordinary stderr and WARNING/INFO output are not errors. Only configured markers qualify. Retryable errors allow the grace period in Settings before reporting; repeated failures do not extend that period. A matching non-error recovery line clears retryable status. Other errors and process exits remain visible.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSlateGray, Margin = new Thickness(0, 8, 0, 8) });
        var activity = new CheckBox { Content = "Check inactivity (disable for quiet, event-driven scripts)", IsChecked = profile.MonitorInactivity, Margin = new Thickness(0, 10, 0, 8) }; stack.Children.Add(activity);
        Field(stack, "Missing progress warning in seconds (does not restart)", profile.SilenceSeconds.ToString());
        Field(stack, "Startup grace in seconds", profile.StartupGraceSeconds.ToString());
        var inherit = new CheckBox { Content = "Use global recovery settings", IsChecked = profile.UseGlobalRecovery, Margin = new Thickness(0, 18, 0, 8) };
        stack.Children.Add(inherit);
        var globalSummary = new TextBlock { Text = RecoverySettingsWindow.Describe(globalRecovery), TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSlateGray, Margin = new Thickness(0, 0, 0, 8) };
        stack.Children.Add(globalSummary);
        var localRecovery = new StackPanel { Margin = new Thickness(12, 0, 0, 0) }; stack.Children.Add(localRecovery);
        localRecovery.Children.Add(new TextBlock { Text = "Per-script overrides", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        var exits = new CheckBox { Content = "Restart after unexpected exit (including exit code 0)", IsChecked = profile.RestartOnExit };
        var silence = new CheckBox { Content = "Restart after extended inactivity", IsChecked = profile.RestartOnSilence };
        localRecovery.Children.Add(exits); localRecovery.Children.Add(silence);
        Field(localRecovery, "Inactivity before restart (hours)", RecoverySettingsWindow.FormatHours(profile.InactivityRestartSeconds));
        Field(localRecovery, "Restart delay in seconds", profile.RestartDelaySeconds.ToString());
        Field(localRecovery, "Maximum automatic restarts per budget window", profile.RestartLimit.ToString());
        void UpdateInheritance()
        {
            localRecovery.IsEnabled = inherit.IsChecked != true;
            localRecovery.Opacity = localRecovery.IsEnabled ? 1 : 0.5;
            globalSummary.Text = (inherit.IsChecked == true ? "Using global recovery. " : "Using per-script overrides. ") + RecoverySettingsWindow.Describe(globalRecovery);
        }
        inherit.Checked += (_, _) => UpdateInheritance(); inherit.Unchecked += (_, _) => UpdateInheritance(); UpdateInheritance();
        stack.Children.Add(new TextBlock { Text = "Inactivity recovery force-stops the process and its children before relaunching. Set its timeout longer than normal quiet periods. Manual Stop keeps this script stopped.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSlateGray, Margin = new Thickness(0, 12, 0, 8) });
        Field(stack, "Existing crash-log directory (optional)", profile.CrashLogDirectory);
        Field(stack, "Crash-log filename pattern", profile.CrashLogPattern);
        Field(stack, "Additional secret values to redact (one per line)", string.Join("\n", profile.RedactValues), multiline: true);
        stack.Children.Add(new TextBlock { Text = "Output is a heuristic. A quiet script may be healthy; a stuck script may keep logging. No stdin or custom graceful-stop protocol is assumed. Existing crash-log support remains unverified until the script is reviewed.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSlateGray, Margin = new Thickness(0, 12, 0, 12) });
        var save = new Button { Content = "Save profile", Padding = new Thickness(14), Margin = new Thickness(0, 6, 0, 15) }; stack.Children.Add(save);
        save.Click += (_, _) =>
        {
            try
            {
                string Get(string key) => fields[key].Text.Trim();
                profile.Name = Get("Name"); profile.Python = Get("Python executable"); profile.Script = Get("Script path");
                profile.AutoStart = autoStart.IsChecked == true; profile.MonitorInactivity = activity.IsChecked == true;
                List<string> Lines(string key) => fields[key].Text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
                profile.ErrorIgnoreContains = Lines("Ignore error lines containing (one literal substring per line)");
                profile.TransientErrorContains = Lines("Retryable error lines containing (one literal substring per line)");
                profile.ErrorRecoveryContains = Lines("Recovery messages clearing retryable errors (one literal substring per line)");
                profile.ErrorGroupContains = Lines("Error alert groups (one identifying substring per line)");
                profile.WorkingDirectory = Get("Working directory"); if (profile.WorkingDirectory.Length == 0) profile.WorkingDirectory = Path.GetDirectoryName(profile.Script) ?? "";
                profile.Arguments = fields["Arguments (one argument per line)"].Text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
                profile.ProgressContains = Get("Progress text (optional; empty means any output)");
                profile.StartupReadyContains = fields["Readiness markers (optional; any one literal substring per line)"].Text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(value => value.Trim()).Where(value => value.Length > 0).ToList();
                profile.StartupTimeoutSeconds = int.Parse(Get("Readiness startup timeout in seconds (5–3600)"));
                profile.ErrorContains = fields["Error markers (one literal substring per line)"].Text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
                profile.SilenceSeconds = int.Parse(Get("Missing progress warning in seconds (does not restart)")); profile.StartupGraceSeconds = int.Parse(Get("Startup grace in seconds"));
                profile.UseGlobalRecovery = inherit.IsChecked == true;
                if (!profile.UseGlobalRecovery)
                {
                    profile.InactivityRestartSeconds = RecoverySettingsWindow.ParseHours(Get("Inactivity before restart (hours)"));
                    profile.RestartDelaySeconds = int.Parse(Get("Restart delay in seconds")); profile.RestartLimit = int.Parse(Get("Maximum automatic restarts per budget window"));
                    profile.RestartOnExit = exits.IsChecked == true; profile.RestartOnSilence = silence.IsChecked == true;
                }
                profile.CrashLogDirectory = Get("Existing crash-log directory (optional)"); profile.CrashLogPattern = Get("Crash-log filename pattern");
                profile.RedactValues = fields["Additional secret values to redact (one per line)"].Text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
                profile.Validate(); DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Check profile", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
    }
    private void Field(Panel stack, string label, string value, bool browse = false, bool multiline = false)
    {
        stack.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 5) });
        var row = new DockPanel(); stack.Children.Add(row);
        if (browse)
        {
            var button = new Button { Content = "Browse…", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(8, 0, 0, 0) }; DockPanel.SetDock(button, Dock.Right); row.Children.Add(button);
            button.Click += (_, _) => { var dialog = new Microsoft.Win32.OpenFileDialog { Filter = label == "Script path" ? "Python scripts|*.py|All files|*.*" : "Executables|*.exe" }; if (dialog.ShowDialog(this) == true) fields[label].Text = dialog.FileName; };
        }
        var input = new TextBox { Text = value, Background = new SolidColorBrush(Color.FromRgb(30, 41, 57)), Foreground = Brushes.WhiteSmoke, CaretBrush = Brushes.White, Padding = new Thickness(8), BorderBrush = Brushes.SlateGray, AcceptsReturn = multiline, MinHeight = multiline ? 65 : 32 };
        AutomationProperties.SetName(input, label);
        fields[label] = input; row.Children.Add(input);
    }
}
