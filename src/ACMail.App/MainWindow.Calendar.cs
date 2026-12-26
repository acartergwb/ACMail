using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using ACMail.Core;

namespace ACMail.App;

/// <summary>The calendar's side of the window, and going between it and the mail.</summary>
public partial class MainWindow
{
    public static readonly RoutedCommand ShowMailSide = new(), ShowCalendarSide = new();

    private bool _inCalendar;
    /// <summary>The choices the calendar was last fitted to.</summary>
    private Preferences _followed = Chosen;
    /// <summary>What there was a reminder for. An event that is moved gets another one.</summary>
    private readonly HashSet<(string, DateTime)> _reminded = [];
    /// <summary>What the notification on show is about, when it isn't about mail.</summary>
    private Occurrence? _remindedOf;
    private int _unread;
    private IReadOnlyList<CalendarEvent> _events = [];
    /// <summary>Events end by themselves, without anything changing on Domino.</summary>
    private readonly DispatcherTimer _eventsEnd = new() { Interval = TimeSpan.FromSeconds(20) };
    private int _eventLoads;

    private void StartCalendar()
    {
        Calendar.Picker = MonthDays;
        MonthDays.Picked += day => { CloseMenu(); Calendar.GoTo(day); };
        Calendar.MonthAsked += () => OnMenu(this, new RoutedEventArgs());
        Calendar.NewAsked += NewEvent;
        Calendar.EditAsked += o => AskEvent(o, o.Start.Date);
        Calendar.AnswerAsked += (o, answer) => _ = AnswerAsync(o, answer);
        _eventsEnd.Tick += (_, _) => { ShowCounts(); Remind(); };
        _eventsEnd.Start();
        Closed += (_, _) => _eventsEnd.Stop();
        IsVisibleChanged += (_, _) => WatchCalendar();
        StateChanged += (_, _) => WatchCalendar();
        Calendar.DeleteAsked += o => _ = DeleteEventAsync(o);
    }

    private void OnMailSide(object sender, ExecutedRoutedEventArgs e) => ShowSide(false);
    private void OnCalendarSide(object sender, ExecutedRoutedEventArgs e) => ShowSide(true);

    /// <summary>A message being written stays as it is, out of sight, until the person comes back to it.</summary>
    private void ShowSide(bool calendar)
    {
        CloseMenu();
        if (_inCalendar == calendar) return;
        _inCalendar = calendar;
        MailSide.Visibility = When(!calendar);
        CalendarSide.Visibility = When(calendar);
        RefreshButton.ToolTip = calendar ? "Check for changes now (F5)" : "Check for mail now (F5)";
        System.Windows.Automation.AutomationProperties.SetName(RefreshButton, calendar ? "Check for changes now" : "Check for mail now");
        ShowSideChosen();
        Arrange();
        WatchCalendar();
        if (calendar) _ = LoadEventsAsync();
        // The focus would stay with something that is now hidden, and keys would go nowhere.
        Dispatcher.InvokeAsync(() => { if (calendar) NewEventButton.Focus(); else if (_compose == null) (_hasMenu ? (UIElement)Messages : Folders).Focus(); }, DispatcherPriority.Input);
    }

    /// <summary>Fits the calendar to the window, after the mail has been.</summary>
    private void ArrangeCalendar()
    {
        UpdateText.Text = _hasMenu ? "Update" : "Restart to update";
        Calendar.IsThin = _hasMenu;
        Calendar.Visibility = When(_inCalendar);
        if (!_inCalendar) return;
        ListPart.Visibility = Pane.Visibility = Visibility.Hidden;
        ListEdge.Visibility = Visibility.Collapsed;
        System.Windows.Controls.Grid.SetRow(Toast, 1);
        System.Windows.Controls.Grid.SetColumnSpan(Toast, 2);
    }

    private async Task LoadEventsAsync()
    {
        if (_closing.IsCancellationRequested) return;
        var load = ++_eventLoads;
        var (events, me) = await Task.Run(() => (_store.Events(), _store.NamesOf([OutgoingMail.BareAddress(_account.Email)]).Values.FirstOrDefault() ?? ""));
        if (load != _eventLoads) return;
        (Calendar.Me, Calendar.IsWhole, Calendar.IsRefused) = (me, _sync.CalendarRead, _sync.CalendarRefused);
        _events = Chosen.ShowUnanswered ? events : events.Where(e => !e.Unanswered).ToList();
        ShowCounts();
        Remind();
        Calendar.Show(_events);
    }

