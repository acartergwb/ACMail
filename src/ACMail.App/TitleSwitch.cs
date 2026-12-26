using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using static ACMail.App.CalendarParts;

namespace ACMail.App;

/// <summary>Goes between Mail and Calendar. It has the place in the title bar where Windows would write the app's name.</summary>
internal sealed class TitleSwitch : TitlePart
{
    private const int NonClient = 1, NoCaption = 0x1, NoIcon = 0x2;

    private readonly RadioButton _mail, _calendar;
    private readonly Border _badge;
    private readonly TextBlock _unread = Words("", "OnAccent", 10, true);
    private string _count = "";

    public TitleSwitch(Window owner, Action<bool> calendarAsked) : base(owner, "Mail and Calendar")
    {
        HideName(new WindowInteropHelper(owner).Handle);
        (_unread.HorizontalAlignment, _unread.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
        _badge = new Border { Height = 13, MinWidth = 13, CornerRadius = new CornerRadius(6.5), Padding = new Thickness(3, 0, 3, 0), Margin = new Thickness(20, 1, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Child = _unread, Visibility = Visibility.Collapsed, IsHitTestVisible = false }.Colored(Border.BackgroundProperty, "Accent");
        (_mail, _calendar) = (Side("Mail", "Ctrl+1"), Side("Calendar", "Ctrl+2"));
        _mail.IsChecked = true;
        _mail.Checked += (_, _) => calendarAsked(false);
        _calendar.Checked += (_, _) => calendarAsked(true);
        Content = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0), Children = { new Grid { Children = { _mail, _badge } }, _calendar } };
        Begin();

        static RadioButton Side(string name, string key) =>
            new RadioButton { Content = Sign(name), ToolTip = $"{name} ({key})", GroupName = "Sides", Width = 38, Focusable = false, Style = (Style)Application.Current.FindResource("TitleBarChoice") }.Named(name);
    }

    public bool IsCalendar { set { (value ? _calendar : _mail).IsChecked = true; ShowUnread(); } }

    /// <summary>How much is unread in the inbox. Said while the inbox itself is out of sight.</summary>
    public string Unread { set { _count = value; ShowUnread(); } }

    private void ShowUnread()
    {
        var seen = _count != "" && _calendar.IsChecked == true;
        _unread.Text = _count.Length > 2 ? "99+" : _count;
        _badge.Visibility = seen ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(_mail, seen ? $"Mail, {_count} unread" : "Mail");
    }

    protected override int PlaceAt(int inside, int buttons, int width) => inside;

    /// <summary>Has Windows leave out the name and the icon. The taskbar goes on showing them.</summary>
    private static void HideName(nint window)
    {
        var options = new Options { Flags = NoCaption | NoIcon, Mask = NoCaption | NoIcon };
        _ = SetWindowThemeAttribute(window, NonClient, ref options, Marshal.SizeOf<Options>());
    }

    [StructLayout(LayoutKind.Sequential)] private struct Options { public int Flags, Mask; }
    [DllImport("uxtheme.dll")] private static extern int SetWindowThemeAttribute(nint window, int kind, ref Options options, int size);
}
