using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ACMail.Core;

/// <param name="Reply">"accepted", "declined", "tentative", empty when there is no answer yet, or null when Domino didn't say.</param>
public sealed record Guest(string Name, bool IsOrganizer, string? Reply);

public sealed record EventTime(DateTimeOffset Start, DateTimeOffset End);

/// <summary>What Domino calls the kinds of calendar entries, by its own numbers.</summary>
public enum EventKind { Appointment, Anniversary, AllDay, Meeting, Reminder }

/// <summary>Something on the calendar. One that repeats has a time for each time it happens.</summary>
/// <param name="Unanswered">An invitation the person hasn't answered. Domino keeps those with the mail.</param>
/// <param name="Answer">What the person answered: "accepted", "tentative", or empty when they weren't invited or haven't answered.</param>
/// <param name="Moved">It is about a new time for a meeting there was an invitation for before.</param>
public sealed record CalendarEvent(string Unid, EventKind Kind, string Title, IReadOnlyList<EventTime> Times, string Place, string Notes, bool Private, IReadOnlyList<Guest> Guests, bool Unanswered = false, bool Moved = false, string Answer = "")
{
    [JsonIgnore] public bool IsAllDay => Kind is EventKind.Anniversary or EventKind.AllDay;
    [JsonIgnore] public bool HasGuests => Unanswered || Kind == EventKind.Meeting || Guests.Any(g => !g.IsOrganizer);
    /// <summary>For the first time, or with another answer than before.</summary>
    [JsonIgnore] public bool CanAnswer => Unanswered || Answer != "";
    /// <summary>Deleting a meeting would not tell its guests, and deleting one that repeats could take all of it.</summary>
    [JsonIgnore] public bool CanDelete => !HasGuests && Times.Count == 1;
    /// <summary>Domino's API has no way to say that an event is all day, so one of those would lose that.</summary>
    [JsonIgnore] public bool CanEdit => CanDelete && Kind == EventKind.Appointment && Times[0].Start.LocalDateTime.Date == Times[0].End.LocalDateTime.Date;
}

/// <summary>A calendar entry as the list has it. The list has wrong times on some servers, so those come from the entry itself.</summary>
/// <param name="Stamp">Differs once the entry has changed.</param>
/// <param name="Without">Times that were moved or called off since.</param>
public sealed record ListedEvent(string Unid, string Stamp, bool Private, IReadOnlyList<Guest> Guests, bool Unanswered = false, IReadOnlyList<DateTimeOffset>? Without = null, bool Moved = false);

/// <summary>What someone typed for an event of their own.</summary>
public sealed record EventDraft(string Title, DateTimeOffset Start, DateTimeOffset End, string Place, string Notes, bool Private);

/// <summary>One time an event happens, in local time.</summary>
public sealed record Occurrence(CalendarEvent Event, DateTime Start, DateTime End)
{
    /// <summary>The days it is on. One that ends at midnight isn't on the next day.</summary>
    public bool IsOn(DateTime day) => Start.Date <= day && (End > day || Start.Date == day);
    /// <summary>Shown over the hours instead of in them.</summary>
    public bool IsLong => Event.IsAllDay || End - Start >= TimeSpan.FromDays(1);
}

public static class EventParser
{
    public static ListedEvent? Listed(JsonObject entry)
    {
        var unid = Text(entry, "uid") is { Length: > 0 } id ? id : Text(entry, "@unid") is { Length: > 0 } other ? other : Text(entry, "unid");
        if (!IsUnid(unid)) return null;
        var guests = (entry["participants"] as JsonObject ?? []).Select(p => p.Value).OfType<JsonObject>().Select(p => new Guest(
            MessageParser.DisplayName(Text(p, "name") is { Length: > 0 } name ? name : Text(p, "email")),
            p["roles"] is JsonObject roles && (Text(roles, "chair") == "true" || Text(roles, "owner") == "true"),
            Reply(Text(p, "participationStatus")))).Where(g => g.Name != "").OrderByDescending(g => g.IsOrganizer).ToList();
        // The times in the list are left out: they can be those of the request.
        var stamp = string.Join('|', Text(entry, "updated"), Text(entry, "title"), Text(entry, "privacy"), string.Join(',', guests.Select(g => g.Name + g.Reply)));
        return new(unid.ToUpperInvariant(), stamp, Text(entry, "privacy") == "private", guests);
    }