    /// <summary>The calendar is kept closest to Domino while someone is looking at it.</summary>
    private void WatchCalendar() => _sync.CalendarWatched = _inCalendar && IsVisible && WindowState != WindowState.Minimized;

    // ---- reminders

    /// <summary>Also while ACMail is the window in use: unlike new mail, an event about to start isn't on show there.</summary>
    private void Remind()
    {
        if (_closing.IsCancellationRequested) return;
        var now = DateTime.Now;
        var due = Agenda.Upcoming(_events, now, TimeSpan.FromMinutes(Chosen.ReminderMinutes)).Where(o => _reminded.Add(CalendarParts.KeyOf(o))).ToList();
        if (due.Count == 0) return;
        _data.Log($"reminded of {due.Count}");
        (_remindedOf, _alerted) = (due[0], null);
        var details = Chosen.AlertDetails;
        string Line(Occurrence o) => $"{EventWords.Until(o.Start, now)}, {EventWords.Hours(o)}";
        if (due.Count == 1) App.Notify(details ? CalendarParts.TitleOf(due[0].Event) : "Event coming up", Line(due[0]) + (details && due[0].Event.Place != "" ? "\n" + due[0].Event.Place : ""));
        else App.Notify($"{due.Count} events coming up", string.Join("\n", due.Take(3).Select(o => details ? $"{CalendarParts.TitleOf(o.Event)}: {EventWords.Hours(o)}" : Line(o))));
    }

    private void OpenReminded(Occurrence o)
    {
        ShowSide(true);
        Calendar.ShowInWeek(o);
    }

    // ---- the person's own events

    private void NewEvent(DateTime day) => AskEvent(null, day);

    private void AskEvent(Occurrence? old, DateTime day)
    {
        CloseMenu();
        CalendarEvent? saved = null;
        EventDraft? asked = null;
        var window = new EventWindow(this, old, day, async draft =>
        {
            try { saved = await Task.Run(() => _sync.SaveEventAsync(old?.Event, draft, _closing.Token)); asked = draft; return null; }
            catch (OperationCanceledException) { return null; }
            catch (DominoException e) { return (e.MayBeDone && old == null) || e.IsGone ? e.Message : "Not saved. " + e.Message; }
        });
        if (window.ShowDialog() != true || saved == null || asked == null) return;
        var time = saved.Times[0];
        Calendar.GoTo(time.Start.LocalDateTime.Date);
        ShowToast(old == null ? "Event saved" : "Changes saved", null);
        // Some servers get a time wrong without saying so.
        if (time.Start != asked.Start || time.End != asked.End)
            MessageBox.Show(this, $"Domino saved \"{saved.Title}\" at another time than you asked for: {EventWords.When(new Occurrence(saved, time.Start.LocalDateTime, time.End.LocalDateTime))}. Check it before you count on it.", "ACMail");
    }

    /// <summary>The organizer is told at once, and there is no taking it back, so declining is asked about first.</summary>
    private async Task AnswerAsync(Occurrence o, string answer)
    {
        var title = CalendarParts.TitleOf(o.Event);
        var organizer = o.Event.Guests.FirstOrDefault(g => g.IsOrganizer)?.Name ?? "The organizer";
        if (answer == "declined" && !ConfirmWindow.Ask(this, $"Decline {title}?", $"{(o.Event.Times.Count > 1 ? $"All {o.Event.Times.Count} dates" : EventWords.When(o))}. {organizer} is told, and it leaves your calendar.", "Decline")) return;
        Calendar.IsAnswering = true;
        ShowToast("Sending your answer", null);
        var sent = await TryAsync(() => Task.Run(() => _sync.AnswerAsync(o.Event, answer, _closing.Token)), "");
        Calendar.IsAnswering = false;
        if (sent) ShowToast(answer switch { "accepted" => "Accepted", "tentative" => "Answered with maybe", _ => "Declined" }, null);
        // Too important for the corner of the window.
        else { HideToast(); if (!_closing.IsCancellationRequested) MessageBox.Show(this, $"\"{title}\"\n\n{Status.Text}", "ACMail"); }
    }

    private async Task DeleteEventAsync(Occurrence o)
    {
        if (!ConfirmWindow.Ask(this, $"Delete {CalendarParts.TitleOf(o.Event)}?", $"{EventWords.When(o)}. This can't be undone.", "Delete")) return;
        if (await TryAsync(() => Task.Run(() => _sync.DeleteEventAsync(o.Event, _closing.Token)), "The event was not deleted.")) ShowToast("Event deleted", null);
    }
}
