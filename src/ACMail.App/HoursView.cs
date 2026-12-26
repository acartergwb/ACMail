using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using ACMail.Core;
using static ACMail.App.CalendarParts;

namespace ACMail.App;

/// <summary>One or more days side by side, with their hours down the side.</summary>
internal sealed class HoursView : DockPanel
{
    private const double HoursWidth = 58, LongHeight = 92;
    /// <summary>A shorter event is drawn this tall, so that its name can be read.</summary>
    private static readonly TimeSpan Shortest = TimeSpan.FromMinutes(30);

    private readonly Border _head = new() { BorderThickness = new Thickness(0, 1, 0, 1) };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
    private bool _placed;
    private HoursPanel? _today;

    /// <summary>The person scrolled.</summary>
    public event Action? Scrolled;

    public HoursView()
    {
        _head.SetResourceReference(Border.BorderBrushProperty, "Line");
        SetDock(_head, Dock.Top);
        Children.Add(_head);
        Children.Add(_scroll);
        _scroll.ScrollChanged += (_, e) =>
        {
            // The days over the hours keep clear of the scroll bar too, so that the lines meet.
            _head.Padding = new Thickness(0, 0, Math.Max(0, _scroll.ActualWidth - e.ViewportWidth), 0);
            if (e.VerticalChange != 0 && e.ExtentHeightChange == 0) Scrolled?.Invoke();
        };
        Loaded += (_, _) => { if (!_placed) ScrollTo(((App)Application.Current).Preferences.DayStartsAt); };
    }

    public void ScrollTo(double hour)
    {
        _placed = true;
        // A little before it, for the name of the hour, which is written across its line.
        _scroll.ScrollToVerticalOffset(Math.Max(0, hour * HoursPanel.HourHeight - 12));
    }

    /// <param name="named">Says which day it is in a word. For one day under a row of days, which has the number already.</param>
    public void Fill(IReadOnlyList<DateTime> days, IReadOnlyList<Occurrence> events, DateTime now, bool named, (string, DateTime)? open, Action<FrameworkElement, Occurrence> pressed)
    {
        Grid heads = Columns(), hours = Columns();
        heads.RowDefinitions.Add(new() { Height = GridLength.Auto });
        heads.RowDefinitions.Add(new() { Height = GridLength.Auto });
        hours.Height = 24 * HoursPanel.HourHeight;
        hours.SetResourceReference(Panel.BackgroundProperty, "Back");
        hours.Children.Add(new HourNames());
        _today = null;
        var anyLong = false;

        for (var i = 0; i < days.Count; i++)
        {
            var day = days[i];
            var today = day == now.Date;
            var onDay = events.Where(o => o.IsOn(day)).ToList();

            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 7, 6, 7) };
            if (named) head.Children.Add(Words(today ? "Today" : day == now.Date.AddDays(1) ? "Tomorrow" : EventWords.Day(day), size: 14, strong: true));
            else
            {
                var name = Words(day.ToString("ddd"), today ? "Accent" : "Second", strong: today);
                (name.VerticalAlignment, name.Margin) = (VerticalAlignment.Center, new Thickness(0, 0, 8, 0));
                head.Children.Add(name);
                head.Children.Add(Words(day.Day.ToString(), today ? "Accent" : "Text", 18, true));
            }
            Put(heads, Cell(head), i, 0);

            var longs = new StackPanel { Margin = new Thickness(3, 0, 3, 4) };
            foreach (var o in onDay.Where(o => o.IsLong))
            {
                var name = Words(TitleOf(o.Event), strong: true);
                name.VerticalAlignment = VerticalAlignment.Center;
                var block = Block(o, name, open, pressed);
                (block.Height, block.Margin, block.Padding) = (24, new Thickness(0, 0, 0, 2), new Thickness(7, 0, 7, 0));
                longs.Children.Add(block);
                anyLong = true;
            }
            Put(heads, Cell(new ScrollViewer { Content = longs, MaxHeight = LongHeight, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false }), i, 1);