    /// <summary>The event in a calendar document, or null when it has no time.</summary>
    public static CalendarEvent? FromDocument(ListedEvent listed, JsonObject document)
    {
        var starts = Dates(document, "CalendarDateTime") is { Count: > 0 } all ? all : Dates(document, "StartDateTime");
        if (starts.Count == 0) return null;
        // Only once the first start has told how long each one is.
        var without = listed.Without ?? [];
        var ends = Dates(document, "EndDateTime");
        // One that repeats can have a start for each time, but only the first end.
        var length = ends.Count > 0 && ends[0] > starts[0] ? ends[0] - starts[0] : TimeSpan.Zero;
        var kind = int.TryParse(Item(document, "AppointmentType"), out var number) && Enum.IsDefined((EventKind)number) ? (EventKind)number : EventKind.Appointment;
        var times = starts.Select((s, i) => new EventTime(s, ends.Count == starts.Count && ends[i] >= s ? ends[i] : s + length)).Where(t => !without.Contains(t.Start)).DistinctBy(t => t.Start).OrderBy(t => t.Start).ToList();
        if (times.Count == 0) return null;
        var place = Item(document, "Location") is { Length: > 0 } typed ? typed : RoomName(Item(document, "Room"));
        // The subject of an invitation can say "Invitation:" and the time as well, also after it was answered.
        var (title, topic) = (Item(document, "Subject"), Item(document, "Topic"));
        if (topic != "" && (listed.Unanswered || title.Contains(": " + topic, StringComparison.Ordinal))) title = topic;
        return new(listed.Unid, kind, Plain(title), times, Plain(place), Plain(MessageParser.FromDocument(document).Text.Trim()), listed.Private, listed.Guests, listed.Unanswered, listed.Moved, listed.Unanswered ? "" : AnswerIn(document));
    }

    /// <summary>A room is written with where it is: "Oak room/Main office@Company".</summary>
    private static string RoomName(string room) => MessageParser.DisplayName(room).Split('/', '@')[0].Trim();

    /// <summary>Some versions of the REST API save a comma with a backslash before it, as calendar files do.</summary>
    private static string Plain(string text) => text.Replace("\\,", ",").Replace("\\;", ";");

    private static string Reply(string status) => status is "accepted" or "declined" or "tentative" ? status : "";

    /// <summary>
    /// What Domino's own list of events leaves out, from documents that have a time on the calendar: invitations
    /// without an answer, and events that repeat. A meeting that was moved or called off after the invitation has a
    /// document for that too, which says which meeting it is about and, for one that repeats, which time of it.
    /// </summary>
    /// <param name="Gone">Events that have a newer time in a document of their own, or are called off.</param>
    /// <param name="Without">For events that repeat, the times that were moved or called off.</param>
    public sealed record Notices(IReadOnlyList<ListedEvent> Events, IReadOnlySet<string> Gone, IReadOnlyDictionary<string, IReadOnlyList<DateTimeOffset>> Without);

