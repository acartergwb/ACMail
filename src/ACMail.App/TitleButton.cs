using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;

namespace ACMail.App;

/// <summary>
/// A button in a window's title bar, beside Minimize. The title bar is drawn by Windows and takes no
/// controls, so this is a small window of its own that keeps to its place and never takes the focus.
/// </summary>
internal sealed class TitleButton : Window
{
    private const int PositionChanged = 0x47, ExtendedStyle = -20, NoActivate = 0x08000000, ToolWindow = 0x80, CaptionButtons = 5;
    private const uint KeepSizeOrderAndFocus = 0x1 | 0x4 | 0x10;
    private const double Gap = 8;

    private readonly nint _owner;
    private readonly HwndSource _ownerSource;

    public TitleButton(Window owner, string text, string hint, Action clicked)
    {
        (Owner, Title, WindowStyle, AllowsTransparency, ResizeMode, ThemeMode, FontSize) = (owner, text, WindowStyle.None, true, ResizeMode.NoResize, ThemeMode.None, 12);
        (ShowActivated, ShowInTaskbar, Background, SizeToContent) = (false, false, System.Windows.Media.Brushes.Transparent, SizeToContent.WidthAndHeight);
        var button = new Button { Content = text, ToolTip = hint, Height = 24, Padding = new Thickness(10, 0, 10, 0), Focusable = false, Style = (Style)FindResource("Outlined") };
        button.SetResourceReference(Control.BackgroundProperty, "Back");
        button.SetResourceReference(Control.ForegroundProperty, "Accent");
        button.SetResourceReference(Control.BorderBrushProperty, "Accent");
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => { IsEnabled = false; clicked(); };
        Content = button;

        _owner = new WindowInteropHelper(owner).Handle;
        _ownerSource = HwndSource.FromHwnd(_owner)!;
        SourceInitialized += (_, _) =>
        {
            var self = new WindowInteropHelper(this).Handle;
            _ = SetWindowLong(self, ExtendedStyle, GetWindowLong(self, ExtendedStyle) | NoActivate | ToolWindow);
        };
        SizeChanged += (_, _) => Place();
        _ownerSource.AddHook(OnOwnerMessage);
        owner.IsVisibleChanged += OnOwnerShown;
        Closed += (_, _) => { _ownerSource.RemoveHook(OnOwnerMessage); owner.IsVisibleChanged -= OnOwnerShown; };
        if (owner.IsVisible) Show();
    }

    private void OnOwnerShown(object sender, DependencyPropertyChangedEventArgs e) { if (Owner.IsVisible) { Show(); Place(); } else Hide(); }

    private nint OnOwnerMessage(nint window, int message, nint wide, nint low, ref bool handled)
    {
        if (message == PositionChanged) Place();
        return 0;
    }

    private void Place()
    {
        var self = new WindowInteropHelper(this).Handle;
        if (self == 0 || !GetWindowRect(_owner, out var owner) || !GetWindowRect(self, out var me) || DwmGetWindowAttribute(_owner, CaptionButtons, out var buttons, Marshal.SizeOf<Box>()) != 0) return;
        var scale = _ownerSource.CompositionTarget?.TransformToDevice.M11 ?? 1;
        SetWindowPos(self, 0, owner.Left + buttons.Left - (me.Right - me.Left) - (int)(Gap * scale), owner.Top + buttons.Top + (buttons.Bottom - buttons.Top - (me.Bottom - me.Top)) / 2, 0, 0, KeepSizeOrderAndFocus);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Box { public int Left, Top, Right, Bottom; }
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out Box value, int size);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Box box);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint window, int index, int value);
}
