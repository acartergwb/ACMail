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
    private const double Edge = 10, RoomForAll = 200;
    private const int NonClient = 1, NoCaption = 0x1, NoIcon = 0x2;

    private readonly RadioButton _mail, _calendar;
    private readonly UIElement _mailIcon;
    private readonly Border _badge;
    private readonly TextBlock _unread = Words("", "Accent", 12, true);
    private string _count = "";

    public TitleSwitch(Window owner, Action<bool> calendarAsked) : base(owner, "Mail and Calendar")
    {
        HideName(new WindowInteropHelper(owner).Handle);
        (_unread.HorizontalAlignment, _unread.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
        _badge = new Border { Height = 18, MinWidth = 20, CornerRadius = new CornerRadius(9), Padding = new Thickness(6, 0, 6, 0), Margin = new Thickness(5, 0, 0, 0), Child = _unread, Visibility = Visibility.Collapsed }.Colored(Border.BackgroundProperty, "AccentBack");
        _mail = Half("Mail", "Ctrl+1", _badge);
        _calendar = Half("Calendar", "Ctrl+2");
        _mailIcon = ((StackPanel)_mail.Content).Children[0];
        Grid.SetColumn(_calendar, 1);
        _mail.IsChecked = true;
        _mail.Checked += (_, _) => calendarAsked(false);
        _calendar.Checked += (_, _) => calendarAsked(true);
        var halves = new Grid { ColumnDefinitions = { new() { Width = new GridLength(47, GridUnitType.Star) }, new() { Width = new GridLength(53, GridUnitType.Star) } }, Children = { _mail, _calendar } };
        (SizeToContent, Height) = (SizeToContent.Manual, 28);
        Content = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(1), Child = halves }.Colored(Border.BackgroundProperty, "Surface").Colored(Border.BorderBrushProperty, "Line");
        Begin();

        static RadioButton Half(string name, string key, UIElement? more = null)
        {
            var icon = Sign(name, 16);
            icon.Margin = new Thickness(0, 0, 5, 0);
            // With less room at the sides than other choices have, for the narrowest sidebar.
            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-9, 0, -9, 0), Children = { icon, new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center } } };
            if (more != null) line.Children.Add(more);
            var half = new RadioButton { Content = line, ToolTip = $"{name} ({key})", GroupName = "Sides", Focusable = false, Style = (Style)Application.Current.FindResource("Segment"), Height = 24 }.Named(name);
            half.Checked += (_, _) => icon.SetResourceReference(ACMail.App.Icon.ForegroundProperty, "Accent");
            half.Unchecked += (_, _) => icon.ClearValue(ACMail.App.Icon.ForegroundProperty);
            return half;
        }
    }

    public bool IsCalendar { set { (value ? _calendar : _mail).IsChecked = true; ShowUnread(); } }

    /// <summary>How much is unread in the inbox. Said while the inbox itself is out of sight.</summary>
    public string Unread { set { _count = value; ShowUnread(); } }

    private void ShowUnread()
    {
        _unread.Text = _count;
        // In the narrowest sidebar a longer number takes the place of the icon.
        _mailIcon.Visibility = Width + 2 * Edge < RoomForAll && _count.Length > 1 && _calendar.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        _badge.Visibility = _count != "" && _calendar.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(_mail, _badge.Visibility == Visibility.Visible ? $"Mail, {_count} unread" : "Mail");
    }

    /// <summary>As wide as the sidebar under it.</summary>
    public double SideWidth { set { Width = value - 2 * Edge; ShowUnread(); } }

    protected override int PlaceAt(int inside, int buttons, int width, double scale) => inside + (int)(Edge * scale);

    /// <summary>Has Windows leave out the name and the icon. The taskbar goes on showing them.</summary>
    private static void HideName(nint window)
    {
        var options = new Options { Flags = NoCaption | NoIcon, Mask = NoCaption | NoIcon };
        _ = SetWindowThemeAttribute(window, NonClient, ref options, Marshal.SizeOf<Options>());
    }

    [StructLayout(LayoutKind.Sequential)] private struct Options { public int Flags, Mask; }
    [DllImport("uxtheme.dll")] private static extern int SetWindowThemeAttribute(nint window, int kind, ref Options options, int size);
}
