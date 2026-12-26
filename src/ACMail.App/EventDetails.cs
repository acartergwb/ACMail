using System.Windows;
using System.Windows.Controls;
using ACMail.Core;
using static ACMail.App.CalendarParts;

namespace ACMail.App;

/// <summary>All there is to know about an event, one line for each kind of thing.</summary>
internal static class EventDetails
{
    private const double PersonHeight = 34;
    private const int ShownPeople = 5;

    /// <param name="me">The person's own name, to say which guest they are.</param>
    public static StackPanel Lines(Occurrence o, string me)
    {
        var e = o.Event;
        var lines = new StackPanel();
        Add("Clock", Both(EventWords.Day(o.Start), EventWords.Hours(o)));
        if (e.Place != "") Add("Place", Reading(e.Place));
        if (e.HasGuests && e.Guests.Count > 0)
        {
            var people = new StackPanel();
            var isMine = e.Guests.Any(g => g.IsOrganizer && Same(g.Name, me));
            foreach (var guest in e.Guests) people.Children.Add(Person(guest, me, isMine, e.Answer));
            // A long list scrolls by itself, with half a line on show to say that there is more.
            if (e.Guests.Count > ShownPeople) Add("People", new StackPanel { Children = { Words($"{e.Guests.Count} people", "Second"), new ScrollViewer { Content = people, MaxHeight = PersonHeight * (ShownPeople - .5), Margin = new Thickness(0, 8, 0, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 14, 0) }.Named("People") } });
            else Add("People", people);
        }
        if (e.Private) Add("Lock", Words("Private", size: 14));
        if (e.Notes != "") Add("Text", Reading(e.Notes));
        if (Why(e) is { } why)
        {
            var note = Words(why, "Second");
            note.TextWrapping = TextWrapping.Wrap;
            lines.Children.Add(new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 12, 0, 0), Margin = new Thickness(0, 14, 0, 0), Child = note }.Colored(Border.BorderBrushProperty, "Line"));
        }
        return lines;

        void Add(string icon, UIElement what)
        {
            var line = new DockPanel { Margin = new Thickness(0, lines.Children.Count == 0 ? 0 : 14, 0, 0) };
            var sign = Sign(icon, color: "Second");
            (sign.VerticalAlignment, sign.Margin) = (VerticalAlignment.Top, new Thickness(0, 2, 12, 0));
            line.Children.Add(sign);
            line.Children.Add(what);
            lines.Children.Add(line);
        }
    }

    /// <summary>Why there is no Edit button, for an event of the person's own. Nobody expects one on a meeting of someone else.</summary>
    private static string? Why(CalendarEvent e) =>
        e.CanEdit || e.CanAnswer ? null
        : e.HasGuests ? "Meetings with guests can't be changed yet."
        : e.Times.Count > 1 ? "Events that repeat can't be changed yet."
        : e.IsAllDay ? "All-day events can't be changed yet."
        : e.Kind == EventKind.Appointment ? "Events that go on past midnight can't be changed yet." : "This kind of event can't be changed yet.";

    private static StackPanel Both(string first, string second) => new() { Children = { Words(first, size: 14), Words(second, "Second") } };

    /// <summary>Text that can be selected, to copy an address or a link out of it.</summary>
    private static TextBox Reading(string text) => new() { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontSize = 14, Style = (Style)Application.Current.FindResource("Bare"), IsTabStop = false, Margin = new Thickness(-2, 0, 0, 0) };

    private static bool Same(string name, string other) => name.Equals(other, StringComparison.CurrentCultureIgnoreCase);

    /// <param name="isMine">Only the organizer of a meeting is told who hasn't answered.</param>
    private static DockPanel Person(Guest guest, string me, bool isMine, string myAnswer)
    {
        var isMe = Same(guest.Name, me);
        var name = isMe ? guest.Name + " (you)" : guest.Name;
        var said = isMe && myAnswer != "" ? myAnswer : guest.Reply;
        var (reply, color) = guest.IsOrganizer ? ("Organizer", "Second") : said switch { "accepted" => ("Accepted", "Accent"), "declined" => ("Declined", "Bad"), "tentative" => ("Maybe", "Second"), _ when !isMine || said == null => ("", "Second"), _ => ("No reply yet", "Second") };
        var letters = Words(string.Concat(guest.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(w => w[..1])), size: 12, strong: true);
        (letters.HorizontalAlignment, letters.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Center);
        var answer = Words(reply, color);
        (answer.VerticalAlignment, answer.Margin) = (VerticalAlignment.Center, new Thickness(8, 0, 0, 0));
        DockPanel.SetDock(answer, Dock.Right);
        var who = Words(name, size: 14);
        who.VerticalAlignment = VerticalAlignment.Center;
        return new() { Height = PersonHeight, Margin = new Thickness(0, -4, 0, 4), Children = { new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 0, 10, 0), Child = letters }.Colored(Border.BackgroundProperty, "Raised"), answer, who } };
    }
}