    public static Notices FromSearch(IReadOnlyList<JsonObject> documents)
    {
        const string invited = "I", moved = "U", calledOff = "C";
        var all = documents.Select(d => (
            Unid: DominoClient.Text((Node(d, "@meta") as JsonObject)?["unid"]).ToUpperInvariant(), About: Item(d, "ApptUNID").ToUpperInvariant(), Type: Item(d, "NoticeType"),
            IsNotice: Item(d, "Form").Equals("Notice", StringComparison.OrdinalIgnoreCase), IsDone: Item(d, "RespActTaken") == "1", OnCalendar: Dates(d, "CalendarDateTime").Count > 0,
            Instead: Item(d, "OrgRepeat") != "1" ? [] : Dates(d, "RepeatInstanceDates") is { Count: > 0 } some ? some : Dates(d, "OriginalStartDate"), Sent: Dates(d, "DeliveredDate").FirstOrDefault(), Document: d)).Where(d => IsUnid(d.Unid)).ToList();
        var changes = all.Where(d => d.IsNotice && d.About != "" && d.Type is moved or calledOff).ToList();
        // One time of a series, or the whole meeting. The answered ones are already part of the meeting itself.
        var without = changes.Where(c => c.Instead.Count > 0).GroupBy(c => c.About).ToDictionary(g => g.Key, g => (IReadOnlyList<DateTimeOffset>)g.SelectMany(c => c.Instead).Distinct().Order().ToList());
        var whole = changes.Where(c => c.Instead.Count == 0 && Item(c.Document, "OrgRepeat") != "1" && !c.IsDone && (c.Type == calledOff || c.OnCalendar)).ToList();
        var gone = whole.Select(c => c.About).ToHashSet();
        var events = all.Where(d => d.OnCalendar && (d.IsNotice ? !d.IsDone && d.Type is invited or moved : d.Type is not ("R" or calledOff)))
            // What is newest counts, when a meeting was moved more than once, or called off after that.
            .Where(d => !d.IsNotice || !changes.Any(c => c.About == d.About && c.Unid != d.Unid && c.Instead.SequenceEqual(d.Instead) && c.Sent > d.Sent && (c.Type == calledOff || c.OnCalendar)))
            .Where(d => d.IsNotice || !gone.Contains(d.Unid))
            .Select(d => new ListedEvent(d.Unid, "", false, GuestsOf(d.Document), d.IsNotice, without.GetValueOrDefault(d.About is "" ? d.Unid : d.About) is { } times && d.Instead.Count == 0 ? times : null, d.IsNotice && d.Type == moved) is var e
                ? e with { Stamp = string.Join('|', DominoClient.Text((Node(d.Document, "@meta") as JsonObject)?["revision"]), DominoClient.Text((Node(d.Document, "@meta") as JsonObject)?["lastmodified"]), string.Join(',', e.Without ?? [])) } : e).ToList();
        return new(events, gone, without);
    }

    /// <summary>Whether the document is an invitation that still waits for an answer.</summary>
    public static bool IsWaiting(JsonObject document) => Item(document, "Form").Equals("Notice", StringComparison.OrdinalIgnoreCase) && Item(document, "NoticeType") is "I" or "U" && Item(document, "RespActTaken") != "1";
    /// <summary>A meeting someone was invited to keeps their answer. One they made themself has none.</summary>
    private static string AnswerIn(JsonObject document) => !Item(document, "Form").Equals("Appointment", StringComparison.OrdinalIgnoreCase) ? ""
        : Item(document, "NoticeType") switch { "" or "I" or "U" or "C" or "R" => "", "A" => "accepted", _ => "tentative" };

    public static bool IsDeclined(JsonObject document) => Item(document, "NoticeType") == "R" || Dates(document, "CalendarDateTime").Count == 0;

    private static bool IsUnid(string text) => text.Length == 32 && text.All(char.IsAsciiHexDigit);

