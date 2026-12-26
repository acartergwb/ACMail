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
    private const uint KeepSizeOrderAndFocus = 0x1 | 0x4 | 0x10;

    private readonly nint _owner;
    private readonly HwndSource _ownerSource;

    protected TitlePart(Window owner, string title)
    {
        (Owner, Title, WindowStyle, AllowsTransparency, ResizeMode, ThemeMode, FontSize) = (owner, title, WindowStyle.None, true, ResizeMode.NoResize, ThemeMode.None, 12);
        (ShowActivated, ShowInTaskbar, Background, SizeToContent) = (false, false, System.Windows.Media.Brushes.Transparent, SizeToContent.WidthAndHeight);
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
    protected abstract int PlaceAt(int inside, int buttons, int width, double scale);

    private void OnOwnerShown(object sender, DependencyPropertyChangedEventArgs e) { if (Owner.IsVisible) { Show(); Place(); } else Hide(); }

    private nint OnOwnerMessage(nint window, int message, nint wide, nint low, ref bool handled)
    {
        if (message == PositionChanged) Place();
        return 0;
    }

    private void Place()
    {
        var self = new WindowInteropHelper(this).Handle;
        var inside = new Corner();
        if (self == 0 || !GetWindowRect(_owner, out var owner) || !GetWindowRect(self, out var me) || !ClientToScreen(_owner, ref inside) || DwmGetWindowAttribute(_owner, CaptionButtons, out var buttons, Marshal.SizeOf<Box>()) != 0) return;
        var scale = _ownerSource.CompositionTarget?.TransformToDevice.M11 ?? 1;
        SetWindowPos(self, 0, PlaceAt(inside.X, owner.Left + buttons.Left, me.Right - me.Left, scale), owner.Top + buttons.Top + (buttons.Bottom - buttons.Top - (me.Bottom - me.Top)) / 2, 0, 0, KeepSizeOrderAndFocus);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Box { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Corner { public int X, Y; }
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out Box value, int size);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Box box);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Corner corner);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint window, int index, int value);
}

/// <summary>A button beside Minimize.</summary>
internal sealed class TitleButton : TitlePart
{
    private const double Gap = 8;
    private readonly Button _button;
    private readonly string _text, _brief;

    /// <param name="brief">For a window without room for all of the text.</param>
    public TitleButton(Window owner, string text, string brief, string hint, Action clicked) : base(owner, text)
    {
        (_text, _brief) = (text, brief);
        _button = new Button { Content = text, ToolTip = hint, Height = 24, Padding = new Thickness(10, 0, 10, 0), Focusable = false, Style = (Style)FindResource("Outlined") };
        _button.SetResourceReference(BackgroundProperty, "Back");
        _button.SetResourceReference(ForegroundProperty, "Accent");
        _button.SetResourceReference(BorderBrushProperty, "Accent");
        AutomationProperties.SetName(_button, text);
        _button.Click += (_, _) => { IsEnabled = false; clicked(); };
        Content = _button;
        Begin();
    }

    public bool IsBrief { set => _button.Content = value ? _brief : _text; }

    protected override int PlaceAt(int inside, int buttons, int width, double scale) => buttons - width - (int)(Gap * scale);
}
