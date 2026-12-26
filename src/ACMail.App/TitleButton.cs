using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;

namespace ACMail.App;

/// <summary>
/// Something in a window's title bar. The title bar is drawn by Windows and takes no controls, so this is
/// a small window of its own that keeps to its place and never takes the focus.
/// </summary>
internal abstract class TitlePart : Window
{
    private const int PositionChanged = 0x47, ExtendedStyle = -20, NoActivate = 0x08000000, ToolWindow = 0x80, CaptionButtons = 5;
    private const int NearestScreen = 2;
    private const uint KeepSizeOrderAndFocus = 0x1 | 0x4 | 0x10;

    private readonly nint _owner;
    private readonly HwndSource _ownerSource;

    protected TitlePart(Window owner, string title)
    {
        (Owner, Title, WindowStyle, AllowsTransparency, ResizeMode, ThemeMode, FontSize) = (owner, title, WindowStyle.None, true, ResizeMode.NoResize, ThemeMode.None, 12);
        (ShowActivated, ShowInTaskbar, Background, SizeToContent) = (false, false, System.Windows.Media.Brushes.Transparent, SizeToContent.Width);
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
    }

    /// <summary>To be called once the part has its content.</summary>
    protected void Begin() { if (Owner.IsVisible) Show(); }

    /// <summary>Where the part starts, given where the window's inside and its own buttons start, all in pixels of the screen.</summary>
    protected abstract int PlaceAt(int inside, int buttons, int width);

    private void OnOwnerShown(object sender, DependencyPropertyChangedEventArgs e) { if (Owner.IsVisible) { Show(); Place(); } else Hide(); }

    private nint OnOwnerMessage(nint window, int message, nint wide, nint low, ref bool handled)
    {
        if (message == PositionChanged) Place();
        return 0;
    }

    /// <summary>
    /// As high as the part of the title bar that can be seen. A window that fills the screen has the top of
    /// its title bar above the edge of the screen, so its own corner can't be gone by.
    /// </summary>
    private void Place()
    {
        var self = new WindowInteropHelper(this).Handle;
        var inside = new Corner();
        var screen = new Screen { Size = Marshal.SizeOf<Screen>() };
        if (self == 0 || !GetWindowRect(_owner, out var owner) || !ClientToScreen(_owner, ref inside) || DwmGetWindowAttribute(_owner, CaptionButtons, out var buttons, Marshal.SizeOf<Box>()) != 0) return;
        var top = owner.Top + buttons.Top;
        if (IsZoomed(_owner) && GetMonitorInfo(MonitorFromWindow(_owner, NearestScreen), ref screen)) top = Math.Max(top, screen.All.Top);
        if (inside.Y <= top) return;
        // Not the width Windows has for this one: after the text changed, that is still the old width.
        var (across, down) = _ownerSource.CompositionTarget?.TransformToDevice is { } scale ? (scale.M11, scale.M22) : (1, 1);
        SetWindowPos(self, 0, PlaceAt(inside.X, owner.Left + buttons.Left, (int)Math.Ceiling(ActualWidth * across)), top, 0, 0, KeepSizeOrderAndFocus);
        var height = (inside.Y - top) / down;
        if (Math.Abs(Height - height) > .1 || double.IsNaN(Height)) Height = height;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Box { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Screen { public int Size; public Box All, Work; public int Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct Corner { public int X, Y; }
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out Box value, int size);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Box box);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint window);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, int otherwise);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref Screen screen);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Corner corner);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint window, int index, int value);
}

/// <summary>A button beside Minimize, and like it: no box until it is pointed at.</summary>
internal sealed class TitleButton : TitlePart
{
    private readonly TextBlock _words = CalendarParts.Words("", "Accent", 12, true);
    private readonly string _text, _brief;

    /// <param name="brief">For a window without room for all of the text.</param>
    public TitleButton(Window owner, string text, string brief, string hint, Action clicked) : base(owner, text)
    {
        (_text, _brief, _words.Text, _words.VerticalAlignment, _words.Margin) = (text, brief, text, VerticalAlignment.Center, new Thickness(7, 0, 0, 0));
        var button = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { CalendarParts.Sign("Refresh", 13, "Accent"), _words } }, ToolTip = hint, Padding = new Thickness(13, 0, 13, 0), Focusable = false, Style = (Style)FindResource("TitleBarButton") }.Named(text);
        button.Click += (_, _) => { IsEnabled = false; clicked(); };
        Content = button;
        Begin();
    }

    public bool IsBrief { set => _words.Text = value ? _brief : _text; }

    protected override int PlaceAt(int inside, int buttons, int width) => buttons - width;
}
