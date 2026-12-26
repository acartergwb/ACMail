using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using ACMail.Core;
using static ACMail.App.CalendarParts;

namespace ACMail.App;

/// <summary>A whole month. A day with more events than fit says how many more, which leads to that day.</summary>
internal sealed class MonthView : DockPanel
{
    private const double NumberHeight = 34, EventHeight = 24;
    private readonly UniformGrid _names = new() { Columns = 7, Margin = new Thickness(0, 0, 0, 2) }, _cells = new() { Columns = 7 };
    private Action? _fill;
    private int _fits;

    public event Action<DateTime>? DayAsked;

    public MonthView()
    {
        for (var i = 0; i < 7; i++)
        {
            var name = Words("", "Second");
            name.Margin = new Thickness(12, 3, 4, 3);
            _names.Children.Add(name);
        }
        SetDock(_names, Dock.Top);
        Children.Add(_names);
        Children.Add(_cells);
        SizeChanged += (_, _) => { if (_fill != null && Fits() != _fits) _fill(); };
    }

    private int _weeks = 5;
    private int Fits() => Math.Max(1, (int)((Math.Max(0, ActualHeight - _names.ActualHeight) / _weeks - NumberHeight) / EventHeight));

    public void Fill(DateTime month, IReadOnlyList<Occurrence> events, DateTime today, (string, DateTime)? open, Action<FrameworkElement, Occurrence> pressed)
    {
        month = new DateTime(month.Year, month.Month, 1);
        for (var i = 0; i < 7; i++) ((TextBlock)_names.Children[i]).Text = CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(Weeks.Days[i]);
        _weeks = Weeks.In(month);
        _cells.Rows = _weeks;
        _fill = Draw;
        Draw();

        void Draw()
        {
            _fits = Fits();
            _cells.Children.Clear();
            for (var i = 0; i < _weeks * 7; i++) _cells.Children.Add(Cell(Weeks.Start(month).AddDays(i)));
        }

        Border Cell(DateTime day)
        {
            var isToday = day == today;
            var lines = new StackPanel { Margin = new Thickness(5, 4, 5, 0) };
            var number = new Button { Content = day.Day.ToString(CultureInfo.CurrentCulture), Style = (Style)FindResource("DayCell"), Uid = isToday ? "today" : "", MinWidth = 25, Padding = new Thickness(4, 0, 4, 0), FontSize = 13, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 3), FontWeight = isToday ? FontWeights.SemiBold : FontWeights.Normal, ToolTip = "Show this day" }.Named(EventWords.Day(day));
            number.SetResourceReference(Control.ForegroundProperty, isToday ? "OnAccent" : day.Month == month.Month ? "Text" : "Second");
            if (isToday) number.SetResourceReference(Control.BackgroundProperty, "Accent");
            number.Click += (_, _) => DayAsked?.Invoke(day);
            lines.Children.Add(number);

            var onDay = events.Where(o => o.IsOn(day)).OrderByDescending(o => o.IsLong).ThenBy(o => o.Start).ToList();
            var shown = onDay.Count > _fits ? _fits - 1 : onDay.Count;
            foreach (var o in onDay.Take(shown))
            {
                var block = Block(o, Words(TitleOf(o.Event)), open, pressed);
                (block.Height, block.Margin, block.Padding) = (EventHeight - 3, new Thickness(0, 0, 0, 3), new Thickness(6, 0, 6, 0));
                lines.Children.Add(block);
            }
            if (onDay.Count > shown)
            {
                var more = new Button { Content = Words(shown == 0 ? onDay.Count == 1 ? "1 event" : $"{onDay.Count} events" : $"{onDay.Count - shown} more", "Second"), Style = (Style)FindResource("Flat"), Height = EventHeight - 3, Padding = new Thickness(6, 0, 6, 0), HorizontalAlignment = HorizontalAlignment.Left }.Named($"{onDay.Count - shown} more on {EventWords.Day(day)}");
                more.Click += (_, _) => DayAsked?.Invoke(day);
                lines.Children.Add(more);
            }
            return new Border { BorderThickness = new Thickness(1, 1, 0, 0), Child = lines, ClipToBounds = true }.Colored(Border.BorderBrushProperty, "Line").Colored(Border.BackgroundProperty, isToday ? "Surface" : "Back");
        }
    }
}
