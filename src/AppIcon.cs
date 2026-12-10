using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PythonMonitor;

internal static class AppIcon
{
    private static readonly Uri ResourceUri = new("pack://application:,,,/assets/icons/windows/app.ico", UriKind.Absolute);
    private static ImageSource? image;

    public static ImageSource Image
    {
        get
        {
            if (image != null) return image;
            var frame = BitmapFrame.Create(ResourceUri, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            frame.Freeze();
            return image = frame;
        }
    }

    public static System.Drawing.Icon CreateTrayIcon()
    {
        using var stream = Application.GetResourceStream(ResourceUri)!.Stream;
        using var icon = new System.Drawing.Icon(stream, System.Windows.Forms.SystemInformation.SmallIconSize);
        return (System.Drawing.Icon)icon.Clone();
    }
}
