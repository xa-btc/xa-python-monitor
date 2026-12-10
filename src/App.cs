using System.IO;
using System.Windows;
using System.Windows.Media;

namespace PythonMonitor;

public sealed class App : System.Windows.Application
{
    private static Mutex? singleton;
    public static string DataRoot { get; private set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Python Monitor");
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--console-shutdown")) { Environment.Exit(ConsoleShutdown.RunHelper(args)); return; }
        if (args.Contains("--shutdown-test")) { Environment.Exit(ShutdownTests.Run()); return; }
        if (args.Contains("--shutdown-forced-host-test")) { Environment.Exit(ShutdownTests.RunForcedHost(args)); return; }
        if (args.Contains("--self-test")) { Environment.Exit(SelfTests.Run()); return; }
        if (args.Contains("--behavior-test")) { Environment.Exit(HealthTests.RunBehaviorSuite()); return; }
        if (args.Contains("--preview"))
        {
            DataRoot = Path.Combine(Path.GetTempPath(), "PythonMonitor-preview-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(DataRoot);
            if (args.Contains("--sample") || args.Contains("--ui-test"))
            {
                var examples = new Settings { Profiles = new[] { "Example watcher", "Example feed", "Example worker" }.Select(name => new Profile { Name = name, Python = Environment.ProcessPath!, Script = Path.Combine(DataRoot, name + ".py"), WorkingDirectory = DataRoot, StartupReadyContains = ["READY"] }).ToList() };
                Files.AtomicJson(Path.Combine(DataRoot, "settings.json"), examples);
            }
            var previewApp = new App(); var window = new MainWindow();
            // Create the real WPF presentation source offscreen so DataGrid
            // selection, templates and star widths follow normal window layout.
            window.Left = -10000; window.Top = -10000; window.ShowInTaskbar = false; window.ShowActivated = false; window.Show();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
            if (args.Contains("--api-test"))
            {
                var checks = new List<string>();
                int result = 0;
                try
                {
                    window.EnableLocalApi(Path.Combine(DataRoot, "xapr", "control-api"));
                    if (window.Api == null) throw new InvalidOperationException("Isolated local API did not start.");
                    var frame = new System.Windows.Threading.DispatcherFrame();
                    var task = Task.Run(() => ApiTests.RunAsync(window.Api, DataRoot, checks));
                    _ = task.ContinueWith(_ => window.Dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
                    System.Windows.Threading.Dispatcher.PushFrame(frame);
                    task.GetAwaiter().GetResult();
                    Files.AtomicJson(Path.Combine(AppContext.BaseDirectory, "api-test-results.json"), new { passed = true, checks, evidence = DataRoot });
                }
                catch (Exception ex)
                {
                    result = 1;
                    Files.AtomicJson(Path.Combine(AppContext.BaseDirectory, "api-test-results.json"), new { passed = false, checks, error = ex.ToString(), evidence = DataRoot });
                }
                finally { window.DisableLocalApi(); }
                Environment.Exit(result); return;
            }
            window.PreparePreview(args.Contains("--collapsed"), args.Contains("--large-output"), args.Contains("--all-output"));
            var root = (System.Windows.FrameworkElement)window.Content;
            root.UpdateLayout();
            if (args.Contains("--ui-test"))
            {
                var checks = new List<string>();
                try { window.VerifyUi((condition, name) => { if (!condition) throw new InvalidOperationException(name); checks.Add(name); }); }
                catch (Exception ex) { Files.AtomicJson(Path.Combine(AppContext.BaseDirectory, "ui-test-results.json"), new { passed = false, checks, error = ex.Message }); Environment.Exit(1); return; }
                Files.AtomicJson(Path.Combine(AppContext.BaseDirectory, "ui-test-results.json"), new { passed = true, checks });
                window.PreparePreview(args.Contains("--collapsed"), args.Contains("--large-output"), args.Contains("--all-output")); root.UpdateLayout();
            }
            int width = (int)Math.Ceiling(root.ActualWidth + root.Margin.Left + root.Margin.Right);
            int height = (int)Math.Ceiling(root.ActualHeight + root.Margin.Top + root.Margin.Bottom);
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(root);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder(); png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            string previewName = "preview" + (args.Contains("--collapsed") ? "-collapsed" : "") + (args.Contains("--large-output") ? "-large" : "") + (args.Contains("--all-output") ? "-all" : "") + ".png";
            using (var file = File.Create(Path.Combine(AppContext.BaseDirectory, previewName))) png.Save(file);
            Environment.Exit(0); return;
        }
        singleton = new Mutex(true, "Local\\PythonMonitor-" + Environment.UserName, out bool created);
        if (!created) { System.Windows.MessageBox.Show("XA Python Monitor is already running. Check the notification area."); return; }
        Directory.CreateDirectory(DataRoot);
        var app = new App();
        app.DispatcherUnhandledException += (_, e) =>
        {
            try { File.WriteAllText(Path.Combine(DataRoot, "monitor-crash.txt"), Files.Redact(e.Exception.ToString())); } catch { }
            System.Windows.MessageBox.Show("XA Python Monitor encountered an error. Details were written to monitor-crash.txt. " + e.Exception.Message, "XA Python Monitor");
            e.Handled = true;
        };
        MainWindow? mainWindow = null;
        try
        {
            mainWindow = new MainWindow(applyLocalTuning: true);
            if (!args.Contains("--no-api")) mainWindow.EnableLocalApi();
            mainWindow.Loaded += (_, _) => mainWindow.StartConfiguredProfiles();
            app.Run(mainWindow);
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(DataRoot, "monitor-crash.txt"), Files.Redact(ex.ToString())); System.Windows.MessageBox.Show("Unable to open XA Python Monitor. Existing configuration was preserved. " + ex.Message); }
        finally { mainWindow?.DisableLocalApi(); singleton.ReleaseMutex(); singleton.Dispose(); }
    }
}
