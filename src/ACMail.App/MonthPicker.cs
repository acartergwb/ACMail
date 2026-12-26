using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using static ACMail.App.CalendarParts;

namespace ACMail.App;

/// <summary>A small month to pick a day from.</summary>
public sealed class MonthPicker : StackPanel
{
    private readonly TextBlock _name = Words("", strong: true);
    private readonly Button[] _days = new Button[42];
    private readonly TextBlock[] _letters = new TextBlock[7];
    private DateTime _month;
    private Func<DateTime, bool> _selected = _ => false;

    public event Action<DateTime>? Picked;

    public MonthPicker()
    {
        var head = new DockPanel { Margin = new Thickness(8, 0, 0, 4) };
        foreach (var (icon, name, months) in new[] { ("Right", "Month after", 1), ("Left", "Month before", -1) })
        {
            var button = new Button { Content = Sign(icon, 14), Style = (Style)Application.Current.FindResource("IconOnly"), Width = 26, Height = 30, ToolTip = name }.Named(name);
            button.Click += (_, _) => { _month = _month.AddMonths(months); Fill(); };
            DockPanel.SetDock(button, Dock.Right);
            head.Children.Add(button);
        }
        _name.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(_name);
        Children.Add(head);

        var names = new UniformGrid { Columns = 7 };
        for (var i = 0; i < 7; i++)
        {
            var letter = _letters[i] = Words("", "Second", 12);
            (letter.HorizontalAlignment, letter.Height) = (HorizontalAlignment.Center, 22);
            names.Children.Add(letter);
        }
        Children.Add(names);

        var days = new UniformGrid { Columns = 7 };
        KeyboardNavigation.SetDirectionalNavigation(days, KeyboardNavigationMode.Contained);
        for (var i = 0; i < _days.Length; i++)
        {
            var day = _days[i] = new Button { Style = (Style)Application.Current.FindResource("DayCell") };
            day.Click += (_, _) => Picked?.Invoke((DateTime)day.Tag);
            days.Children.Add(day);
        }
        Children.Add(days);
    }

    /// <summary>Goes to the month of a day, and marks the days that are on show.</summary>
    public void Show(DateTime day, Func<DateTime, bool> selected)
    {
        (_month, _selected) = (new DateTime(day.Year, day.Month, 1), selected);
        Fill();
    }

    private void Fill()
    {
        _name.Text = _month.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
        var first = Weeks.Start(_month);
        for (var i = 0; i < 7; i++) _letters[i].Text = CultureInfo.CurrentCulture.DateTimeFormat.GetShortestDayName(Weeks.Days[i])[..1];
        var shown = Weeks.In(_month) * 7;
        for (var i = 0; i < _days.Length; i++)
        {
            var (cell, day) = (_days[i], first.AddDays(i));
            cell.Visibility = i < shown ? Visibility.Visible : Visibility.Collapsed;
            (cell.Tag, cell.Content) = (day, day.Day.ToString(CultureInfo.CurrentCulture));
            var today = day == DateTime.Today;
            (cell.Uid, cell.FontWeight) = (today ? "today" : "", today ? FontWeights.SemiBold : FontWeights.Normal);
            if (today) cell.SetResourceReference(BackgroundProperty, "Accent"); else if (_selected(day)) cell.SetResourceReference(BackgroundProperty, "Selected"); else cell.Background = System.Windows.Media.Brushes.Transparent;
            cell.SetResourceReference(Control.ForegroundProperty, today ? "OnAccent" : day.Month == _month.Month ? "Text" : "Second");
            cell.Named(day.ToString("D", CultureInfo.CurrentCulture) + (today ? ", today" : ""));
        }
    }
}

/// <summary>Weeks start on the day the person chose, everywhere in the calendar.</summary>
internal static class Weeks
{
    private static int First => ((App)Application.Current).Preferences.WeekStartsSunday ? 0 : 1;

    /// <summary>The days of the week, in order.</summary>
    public static IReadOnlyList<DayOfWeek> Days => Enumerable.Range(First, 7).Select(d => (DayOfWeek)(d % 7)).ToList();
    public static DateTime Start(DateTime day) => day.Date.AddDays(-(((int)day.DayOfWeek + 7 - First) % 7));
    /// <summary>How many weeks a month has days in.</summary>
    public static int In(DateTime month) => ((new DateTime(month.Year, month.Month, 1).AddMonths(1).AddDays(-1) - Start(new(month.Year, month.Month, 1))).Days / 7) + 1;
}
