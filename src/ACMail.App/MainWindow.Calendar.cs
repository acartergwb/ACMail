using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using ACMail.Core;

namespace ACMail.App;

/// <summary>The calendar's side of the window, and going between it and the mail.</summary>
public partial class MainWindow
{
    public static readonly RoutedCommand ShowMailSide = new(), ShowCalendarSide = new();
    /// <summary>How wide the switch is where there is no sidebar to go by.</summary>
    private const double SwitchWithoutSide = 212;

    private TitleSwitch? _switch;
    private bool _inCalendar;
    private int _eventLoads;

    private void StartCalendar()
    {
        Calendar.Picker = MonthDays;
        MonthDays.Picked += day => { CloseMenu(); Calendar.GoTo(day); };
        Calendar.MonthAsked += () => OnMenu(this, new RoutedEventArgs());
        Calendar.NewAsked += NewEvent;
        Calendar.EditAsked += o => AskEvent(o, o.Start.Date);
        Calendar.DeleteAsked += o => _ = DeleteEventAsync(o);
        SourceInitialized += (_, _) => { _switch = new TitleSwitch(this, ShowSide); Arrange(); };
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
        if (_switch != null) _switch.IsCalendar = calendar;
        Arrange();
        if (calendar) _ = LoadEventsAsync();
        // The focus would stay with something that is now hidden, and keys would go nowhere.
        Dispatcher.InvokeAsync(() => { if (calendar) NewEventButton.Focus(); else if (_compose == null) (_hasMenu ? (UIElement)Messages : Folders).Focus(); }, DispatcherPriority.Input);
    }

    /// <summary>Fits the calendar to the window, after the mail has been.</summary>
    private void ArrangeCalendar()
    {
        if (_switch != null) _switch.SideWidth = _hasMenu ? SwitchWithoutSide : _side;
        if (_update != null) _update.IsBrief = _hasMenu;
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
        // Not while the mail is on show. Going to the calendar loads it.
        if (!_inCalendar || _closing.IsCancellationRequested) return;
        var load = ++_eventLoads;
        var (events, me) = await Task.Run(() => (_store.Events(), _store.NamesOf([OutgoingMail.BareAddress(_account.Email)]).Values.FirstOrDefault() ?? ""));
        if (load != _eventLoads) return;
        (Calendar.Me, Calendar.IsWhole, Calendar.IsRefused) = (me, _sync.CalendarRead, _sync.CalendarRefused);
        Calendar.Show(events);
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
            catch (DominoException e) { return e.MayBeDone && old == null ? e.Message : "Not saved. " + e.Message; }
        });
        if (window.ShowDialog() != true || saved == null || asked == null) return;
        var time = saved.Times[0];
        Calendar.GoTo(time.Start.LocalDateTime.Date);
        ShowToast(old == null ? "Event saved" : "Changes saved", null);
        // Some servers get a time wrong without saying so.
        if (time.Start != asked.Start || time.End != asked.End)
            MessageBox.Show(this, $"Domino saved \"{saved.Title}\" at another time than you asked for: {EventWords.When(new Occurrence(saved, time.Start.LocalDateTime, time.End.LocalDateTime))}. Check it before you count on it.", "ACMail");
    }

    private async Task DeleteEventAsync(Occurrence o)
    {
        if (!ConfirmWindow.Ask(this, $"Delete {CalendarParts.TitleOf(o.Event)}?", $"{EventWords.When(o)}. This can't be undone.", "Delete")) return;
        if (await TryAsync(() => Task.Run(() => _sync.DeleteEventAsync(o.Event, _closing.Token)), "The event was not deleted.")) ShowToast("Event deleted", null);
    }
}