            var column = new HoursPanel();
            foreach (var (o, at, of) in Agenda.SideBySide(onDay.Where(o => !o.IsLong), Shortest))
            {
                double from = Math.Max(0, (o.Start - day).TotalHours), to = Math.Min(24, (o.End - day).TotalHours);
                to = Math.Max(to, from + Shortest.TotalHours);
                if (to > 24) (from, to) = (24 - Shortest.TotalHours, 24);
                var block = Block(o, Content(o, (to - from) * HoursPanel.HourHeight), open, pressed);
                HoursPanel.SetPlace(block, new(from, to, at, of));
                column.Children.Add(block);
            }
            if (today)
            {
                _today = column;
                column.SetResourceReference(Panel.BackgroundProperty, "Surface");
                column.Children.Add(NowLine(now));
            }
            Put(hours, Cell(column), i, 0);
        }
        if (anyLong)
        {
            var label = Words("All day", "Second", 12);
            (label.HorizontalAlignment, label.Margin) = (HorizontalAlignment.Right, new Thickness(0, 4, 8, 0));
            Grid.SetRow(label, 1);
            heads.Children.Add(label);
        }
        else heads.RowDefinitions[1].Height = new GridLength(0);
        _head.Child = heads;
        _scroll.Content = hours;

        Grid Columns()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(HoursWidth) });
            foreach (var _ in days) grid.ColumnDefinitions.Add(new());
            return grid;
        }

        static void Put(Grid grid, UIElement cell, int column, int row)
        {
            Grid.SetColumn(cell, column + 1);
            Grid.SetRow(cell, row);
            grid.Children.Add(cell);
        }

        static Border Cell(UIElement inside) => new Border { BorderThickness = new Thickness(1, 0, 0, 0), Child = inside }.Colored(Border.BorderBrushProperty, "Line");
    }

    /// <summary>Moves the line at the current time.</summary>
    public void Tick(DateTime now)
    {
        if (_today?.Children.OfType<Grid>().FirstOrDefault() is not { } line) return;
        HoursPanel.SetPlace(line, new(now.TimeOfDay.TotalHours, 0, 0, 0));
        _today.InvalidateArrange();
    }

    /// <summary>As much about an event as its height has room for.</summary>
    private static StackPanel Content(Occurrence o, double height)
    {
        var lines = new StackPanel { VerticalAlignment = height > 43 ? VerticalAlignment.Top : VerticalAlignment.Center, Margin = new Thickness(0, height > 43 ? 4 : 0, 0, 0) };
        lines.Children.Add(Words(TitleOf(o.Event), strong: true));
        if (height > 43) lines.Children.Add(Words(EventWords.Hours(o), "Accent"));
        var more = o.Event.Unanswered ? "Not answered" : o.Event.Place != "" ? o.Event.Place : o.Event.Private ? "Private" : "";
        if (height > 59 && more != "") lines.Children.Add(Words(more, "Second"));
        return lines;
    }

    private static Grid NowLine(DateTime now)
    {
        var line = new Grid { IsHitTestVisible = false, Height = 8 };
        line.Children.Add(new Rectangle { Height = 2 }.Colored(Shape.FillProperty, "Flag"));
        line.Children.Add(new Ellipse { Width = 8, Height = 8, HorizontalAlignment = HorizontalAlignment.Left }.Colored(Shape.FillProperty, "Flag"));
        HoursPanel.SetPlace(line, new(now.TimeOfDay.TotalHours, 0, 0, 0));
        return line;
    }

    /// <summary>The hours, written beside their lines.</summary>
    private sealed class HourNames : Canvas
    {
        public HourNames()
        {
            for (var hour = 1; hour < 24; hour++)
            {
                var name = Words(EventWords.Clock(DateTime.Today.AddHours(hour)), "Second", 12);
                SetRight(name, 8);
                SetTop(name, hour * HoursPanel.HourHeight - 9);
                Children.Add(name);
            }
        }
    }
}

/// <param name="Columns">How many events share the width. 0 for the line at the current time.</param>
internal sealed record HoursPlace(double From, double To, int Column, int Columns);

/// <summary>The hours of one day, with events put at their times.</summary>
internal sealed class HoursPanel : Panel
{
    public const double HourHeight = 56;
    private const double Edge = 3, RightEdge = 6, Between = 3;

    private static readonly DependencyProperty PlaceProperty = DependencyProperty.RegisterAttached("Place", typeof(HoursPlace), typeof(HoursPanel));
    private static readonly DependencyProperty LineProperty = DependencyProperty.Register("Line", typeof(Brush), typeof(HoursPanel), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static void SetPlace(UIElement child, HoursPlace place) => child.SetValue(PlaceProperty, place);

    public HoursPanel()
    {
        ClipToBounds = false;
        SetResourceReference(LineProperty, "Line");
    }

    private static Rect For(UIElement child, double width)
    {
        var place = (HoursPlace)child.GetValue(PlaceProperty);
        if (place.Columns == 0) return new Rect(-4, place.From * HourHeight - 4, width + 4, 8);
        var each = Math.Max(0, (width - Edge - RightEdge - Between * (place.Columns - 1)) / place.Columns);
        return new Rect(Edge + place.Column * (each + Between), place.From * HourHeight + 1, each, (place.To - place.From) * HourHeight - 3);
    }

    protected override Size MeasureOverride(Size room)
    {
        var width = double.IsInfinity(room.Width) ? 0 : room.Width;
        foreach (UIElement child in InternalChildren) child.Measure(For(child, width).Size);
        return new Size(width, 24 * HourHeight);
    }

    protected override Size ArrangeOverride(Size size)
    {
        foreach (UIElement child in InternalChildren) child.Arrange(For(child, size.Width));
        return size;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        drawing.PushOpacity(.7);
        for (var hour = 1; hour < 24; hour++) drawing.DrawRectangle((Brush)GetValue(LineProperty), null, new Rect(0, hour * HourHeight, ActualWidth, 1));
        drawing.Pop();
    }
}
