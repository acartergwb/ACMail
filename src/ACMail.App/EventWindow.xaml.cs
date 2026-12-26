using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using ACMail.Core;

namespace ACMail.App;

/// <summary>Makes an event of the person's own, or changes one.</summary>
public partial class EventWindow : Window
{
    private readonly Func<EventDraft, Task<string?>> _save;
    private DateTime _day;
    private TimeSpan _length;

    /// <param name="old">Null for a new event.</param>
    /// <param name="save">Does it, and returns what went wrong if it couldn't.</param>
    public EventWindow(Window owner, Occurrence? old, DateTime day, Func<EventDraft, Task<string?>> save)
    {
        InitializeComponent();
        _save = save;
        Title = Heading.Text = old == null ? "New event" : "Edit event";
        this.Cover(owner);
        // A new one is an hour long: at the next whole hour today, and in the morning on another day.
        var start = old?.Start ?? day.Date.AddHours(day.Date == DateTime.Today ? Math.Clamp(DateTime.Now.Hour + 1, 0, 22) : 10);
        _length = old == null ? TimeSpan.FromHours(1) : old.End - old.Start;
        (From.Time, To.Time) = (start.TimeOfDay, start.TimeOfDay + _length);
        if (old != null) (What.Text, Place.Text, Notes.Text, IsPrivate.IsChecked) = (old.Event.Title, old.Event.Place, old.Event.Notes, old.Event.Private);
        SetDay(start.Date);
        Days.Picked += picked => { DayPopup.IsOpen = false; SetDay(picked); DayButton.Focus(); };
        From.Changed += OnFrom;
        To.Changed += () => { _length = To.Time - From.Time; Say(""); };
        Loaded += (_, _) => { What.Focus(); What.CaretIndex = What.Text.Length; };
        Closing += (_, e) => e.Cancel = !CancelButton.IsEnabled;
    }

    private void SetDay(DateTime day)
    {
        _day = day;
        DayText.Text = EventWords.Day(day, true);
        AutomationProperties.SetName(DayButton, "Day, " + EventWords.Day(day));
    }

    private void OnDay(object sender, RoutedEventArgs e)
    {
        Days.Show(_day, d => d == _day);
        DayPopup.IsOpen = true;
    }

    /// <summary>The event keeps its length when its start moves, as far as the day goes.</summary>
    private void OnFrom()
    {
        var last = TimeSpan.FromDays(1) - TimeSpan.FromMinutes(1);
        var end = From.Time + (_length > TimeSpan.Zero ? _length : TimeSpan.FromHours(1));
        To.Time = end > last ? last : end;
        Say("");
    }

    private void OnTyped(object sender, TextChangedEventArgs e)
    {
        if (NotesHint == null) return; // Still being put together.
        foreach (var (box, hint) in new[] { (What, WhatHint), (Place, PlaceHint), (Notes, NotesHint) }) hint.Visibility = box.Text == "" ? Visibility.Visible : Visibility.Collapsed;
        Say("");
    }

    private void Say(string problem)
    {
        Problem.Text = problem;
        if (problem == "") SaveButton.Content = "Save";
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        // Enter saves without leaving the box first.
        bool from = From.Commit(), to = To.Commit();
        if (!from || !to) { Say("Type a time such as 9:30 AM."); return; }
        if (What.Text.Trim() == "") { Say("Give the event a name."); What.Focus(); return; }
        if (To.Time <= From.Time) { To.ShowProblem(true); Say("The end has to be after the start."); return; }
        var draft = new EventDraft(What.Text.Trim(), new DateTimeOffset(_day + From.Time), new DateTimeOffset(_day + To.Time), Place.Text.Trim(), Notes.Text.Trim(), IsPrivate.IsChecked == true);
        Say("");
        Card.IsEnabled = CancelButton.IsEnabled = false;
        var problem = await _save(draft);
        Card.IsEnabled = CancelButton.IsEnabled = true;
        if (problem == null) { DialogResult = true; return; }
        Say(problem);
        SaveButton.Content = "Try again";
    }
}
