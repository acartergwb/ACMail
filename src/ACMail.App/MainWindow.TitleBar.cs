using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using ACMail.Core;

namespace ACMail.App;

/// <summary>
/// The window's own title bar, in place of the one Windows draws. It is part of the window, so what is in it
/// moves with the window, and it is as high when the window fills the screen as when it doesn't.
/// </summary>
public partial class MainWindow
{
    private const double BarHeight = 36;
    private const int HitTest = 0x84, OverMaximize = 9, PointerMoved = 0xA0, PointerLeft = 0x2A2, PointerMovedInside = 0x200, Pressed = 0xA1, Released = 0xA2, NearestScreen = 2;

    private bool _telling;

    private void StartTitleBar()
    {
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = BarHeight, GlassFrameThickness = new Thickness(0, 1, 0, 0), CornerRadius = default, UseAeroCaptionButtons = false });
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)!.AddHook(OnBarMessage);
        StateChanged += (_, _) => FitToScreen();
        SizeChanged += (_, _) => FitToScreen();
        Activated += (_, _) => WindowButtons.Opacity = 1;
        Deactivated += (_, _) => WindowButtons.Opacity = .5;
    }

    /// <summary>Windows makes a window that fills the screen a little larger than the screen. What is in it keeps inside.</summary>
    private void FitToScreen()
    {
        var full = WindowState == WindowState.Maximized;
        MaximizeIcon.Data = (Geometry)FindResource(full ? "IconRestore" : "IconMaximize");
        MaximizeButton.ToolTip = full ? "Restore" : "Maximize";
        AutomationProperties.SetName(MaximizeButton, full ? "Restore" : "Maximize");
        var window = new WindowInteropHelper(this).Handle;
        var screen = new Screen { Size = Marshal.SizeOf<Screen>() };
        if (!full || !GetWindowRect(window, out var at) || !GetMonitorInfo(MonitorFromWindow(window, NearestScreen), ref screen)) { Shell.Margin = default; return; }
        var scale = VisualTreeHelper.GetDpi(this);
        double Over(int by, double each) => Math.Max(0, by) / each;
        Shell.Margin = new Thickness(Over(screen.Work.Left - at.Left, scale.DpiScaleX), Over(screen.Work.Top - at.Top, scale.DpiScaleY), Over(at.Right - screen.Work.Right, scale.DpiScaleX), Over(at.Bottom - screen.Work.Bottom, scale.DpiScaleY));
    }

    /// <summary>
    /// Windows 11 shows its choice of layouts while the pointer is on Maximize, but only for a window that says so.
    /// Windows then also keeps the pointer to itself there, so pressing the button is seen to here.
    /// </summary>
    private nint OnBarMessage(nint window, int message, nint wide, nint low, ref bool handled)
    {
        switch (message)
        {
            case HitTest when IsOverMaximize(low):
                handled = true;
                return OverMaximize;
            case PointerMoved or PointerLeft or PointerMovedInside:
                MaximizeButton.Tag = message == PointerMoved && wide == OverMaximize ? "pointed" : null;
                break;
            case Pressed when wide == OverMaximize:
                handled = true;
                break;
            case Released when wide == OverMaximize:
                handled = true;
                ToggleMaximized();
                break;
        }
        return 0;
    }

    private bool IsOverMaximize(nint low)
    {
        if (!MaximizeButton.IsVisible) return false;
        var at = MaximizeButton.PointFromScreen(new Point((short)(low & 0xFFFF), (short)(low >> 16 & 0xFFFF)));
        return at.X >= 0 && at.Y >= 0 && at.X < MaximizeButton.ActualWidth && at.Y < MaximizeButton.ActualHeight;
    }

    private void ToggleMaximized()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this); else SystemCommands.MaximizeWindow(this);
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void OnMaximize(object sender, RoutedEventArgs e) => ToggleMaximized();
    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

    // ---- what ACMail adds to it

    private void OnSideChosen(object sender, RoutedEventArgs e) { if (!_telling && IsInitialized) ShowSide(sender == CalendarChoice); }

    private void ShowSideChosen()
    {
        _telling = true;
        (_inCalendar ? CalendarChoice : MailChoice).IsChecked = true;
        _telling = false;
    }

    /// <summary>How much is unread in the inbox, and how many events are left today.</summary>
    private void ShowCounts()
    {
        Show(UnreadBadge, UnreadText, MailChoice, "Mail", "Ctrl+1", _unread, "unread");
        var left = Agenda.LeftToday(_events, DateTime.Now);
        Show(TodayBadge, TodayText, CalendarChoice, "Calendar", "Ctrl+2", left, left == 1 ? "event left today" : "events left today");

        static void Show(FrameworkElement badge, TextBlock text, FrameworkElement side, string name, string key, int count, string of)
        {
            text.Text = count > 99 ? "99+" : count.ToString(CultureInfo.CurrentCulture);
            badge.Visibility = When(count > 0);
            var said = count > 0 ? $"{name}, {count:N0} {of}" : name;
            AutomationProperties.SetName(side, said);
            side.ToolTip = $"{said} ({key})";
        }
    }

    private void ShowUpdate()
    {
        if (App.UpdateReady is not { } version) return;
        UpdateButton.ToolTip = $"Version {version} is ready";
        UpdateButton.Visibility = Visibility.Visible;
    }

    private void OnUpdate(object sender, RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = false;
        Update();
    }

    [StructLayout(LayoutKind.Sequential)] private struct Box { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Screen { public int Size; public Box All, Work; public int Flags; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Box box);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, int otherwise);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref Screen screen);
}
