using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ACMail.Core;
using static ACMail.App.CalendarParts;

namespace ACMail.App;

/// <summary>A line in the list of events.</summary>
/// <param name="Heading">Over the first event of a day, or of a part of the search results.</param>
/// <param name="Typed">What was searched for, to mark in the text.</param>
public sealed record EventRow(Occurrence Occurrence, string? Heading, string Top, string Bottom, string Title, string Under, string Typed)
{
    private bool IsFound => Typed != "";
    public double TimeWidth => IsFound ? 130 : 66;
    public TextAlignment TimeSide => IsFound ? TextAlignment.Left : TextAlignment.Right;
    public Visibility MarkSeen => IsFound ? Visibility.Collapsed : Visibility.Visible;
    public bool Unanswered => Occurrence.Event.Unanswered;
    public string Spoken => $"{Title}, {EventWords.When(Occurrence)}{(Unanswered ? ", not answered" : "")}";
}

/// <summary>The person's own calendar: a day, a week, a month, a list, or what a search found.</summary>
public partial class CalendarView : UserControl
{
    private const double WideBar = 980, OneLineBar = 600, ListWithDetails = 760, WordsOnButtons = 560;
    private const double PopWidth = 370, PopEdge = 12, PopGap = 8;

    private static Preferences Chosen => ((App)Application.Current).Preferences;