    private static List<Guest> GuestsOf(JsonObject document)
    {
        IEnumerable<string> Names(string item) => (Node(document, item) is JsonArray many ? many.Select(DominoClient.Text) : [Item(document, item)]).Select(MessageParser.DisplayName).Where(n => n != "");
        var chair = Names("Chair").FirstOrDefault() ?? "";
        return Names("RequiredAttendees").Concat(Names("OptionalAttendees")).Where(n => !n.Equals(chair, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(n => new Guest(n, false, null)).Prepend(new Guest(chair, true, null)).Where(g => g.Name != "").ToList();
    }

    private static string Text(JsonObject json, string name) => DominoClient.Text(json[name]);

    // Domino keeps the case an item was first written in, which differs.
    private static JsonNode? Node(JsonObject document, string name) => document.FirstOrDefault(i => i.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    private static string Item(JsonObject document, string name) => DominoClient.Text(Node(document, name));

    private static List<DateTimeOffset> Dates(JsonObject document, string name) =>
        (Node(document, name) is JsonArray many ? many.Select(DominoClient.Text) : [Item(document, name)])
        .Select(t => DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date.ToUniversalTime() : (DateTimeOffset?)null).OfType<DateTimeOffset>().ToList();
}

/// <summary>What the calendar shows, worked out from its events.</summary>
public static class Agenda
{
    /// <summary>What happens from one day up to another, in order.</summary>
    public static IReadOnlyList<Occurrence> Between(IEnumerable<CalendarEvent> events, DateTime from, DateTime to) => All(events).Where(o => o.Start < to && (o.End > from || o.Start >= from)).ToList();

    private static IEnumerable<Occurrence> All(IEnumerable<CalendarEvent> events) => events.SelectMany(e => e.Times.Select(t => new Occurrence(e, t.Start.LocalDateTime, t.End.LocalDateTime)))
        .OrderBy(o => o.Start).ThenByDescending(o => o.End).ThenBy(o => o.Event.Title, StringComparer.CurrentCultureIgnoreCase);

    /// <summary>
    /// Events having every word typed, in the name, place, notes or people. What is coming up is first, soonest
    /// first, and then what has been, latest first. One that repeats is listed once, at its next time or its last.
    /// </summary>
    public static IReadOnlyList<Occurrence> Search(IEnumerable<CalendarEvent> events, string typed, DateTime now)
    {
        var words = Words(typed);
        if (words.Count == 0) return [];
        var found = events.Where(e => words.All(w => Parts(e).Any(p => Has(p, w)))).Select(e => { var times = All([e]).ToList(); return times.FirstOrDefault(t => t.End > now || t.Start >= now) ?? times[^1]; }).ToList();
        return [.. found.Where(o => IsComing(o, now)).OrderBy(o => o.Start), .. found.Where(o => !IsComing(o, now)).OrderByDescending(o => o.Start)];
    }

    /// <summary>How many events of today aren't over yet. One that takes all day is never over, so it doesn't count.</summary>
    public static int LeftToday(IEnumerable<CalendarEvent> events, DateTime now) => Between(events, now.Date, now.Date.AddDays(1)).Count(o => !o.IsLong && IsComing(o, now));

    /// <summary>
    /// Events that start within the time someone wants to be told ahead, and haven't started. Not those that take all day,
    /// and not invitations without an answer.
    /// </summary>
    public static IReadOnlyList<Occurrence> Upcoming(IEnumerable<CalendarEvent> events, DateTime now, TimeSpan ahead) => ahead <= TimeSpan.Zero ? []
        : Between(events.Where(e => !e.Unanswered), now, now + ahead + TimeSpan.FromTicks(1)).Where(o => !o.IsLong && o.Start > now).ToList();

    public static bool IsComing(Occurrence o, DateTime now) => o.End > now || o.Start >= now;

    public static IReadOnlyList<string> Words(string typed) => typed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(w => w.Any(char.IsLetterOrDigit)).ToList();

    private static IEnumerable<string> Parts(CalendarEvent e) => [e.Title, e.Place, e.Notes, .. e.Guests.Select(g => g.Name)];

    /// <summary>Whether a word in the text starts with this one.</summary>
    private static bool Has(string text, string word) => At(text, word) >= 0;

    public static int At(string text, string word)
    {
        for (var at = text.IndexOf(word, StringComparison.CurrentCultureIgnoreCase); at >= 0; at = at + 1 < text.Length ? text.IndexOf(word, at + 1, StringComparison.CurrentCultureIgnoreCase) : -1)
            if (at == 0 || !char.IsLetterOrDigit(text[at - 1]) || !char.IsLetterOrDigit(word[0])) return at;
        return -1;
    }

    /// <summary>Where the words were found, for an event whose name doesn't have them all. The place when it does.</summary>
    public static string Where(CalendarEvent e, string typed)
    {
        var missing = Words(typed).Where(w => !Has(e.Title, w)).ToList();
        if (missing.Count == 0 || missing.Any(w => Has(e.Place, w))) return e.Place;
        if (e.Guests.FirstOrDefault(g => missing.Any(w => Has(g.Name, w))) is { } guest) return "With " + guest.Name;
        var line = e.Notes.Split('\n').FirstOrDefault(l => missing.Any(w => Has(l, w)))?.Trim() ?? "";
        const int before = 20;
        var start = missing.Select(w => At(line, w)).Where(a => a >= 0).DefaultIfEmpty(0).Min();
        return "Notes: " + (start > before ? "..." + line[line.LastIndexOf(' ', start - 1 > before ? start - before : start)..].TrimStart() : line);
    }

    /// <summary>Puts events that overlap side by side: the column each is in, and how many there are.</summary>
    public static IReadOnlyList<(Occurrence Event, int Column, int Columns)> SideBySide(IEnumerable<Occurrence> day, TimeSpan shortest)
    {
        var placed = new List<(Occurrence, int, int)>();
        var group = new List<(Occurrence Event, int Column)>();
        var ends = new List<DateTime>();
        foreach (var o in day.OrderBy(o => o.Start).ThenByDescending(o => o.End))
        {
            if (ends.Count > 0 && ends.All(e => e <= o.Start)) Close();
            // A short event is drawn taller than it is, and must not cover the next one.
            var end = o.End - o.Start < shortest ? o.Start + shortest : o.End;
            var column = ends.FindIndex(e => e <= o.Start);
            if (column < 0) { column = ends.Count; ends.Add(end); } else ends[column] = end;
            group.Add((o, column));
        }
        Close();
        return placed;

        void Close()
        {
            placed.AddRange(group.Select(g => (g.Event, g.Column, ends.Count)));
            group.Clear();
            ends.Clear();
        }
    }

    /// <summary>A time as someone would type it: 9, 9:30, 930, 2 pm, 14:00. Without am or pm, 1 to 6 are in the afternoon.</summary>
    public static TimeSpan? Time(string typed)
    {
        var text = typed.Trim().ToLowerInvariant().Replace(".", "").Replace(" ", "");
        var half = text.EndsWith("am") || text.EndsWith("pm") ? text[^2..] : text.EndsWith('a') || text.EndsWith('p') ? text[^1] + "m" : "";
        if (half != "") text = text[..^(text.EndsWith('m') ? 2 : 1)];
        var parts = text.Split(':');
        if (parts.Length == 1 && text.Length is 3 or 4) parts = [text[..^2], text[^2..]];
        if (parts.Length > 2 || !parts.All(p => p.Length is 1 or 2 && p.All(char.IsAsciiDigit)) || (parts.Length == 2 && parts[1].Length != 2)) return null;
        var (hour, minute) = (int.Parse(parts[0]), parts.Length == 2 ? int.Parse(parts[1]) : 0);
        if (minute > 59 || hour > 23 || (half != "" && hour is 0 or > 12)) return null;
        if (half == "pm" && hour < 12 || half == "" && hour is >= 1 and <= 6 && parts[0].Length == 1) hour += 12;
        if (half == "am" && hour == 12) hour = 0;
        return new TimeSpan(hour, minute, 0);
    }
}

/// <summary>Days and times in words, the short way: "10 - 11:30 AM".</summary>
public static class EventWords
{
    private static CultureInfo Here => CultureInfo.CurrentCulture;
    private static bool HasHalves => Here.DateTimeFormat.ShortTimePattern.Contains('t');

    public static string Clock(DateTime time) => !HasHalves ? time.ToString("t", Here) : time.ToString(time.Minute == 0 ? "h tt" : "h:mm tt", Here);

    public static string Hours(DateTime start, DateTime end) => start == end ? Clock(start)
        : (HasHalves && start.Date == end.Date && start.Hour < 12 == end.Hour < 12 ? start.ToString(start.Minute == 0 ? "%h" : "h:mm", Here) : Clock(start)) + " - " + Clock(end);

    /// <param name="brief">With the names of the day and the month cut short.</param>
    public static string Day(DateTime day, bool brief = false) => day.ToString(brief ? "ddd, MMM d" : "dddd, MMMM d", Here) + (day.Year == DateTime.Today.Year ? "" : day.ToString(", yyyy", Here));

    public static string Hours(Occurrence o)
    {
        var last = o.End > o.Start ? o.End.AddTicks(-1).Date : o.Start.Date;
        if (o.Event.IsAllDay) return last == o.Start.Date ? "All day" : "All day, until " + Day(last);
        return last == o.Start.Date ? Hours(o.Start, o.End) : $"{Clock(o.Start)} - {Day(o.End)}, {Clock(o.End)}";
    }

    /// <summary>How long it is until an event, for a reminder of it.</summary>
    public static string Until(DateTime start, DateTime now) => (int)Math.Ceiling((start - now).TotalMinutes) is var minutes and > 1 ? $"In {minutes} minutes" : "In 1 minute";

    public static string When(Occurrence o) => $"{Day(o.Start)}, {Hours(o)}";

    /// <summary>From one day to another, without saying a month or year twice.</summary>
    public static string Range(DateTime first, DateTime last, bool brief = false)
    {
        // Two long months wouldn't fit between the arrows.
        string month = brief || first.Month != last.Month ? "MMM d" : "MMMM d", year = brief ? "" : ", yyyy";
        return first.ToString(first.Year == last.Year || brief ? month : month + year, Here) + " - " + last.ToString((first.Month == last.Month ? "%d" : month) + year, Here);
    }
}
