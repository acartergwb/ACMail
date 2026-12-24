using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ACMail.App;

/// <summary>Gives Windows' own title bar the color of the window under it. Windows 10 ignores this and keeps its usual color.</summary>
internal static class TitleBar
{
    private const int CaptionColor = 35;

    public static void Match(Window window)
    {
        var app = (App)Application.Current;
        window.SourceInitialized += (_, _) => Paint();
        app.ColorsChanged += Paint;
        window.Closed += (_, _) => app.ColorsChanged -= Paint;

        void Paint()
        {
            if (window.Background is not SolidColorBrush { Color: var c }) return;
            var color = c.R | c.G << 8 | c.B << 16;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, CaptionColor, ref color, sizeof(int));
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
