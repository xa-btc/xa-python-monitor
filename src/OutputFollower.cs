using System.Windows.Controls;
using System.Windows.Threading;

namespace PythonMonitor;

internal sealed class OutputFollower(TextBox textBox) : IDisposable
{
    private DispatcherOperation? pending;
    private bool enabled = true, disposed;

    internal bool Enabled
    {
        get => enabled;
        set
        {
            if (enabled == value) return;
            enabled = value; CancelPending();
            if (enabled) Follow();
        }
    }

    internal void SetText(string text)
    {
        if (disposed || textBox.Text == text) return;
        CancelPending();
        double vertical = textBox.VerticalOffset, horizontal = textBox.HorizontalOffset;
        int start = textBox.SelectionStart, length = textBox.SelectionLength;
        textBox.Text = text;
        textBox.Select(Math.Min(start, text.Length), Math.Min(length, Math.Max(0, text.Length - start)));
        if (enabled) Follow();
        else
        {
            textBox.UpdateLayout();
            textBox.ScrollToVerticalOffset(vertical); textBox.ScrollToHorizontalOffset(horizontal);
        }
    }

    private void Follow()
    {
        if (disposed || pending?.Status == DispatcherOperationStatus.Pending) return;
        // Wait until WPF has measured the new text before following its last line.
        pending = textBox.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            pending = null;
            if (disposed || !enabled) return;
            double horizontal = textBox.HorizontalOffset;
            textBox.UpdateLayout(); textBox.ScrollToEnd(); textBox.ScrollToHorizontalOffset(horizontal);
        }));
    }

    private void CancelPending() { pending?.Abort(); pending = null; }
    public void Dispose() { disposed = true; CancelPending(); }
}
