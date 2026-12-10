using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace PythonMonitor;

internal static class ConsoleShutdown
{
    private sealed record Inspection(int[] Processes, string Error);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(uint pid);
    [DllImport("kernel32.dll")] private static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetConsoleProcessList([Out] uint[] processes, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GenerateConsoleCtrlEvent(uint signal, uint group);
    // GUI launchers can inherit an ignore-CTRL+C attribute; do not pass it to Python.
    internal static void EnableChildInterrupts() => SetConsoleCtrlHandler(IntPtr.Zero, false);
    private static int[] Members()
    {
        var ids = new uint[256]; uint count = GetConsoleProcessList(ids, (uint)ids.Length);
        return count is 0 or > 256 ? [] : ids.Take((int)count).Select(id => checked((int)id)).Order().ToArray();
    }
    internal static int RunHelper(string[] args)
    {
        try
        {
            if (args.Length != 4 || !int.TryParse(args[1], out int pid) || !long.TryParse(args[2], out long created) || !Guid.TryParseExact(args[3], "N", out _)) return 2;
            using var pipe = new NamedPipeClientStream(".", "PythonMonitor-stop-" + args[3], PipeDirection.InOut);
            pipe.Connect(5000);
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
            using var target = Process.GetProcessById(pid);
            FreeConsole();
            if (target.StartTime.ToUniversalTime().ToFileTimeUtc() != created || !AttachConsole((uint)pid))
            { writer.WriteLine(JsonSerializer.Serialize(new Inspection([], "No supported console is available for this worker."))); return 3; }
            try
            {
                SetConsoleCtrlHandler(IntPtr.Zero, true);
                int[] members = Members();
                writer.WriteLine(JsonSerializer.Serialize(new Inspection(members, "")));
                if (reader.ReadLine() != "signal" || !members.SequenceEqual(Members())) return 4;
                bool sent = GenerateConsoleCtrlEvent(0, 0);
                if (sent) target.WaitForExit(500); // Keep the console attached while its asynchronous control event is delivered.
                writer.WriteLine(sent ? "sent" : "Console shutdown signal could not be delivered.");
                return sent ? 0 : 5;
            }
            finally { FreeConsole(); }
        }
        catch { return 6; }
    }
    internal static async Task<string> RequestAsync(int pid, long created, ProcessJob job)
    {
        string key = Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream("PythonMonitor-stop-" + key, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (string argument in new[] { "--console-shutdown", pid.ToString(), created.ToString(), key }) info.ArgumentList.Add(argument);
        using var helper = Process.Start(info) ?? throw new IOException("Could not start the shutdown helper.");
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
            var inspection = JsonSerializer.Deserialize<Inspection>(await reader.ReadLineAsync(timeout.Token) ?? "null");
            if (inspection == null) return "Shutdown helper did not return console information.";
            if (inspection.Error.Length > 0) return inspection.Error;
            // CTRL+C broadcasts within a console; refuse consoles shared with unrelated processes.
            if (!inspection.Processes.Contains(pid) || inspection.Processes.Any(id => id != helper.Id && !job.Contains(id))) return "Console is shared with an unrelated process; shutdown signal was refused.";
            await writer.WriteLineAsync("signal".AsMemory(), timeout.Token);
            return await reader.ReadLineAsync(timeout.Token) == "sent" ? "CTRL+C shutdown requested; waiting for script cleanup." : "Console shutdown signal was not delivered.";
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException) { return "Graceful shutdown request unavailable: " + ex.GetType().Name; }
        finally
        {
            pipe.Dispose();
            if (!helper.HasExited) { try { helper.Kill(true); } catch (InvalidOperationException) { } }
        }
    }
}