    private readonly HoursView _hours = new();
    private readonly MonthView _month = new();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(20) };
    private IReadOnlyList<CalendarEvent> _events = [];
    private CalendarLook _look = Chosen.CalendarOpensOn;
    private DateTime _day = DateTime.Today, _drawnOn = DateTime.Today;
    private bool _thin, _filling, _telling;
    private Occurrence? _open;

    public CalendarView()
    {
        InitializeComponent();
        Body.Children.Add(_hours);
        Body.Children.Add(_month);
        _hours.Scrolled += ClosePop;
        _month.DayAsked += day => { _look = CalendarLook.Day; GoTo(day); };
        _clock.Tick += (_, _) => { if (_drawnOn != DateTime.Today) Draw(); else _hours.Tick(DateTime.Now); };
        // Nothing moves while nobody can see it.
        IsVisibleChanged += (_, _) => { if (IsVisible) { Draw(); _clock.Start(); } else { ClosePop(); _clock.Stop(); } };
        SizeChanged += (_, _) => Fit();
    }

    /// <summary>The small month in the sidebar.</summary>
    public MonthPicker? Picker { get; set; }
    /// <summary>The person's own name.</summary>
    public string Me { get; set; } = "";
    /// <summary>Whether all of the calendar has been read, so that empty means empty.</summary>
    public bool IsWhole { get; set; }
    public bool IsRefused { get => Refused.Visibility == Visibility.Visible; set => Refused.Visibility = When(value); }

    public event Action? MonthAsked;
    /// <summary>With the day a new event would be on.</summary>
    public event Action<DateTime>? NewAsked;
    public event Action<Occurrence>? EditAsked, DeleteAsked;
    /// <summary>With "accepted", "tentative" or "declined".</summary>
    public event Action<Occurrence, string>? AnswerAsked;

    private bool _answering;
    /// <summary>An answer is on its way. Another one must wait.</summary>
    public bool IsAnswering { set { _answering = value; if (IsVisible) Draw(); } }

    /// <summary>
    /// What is known about an event, which scrolls when it is long, over the answers to give, which are always in sight.
    /// </summary>
    private DockPanel About(Occurrence o, Thickness edge)
    {
        var about = new DockPanel();
        if (o.Event.CanAnswer && Agenda.IsComing(o, DateTime.Now))
        {
            var answers = Answers(o);
            answers.Margin = new Thickness(edge.Left, 14, edge.Right, edge.Bottom);
            DockPanel.SetDock(answers, Dock.Bottom);
            about.Children.Add(answers);
            edge.Bottom = 0;
        }
        about.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Padding = edge, Content = EventDetails.Lines(o, Me) });
        return about;
    }

    private StackPanel Answers(Occurrence o)
    {
        var e = o.Event;
        var said = e.Answer switch { "accepted" => "You accepted this.", "tentative" => "You answered maybe.", _ when e.Moved => "This meeting has a new time.", _ => "" };
        // One answer goes for all of them.
        if (e.Times.Count > 1) said = (said + $" Your answer is for all {e.Times.Count} dates.").Trim();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, IsEnabled = !_answering };
        foreach (var (name, answer) in new[] { ("Accept", "accepted"), ("Maybe", "tentative"), ("Decline", "declined") })
        {
            if (answer == e.Answer) continue;
            var main = answer == "accepted" && e.Answer == "";
            var button = new Button { Content = name, Style = (Style)FindResource(main ? "Primary" : "Flat"), Height = 36, MinWidth = 88, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(0, 0, 8, 0) }.Named(name);
            if (!main) button.SetResourceReference(BackgroundProperty, "Raised");
            button.Click += (_, _) => { ClosePop(); AnswerAsked?.Invoke(o, answer); };
            buttons.Children.Add(button);
        }
        var part = new StackPanel();
        if (said != "")
        {
            var note = Words(said, e.Answer == "accepted" ? "Accent" : "Second");
            (note.TextWrapping, note.Margin) = (TextWrapping.Wrap, new Thickness(0, 0, 0, 8));
            part.Children.Add(note);
        }
        part.Children.Add(buttons);
        return part;
    }

    private static Visibility When(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
    private bool IsSearching => Agenda.Words(EventSearch.Text).Count > 0;
    /// <summary>A thin window has room for one day only.</summary>
    private CalendarLook Shown => IsSearching ? CalendarLook.List : _thin ? CalendarLook.Day : _look;
    private bool HasDetails => ListSide.ActualWidth >= ListWithDetails || (ListSide.ActualWidth == 0 && ActualWidth >= ListWithDetails);

    public DateTime Day => _day;

    public void Show(IReadOnlyList<CalendarEvent> events)
    {
        _events = events;
        if (IsVisible) Draw();
    }

    /// <summary>Puts what was changed in Settings to use.</summary>
    public void Follow(Preferences before)
    {
        if (Chosen.CalendarOpensOn != before.CalendarOpensOn) { _look = Chosen.CalendarOpensOn; EventSearch.Text = ""; }
        if (Chosen.DayStartsAt != before.DayStartsAt) _hours.ScrollTo(Chosen.DayStartsAt);
        if (IsVisible) Draw();
    }

    // ---- fitting

    public bool IsThin { set { if (_thin == value) return; _thin = value; Fit(); if (IsVisible) Draw(); } }

    private bool? _details;

    private void Fit()
    {
        ClosePop();
        var width = ActualWidth;
        if (width == 0) return;
        bool wide = width >= WideBar, twoLines = _thin || width < OneLineBar;
        MonthButton.Visibility = ShortNewEvent.Visibility = When(_thin);
        Views.Visibility = When(!_thin);
        FindBox.Width = wide ? 360 : double.NaN;
        FindColumn.Width = wide ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        DatesColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        FindHint.Text = wide || _thin ? "Search calendar" : "Search";
        foreach (var part in new FrameworkElement[] { Dates, FoundText, TodayButton })
        {
            Grid.SetRow(part, twoLines ? 1 : 0);
            Grid.SetColumn(part, twoLines ? 0 : part == TodayButton ? 4 : 3);
            Grid.SetColumnSpan(part, twoLines ? 6 : 1);
        }
        Dates.HorizontalAlignment = FoundText.HorizontalAlignment = twoLines ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        TodayButton.HorizontalAlignment = twoLines ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        Dates.Margin = twoLines ? new Thickness(-6, 0, 0, 8) : new Thickness(8, 0, 8, 0);
        TodayButton.Margin = twoLines ? new Thickness(0, 0, 0, 8) : default;
        FoundText.Margin = twoLines ? new Thickness(4, 6, 0, 14) : new Thickness(12, 0, 12, 0);
        DatesText.FontSize = wide ? 17 : 15;
        DatesText.MinWidth = wide ? 196 : _thin ? 130 : 84;

        var details = width >= ListWithDetails;
        RowsColumn.Width = details ? new GridLength(384) : new GridLength(1, GridUnitType.Star);
        DetailsColumn.Width = details ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ShowDates();
        if (_details == details) { ShowDetails(); return; }
        _details = details;
        if (IsVisible) Draw();
    }

    // ---- moving about

    public void GoTo(DateTime day)
    {
        _day = day.Date;
        ClosePop();
        if (EventSearch.Text != "") EventSearch.Text = ""; else Draw();
    }

    private void OnView(object sender, RoutedEventArgs e)
    {
        if (_telling) return;
        _look = sender == DayChoice ? CalendarLook.Day : sender == WeekChoice ? CalendarLook.Week : sender == MonthChoice ? CalendarLook.Month : CalendarLook.List;
        GoTo(_day);
    }

    private void OnEarlier(object sender, RoutedEventArgs e) => Step(-1);
    private void OnLater(object sender, RoutedEventArgs e) => Step(1);

    private void Step(int by) => GoTo(Shown switch { CalendarLook.Day => _day.AddDays(by), CalendarLook.Week => _day.AddDays(7 * by), _ => new DateTime(_day.Year, _day.Month, 1).AddMonths(by) is var month && IsThisMonth(month) ? DateTime.Today : month });

    private static bool IsThisMonth(DateTime day) => (day.Year, day.Month) == (DateTime.Today.Year, DateTime.Today.Month);

    private void OnToday(object sender, RoutedEventArgs e) => GoTo(DateTime.Today);
    private void OnMonth(object sender, RoutedEventArgs e) => MonthAsked?.Invoke();
    private void OnNewEvent(object sender, RoutedEventArgs e) => NewAsked?.Invoke(_day);

    // ---- searching

    public void Find()
    {
        EventSearch.Focus();
        EventSearch.SelectAll();
    }

    private void OnClearFind(object sender, RoutedEventArgs e)
    {
        EventSearch.Text = "";
        EventSearch.Focus();
    }

    private void OnFindTyped(object sender, TextChangedEventArgs e)
    {
        (FindHint.Visibility, ClearFind.Visibility) = (When(EventSearch.Text == ""), When(EventSearch.Text != ""));
        FindBox.SetResourceReference(Border.BorderBrushProperty, EventSearch.Text == "" ? "Line" : "Accent");
        ClosePop();
        EventRows.SelectedItem = null;
        Draw();
    }

    public bool CanGoBack => Pop.Visibility == Visibility.Visible || EventSearch.Text != "";

    /// <summary>Esc closes the event first, and then the search.</summary>
    public void GoBack()
    {
        if (Pop.Visibility != Visibility.Visible) { EventSearch.Text = ""; return; }
        var last = _open;
        ClosePop();
        if (last != null) Block(last)?.Focus();
    }

    // ---- drawing

    /// <summary>The days of the week on show: Monday to Friday, and a day of the weekend that has something on it or is today, unless the person always wants both.</summary>
    private List<DateTime> WeekOf(DateTime day)
    {
        var first = Weeks.Start(day);
        var events = Agenda.Between(_events, first, first.AddDays(7));
        return Enumerable.Range(0, 7).Select(i => first.AddDays(i)).Where(d => Chosen.AlwaysWeekends || d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) || d == DateTime.Today || (Shown == CalendarLook.Day && d == _day) || events.Any(o => o.IsOn(d))).ToList();
    }

    private void Draw()
    {
        if (!IsInitialized) return;
        var (look, now) = (Shown, DateTime.Now);
        _drawnOn = now.Date;
        var focused = Keyboard.FocusedElement is Button { Tag: Occurrence o } && IsKeyboardFocusWithin ? o : null;
        ShowDates();
        _hours.Visibility = When(look is CalendarLook.Day or CalendarLook.Week);
        _month.Visibility = When(look == CalendarLook.Month);
        ListSide.Visibility = When(look == CalendarLook.List);
        DayStrip.Visibility = When(_thin && look == CalendarLook.Day);
        // The event on show may have been changed, or be gone.
        if (_open is { } open) { _open = Find(open); if (Pop.Visibility == Visibility.Visible) { if (_open == null) ClosePop(); else FillPop(_open); } }
        (string, DateTime)? key = Pop.Visibility == Visibility.Visible && _open != null ? KeyOf(_open) : null;

        if (look is CalendarLook.Day or CalendarLook.Week)
        {
            var days = look == CalendarLook.Week ? WeekOf(_day) : [_day];
            _hours.Fill(days, Agenda.Between(_events, days[0], days[^1].AddDays(1)), now, _thin, key, Press);
        }
        else if (look == CalendarLook.Month)
        {
            var first = Weeks.Start(new DateTime(_day.Year, _day.Month, 1));
            _month.Fill(_day, Agenda.Between(_events, first, first.AddDays(42)), now.Date, key, Press);
        }
        else FillRows(now);
        if (_thin) FillStrip();
        if (focused != null) Dispatcher.InvokeAsync(() => Block(focused)?.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>The same event at the same time, or at its new time when it was moved.</summary>
    private Occurrence? Find(Occurrence o) => _events.FirstOrDefault(e => e.Unid == o.Event.Unid) is not { } now ? null
        : Agenda.Between([now], DateTime.MinValue, DateTime.MaxValue) is var times && times.FirstOrDefault(t => t.Start == o.Start) is { } same ? same : times.Count == 1 ? times[0] : null;

    private void ShowDates()
    {
        var look = Shown;
        var brief = _thin || ActualWidth < WideBar;
        _telling = true;
        (DayChoice.IsChecked, WeekChoice.IsChecked, MonthChoice.IsChecked, ListChoice.IsChecked) = IsSearching ? (false, false, false, false) : (look == CalendarLook.Day, look == CalendarLook.Week, look == CalendarLook.Month, look == CalendarLook.List);
        _telling = false;
        Dates.Visibility = TodayButton.Visibility = When(!IsSearching);
        FoundText.Visibility = When(IsSearching);
        var week = look == CalendarLook.Week ? WeekOf(_day) : [];
        DatesText.Text = look switch
        {
            CalendarLook.Day => EventWords.Day(_day, brief), CalendarLook.Week => EventWords.Range(week[0], week[^1], brief),
            _ => _day.ToString(brief ? "MMM yyyy" : "MMMM yyyy")
        };
        Picker?.Show(_day, look switch { CalendarLook.Week => d => Weeks.Start(d) == Weeks.Start(_day), CalendarLook.Month => d => (d.Year, d.Month) == (_day.Year, _day.Month), _ => d => d == _day });
    }

    private void FillStrip()
    {
        DayStrip.Children.Clear();
        foreach (var day in WeekOf(_day))
        {
            var on = day == _day;
            TextBlock name = Words(day.ToString("ddd"), on ? "Accent" : "Second", 12), number = Words(day.Day.ToString(), on ? "Accent" : "Text", 16, true);
            name.HorizontalAlignment = number.HorizontalAlignment = HorizontalAlignment.Center;
            var button = new Button { Content = new StackPanel { Children = { name, number } }, Style = (Style)FindResource("Flat"), Height = 48, Padding = default, HorizontalAlignment = HorizontalAlignment.Stretch }.Named(EventWords.Day(day));
            if (on) button.SetResourceReference(BackgroundProperty, "Selected");
            button.Click += (_, _) => GoTo(day);
            DayStrip.Children.Add(button);
        }
    }

    // ---- the list

    private void FillRows(DateTime now)
    {
        var typed = EventSearch.Text;
        List<EventRow> rows = [];
        if (IsSearching)
        {
            var found = Agenda.Search(_events, typed, now);
            string? last = null;
            foreach (var o in found)
            {
                var part = Agenda.IsComing(o, now) ? "Coming up" : "Before today";
                if (part == "Before today" && o.Start.Date == now.Date) part = "Earlier today";
                rows.Add(new(o, part == last ? null : part, EventWords.Day(o.Start, true), EventWords.Hours(o), TitleOf(o.Event), Agenda.Where(o.Event, typed), typed));
                last = part;
            }
            FoundText.Text = rows.Count switch { 0 => "No events", 1 => "1 event", var n => $"{n:N0} events" };
            RowsNote.Text = rows.Count > 0 || (IsRefused && _events.Count == 0) ? "" : !IsWhole && _events.Count == 0 ? "Getting your calendar." : "No events match. Try fewer words, or part of a name.";
        }
        else
        {
            var month = new DateTime(_day.Year, _day.Month, 1);
            // This month starts at today: what has been is one press on an earlier month, or a search, away.
            var from = IsThisMonth(month) && _day >= now.Date ? now.Date : month;
            foreach (var o in Agenda.Between(_events, from, month.AddMonths(1)))
            {
                // One that began before the days on show is listed on the first of them.
                var day = o.Start.Date < from ? from : o.Start.Date;
                var heading = (day == now.Date ? "Today, " : day == now.Date.AddDays(1) ? "Tomorrow, " : day.ToString("dddd, ")) + day.ToString("MMMM d");
                var (top, bottom) = o.IsLong ? ("All day", "") : (EventWords.Clock(o.Start), o.End == o.Start ? "" : EventWords.Clock(o.End));
                rows.Add(new(o, rows.Count > 0 && (rows[^1].Occurrence.Start.Date < from ? from : rows[^1].Occurrence.Start.Date) == day ? null : heading, top, bottom, TitleOf(o.Event), o.Event.Unanswered ? o.Event.Place == "" ? "Not answered" : "Not answered, " + o.Event.Place : o.Event.Place != "" ? o.Event.Place : o.Event.Private ? "Private" : "No place", ""));
            }
            RowsNote.Text = rows.Count > 0 || (IsRefused && _events.Count == 0) ? "" : !IsWhole && _events.Count == 0 ? "Getting your calendar." : from == now.Date ? $"Nothing coming up in {month:MMMM}." : $"Nothing in {month:MMMM yyyy}.";
        }

        _filling = true;
        EventRows.ItemsSource = rows;
        // Beside the list there is always one event to read, if there are any.
        var picked = _open == null ? null : rows.FirstOrDefault(r => KeyOf(r.Occurrence) == KeyOf(_open));
        if (picked == null && HasDetails && (!IsSearching || rows.Count > 0)) picked = rows.FirstOrDefault(r => r.Occurrence.Start.Date >= _day && Agenda.IsComing(r.Occurrence, now)) ?? rows.FirstOrDefault();
        if (HasDetails) _open = picked?.Occurrence;
        EventRows.SelectedItem = picked;
        if (picked != null) EventRows.ScrollIntoView(picked);
        _filling = false;
        ShowDetails();
    }

    private void OnRow(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || EventRows.SelectedItem is not EventRow row || !HasDetails) return;
        _open = row.Occurrence;
        ShowDetails();
    }

    /// <summary>Without room for the details beside the list, they open over it.</summary>
    private void OnRowClick(object sender, MouseButtonEventArgs e)
    {
        if (!HasDetails && ItemsControl.ContainerFromElement(EventRows, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: EventRow row } item) OpenPop(item, row.Occurrence, under: true);
    }

    private void OnRowKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || HasDetails || Keyboard.FocusedElement is not ListBoxItem { DataContext: EventRow row } item) return;
        e.Handled = true;
        OpenPop(item, row.Occurrence, under: true);
    }

    /// <summary>Fills the part beside the list.</summary>
    private void ShowDetails()
    {
        if (Shown != CalendarLook.List || !HasDetails) return;
        if (_open is not { } o)
        {
            DetailsSide.Child = IsSearching ? null : NewButton();
            return;
        }
        var narrow = ActualWidth - 384 < WordsOnButtons;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        if (IsSearching) buttons.Children.Add(Act("Show in week", "Calendar", () => ShowInWeek(o), narrow));
        if (o.Event.CanEdit) buttons.Children.Add(Act("Edit", "Drafts", () => EditAsked?.Invoke(o), narrow));
        if (o.Event.CanDelete) buttons.Children.Add(Act("Delete", "Trash", () => DeleteAsked?.Invoke(o), narrow));
        DockPanel.SetDock(buttons, Dock.Right);
        var title = new TextBlock { Text = TitleOf(o.Event), FontSize = narrow ? 20 : 24, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 18), Children = { buttons, title } };
        var edge = narrow ? 20 : 32;
        head.Margin = new Thickness(edge, narrow ? 20 : 24, edge, 18);
        DockPanel.SetDock(head, Dock.Top);
        DetailsSide.Child = new DockPanel { VerticalAlignment = VerticalAlignment.Top, Children = { head, About(o, new Thickness(edge, 0, edge, 24)) } };

        Button NewButton()
        {
            var button = Act("New event", "Plus", () => NewAsked?.Invoke(_day), false);
            (button.HorizontalAlignment, button.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
            return button;
        }
    }

    private static Button Act(string name, string icon, Action pressed, bool small)
    {
        var button = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { Sign(icon, 16) } }, Style = (Style)Application.Current.FindResource("Flat"), Height = 36, Padding = new Thickness(small ? 9 : 14, 0, small ? 9 : 14, 0), Margin = new Thickness(8, 0, 0, 0), ToolTip = small ? name : null }.Named(name);
        if (!small) ((StackPanel)button.Content).Children.Add(new TextBlock { Text = name, Margin = new Thickness(8, 0, 0, 0) });
        button.SetResourceReference(BackgroundProperty, "Raised");
        if (name == "Delete") button.SetResourceReference(ForegroundProperty, "Bad");
        button.Click += (_, _) => pressed();
        return button;
    }

    /// <summary>Goes to an event in its week, and opens it.</summary>
    public void ShowInWeek(Occurrence o)
    {
        _look = CalendarLook.Week;
        GoTo(o.Start.Date);
        ShowEvent(o);
    }

    /// <summary>Brings an event on screen and opens it.</summary>
    private void ShowEvent(Occurrence o)
    {
        if (!o.IsLong) _hours.ScrollTo(o.Start.TimeOfDay.TotalHours - 2);
        // Once it has been laid out there.
        Dispatcher.InvokeAsync(() => { if (Block(o) is { } block) OpenPop(block, o); }, DispatcherPriority.ContextIdle);
    }

    // ---- one event

    private void Press(FrameworkElement block, Occurrence o) => OpenPop(block, o);

    /// <summary>The block an event is drawn as.</summary>
    private Button? Block(Occurrence o)
    {
        return In(Body);

        Button? In(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is Button { Tag: Occurrence at, IsVisible: true } block && KeyOf(at) == KeyOf(o)) return block;
                if (In(child) is { } found) return found;
            }
            return null;
        }
    }

    private void OpenPop(FrameworkElement from, Occurrence o, bool under = false)
    {
        // The calendar may have been drawn anew between the press and now.
        if (!All.IsAncestorOf(from))
        {
            if (Find(o) is not { } now || Block(now) is not { } drawn) return;
            (from, o) = (drawn, now);
        }
        ClosePop();
        _open = o;
        (from as Button)?.SetResourceReference(BorderBrushProperty, "Accent");
        FillPop(o);
        var width = Math.Min(PopWidth, ActualWidth - 2 * PopEdge);
        var at = from.TransformToVisual(All).TransformBounds(new Rect(from.RenderSize));
        Pop.Width = width;
        Pop.MaxHeight = Math.Max(120, ActualHeight - 2 * PopEdge);
        Pop.Visibility = Visibility.Visible;
        Pop.Margin = default;
        Pop.Measure(new Size(width, Pop.MaxHeight));
        var height = Pop.DesiredSize.Height;
        double x = at.Right + PopGap, y = at.Top;
        if (x + width > ActualWidth - PopEdge) x = at.Left - PopGap - width;
        if (under || x < PopEdge)
        {
            x = Math.Clamp(at.Left + (at.Width - width) / 2, PopEdge, Math.Max(PopEdge, ActualWidth - width - PopEdge));
            y = at.Bottom + PopGap + height <= ActualHeight - PopEdge ? at.Bottom + PopGap : at.Top - PopGap - height;
        }
        Pop.Margin = new Thickness(x, Math.Clamp(y, PopEdge, Math.Max(PopEdge, ActualHeight - height - PopEdge)), 0, 0);
        Pop.Focus();
    }

    private void FillPop(Occurrence o)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        if (IsSearching) buttons.Children.Add(Small("Show in week", "Calendar", () => ShowInWeek(o)));
        if (o.Event.CanEdit) buttons.Children.Add(Small("Edit", "Drafts", () => { ClosePop(); EditAsked?.Invoke(o); }));
        if (o.Event.CanDelete) buttons.Children.Add(Small("Delete", "Trash", () => { ClosePop(); DeleteAsked?.Invoke(o); }));
        buttons.Children.Add(Small("Close", "Close", GoBack));
        DockPanel.SetDock(buttons, Dock.Right);
        var title = new TextBlock { Text = TitleOf(o.Event), FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 4, 0) };
        var head = new DockPanel { Margin = new Thickness(18, 14, 12, 10), Children = { buttons, title } };
        DockPanel.SetDock(head, Dock.Top);
        PopInside.Child = new DockPanel { Children = { head, About(o, new Thickness(18, 0, 18, 18)) } };

        static Button Small(string name, string icon, Action pressed)
        {
            var button = new Button { Content = Sign(icon, icon == "Close" ? 14 : 17), Style = (Style)Application.Current.FindResource("IconOnly"), Width = 34, Height = 34, ToolTip = name }.Named(name);
            if (name == "Delete") button.SetResourceReference(ForegroundProperty, "Bad");
            button.Click += (_, _) => pressed();
            return button;
        }
    }

    private void ClosePop()
    {
        if (Pop.Visibility != Visibility.Visible) return;
        Pop.Visibility = Visibility.Collapsed;
        PopInside.Child = null;
        if (_open != null && Block(_open) is { } block) block.ClearValue(BorderBrushProperty);
        if (!HasDetails || Shown != CalendarLook.List) _open = null;
    }

    /// <summary>A press anywhere else closes the event.</summary>
    private void OnPointed(object sender, MouseButtonEventArgs e) { if (Pop.Visibility == Visibility.Visible && !Pop.IsMouseOver) ClosePop(); }
}
