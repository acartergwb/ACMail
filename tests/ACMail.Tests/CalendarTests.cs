using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ACMail.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ACMail.Tests;

public sealed class CalendarTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string Id = new('A', 32);
    private readonly string _folder = Directory.CreateTempSubdirectory("acmail-test-").FullName;
    private readonly FakeDomino _domino = new();
    private readonly MailStore _store;
    private readonly SyncEngine _sync;
    private readonly List<string> _log = [];

    public CalendarTests()
    {
        _store = new MailStore(Path.Combine(_folder, "mail.db"), RandomNumberGenerator.GetBytes(32));
        _sync = Engine();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    private SyncEngine Engine() => new(new DominoClient(FakeDomino.Address, "sam", "right", _domino), _store, line => { lock (_log) _log.Add(line); });
    private CalendarEvent Only => Assert.Single(_store.Events());

    // ---- reading

    private static CalendarEvent? Read(string json, IReadOnlyList<Guest>? guests = null) => EventParser.FromDocument(new(Id, "", false, guests ?? []), JsonNode.Parse(json)!.AsObject());

    [Fact]
    public void Reads_an_event_whatever_the_case_of_its_items()
    {
        var e = Read("""{"SUBJECT":"Plan\\, then print","calendardatetime":"2027-01-13T15:00:00Z","EndDateTime":"2027-01-13T16:30:00Z","AppointmentType":"0","location":"Maple room","Body":"Pick two."}""")!;
        Assert.Equal(("Plan, then print", "Maple room", "Pick two."), (e.Title, e.Place, e.Notes));
        Assert.Equal(new EventTime(new(2027, 1, 13, 15, 0, 0, TimeSpan.Zero), new(2027, 1, 13, 16, 30, 0, TimeSpan.Zero)), Assert.Single(e.Times));
        Assert.True(e is { CanEdit: true, CanDelete: true, HasGuests: false, IsAllDay: false });
    }

    [Fact]
    public void An_event_that_repeats_has_every_time_and_is_read_only()
    {
        var e = Read("""{"Subject":"Standup","CalendarDateTime":["2027-01-13T15:00:00Z","2027-01-12T15:00:00Z"],"EndDateTime":"2027-01-13T15:15:00Z"}""")!;
        Assert.Equal([12, 13], e.Times.Select(t => t.Start.Day));
        Assert.All(e.Times, t => Assert.Equal(TimeSpan.FromMinutes(15), t.End - t.Start));
        Assert.False(e.CanEdit || e.CanDelete);
    }

    [Fact]
    public void All_day_and_meetings_and_events_without_a_time()
    {
        var allDay = Read("""{"AppointmentType":"2","CalendarDateTime":"2027-01-13T05:00:00Z","EndDateTime":"2027-01-14T04:59:00Z"}""")!;
        Assert.True(allDay is { IsAllDay: true, CanEdit: false, CanDelete: true });
        var meeting = Read("""{"AppointmentType":"3","CalendarDateTime":"2027-01-13T15:00:00Z","Room":"CN=Oak Room/O=Company"}""")!;
        Assert.True(meeting is { HasGuests: true, CanEdit: false, CanDelete: false, Place: "Oak Room" });
        Assert.Null(Read("""{"Subject":"No time"}"""));
    }

    [Fact]
    public void The_list_gives_guests_but_never_a_time()
    {
        JsonObject Entry(string start) => JsonNode.Parse("{\"uid\":\"" + Id.ToLowerInvariant() + "\",\"title\":\"Plan\",\"start\":\"" + start + "\",\"privacy\":\"private\",\"participants\":{"
            + "\"1\":{\"email\":\"CN=Dana Ruiz/O=Company\",\"participationStatus\":\"needs-action\"},\"2\":{\"name\":\"Lee Park\",\"roles\":{\"chair\":true},\"participationStatus\":\"accepted\"}}}")!.AsObject();
        var listed = EventParser.Listed(Entry("2027-01-13T10:00:00"))!;
        Assert.True(listed.Private);
        Assert.Equal(Id, listed.Unid);
        Assert.Equal([new("Lee Park", true, "accepted"), new("Dana Ruiz", false, "")], listed.Guests);
        Assert.Equal(listed.Stamp, EventParser.Listed(Entry("2027-01-13T11:11:11"))!.Stamp);
        Assert.Null(EventParser.Listed(new JsonObject { ["uid"] = "../x" }));
    }

    // ---- keeping up with Domino

    [Fact]
    public async Task Takes_the_times_from_the_events_since_the_list_can_be_wrong()
    {
        var entry = new FakeDomino.Entry(1);
        _domino.Calendar.Add(entry);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(new EventTime(entry.Start, entry.End), Assert.Single(Only.Times));
        // Asked again at every check for mail, but the event is only read when it changed.
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal((2, 1), (_domino.CalendarLists.Count, _domino.EventReads));
    }

    [Fact]
    public async Task Changes_made_elsewhere_show_at_the_next_check_for_mail()
    {
        _domino.Calendar.AddRange([new(1), new(2)]);
        Notice("I", Meeting, Next.AddDays(-9), Text(Next));
        _domino.Inbox.AddRange([new(1), new(2)]);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(3, _store.Events().Count);
        var searches = _domino.Searches;
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(searches, _domino.Searches);
        _domino.Calendar.RemoveAt(0);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(2, _store.Events().Count);
        // An invitation goes together with its mail.
        _domino.Notices.Clear();
        _domino.Inbox.RemoveAt(1);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal("Event 2", Only.Title);
        // While someone is looking, it doesn't take a change in the mail.
        Notice("I", Meeting, Next.AddDays(-9), Text(Next));
        _sync.CalendarWatched = true;
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(2, _store.Events().Count);
    }

    [Fact]
    public async Task An_invitation_in_the_trash_is_not_shown()
    {
        Notice("I", Meeting, Next.AddDays(-9), Text(Next));
        _domino.Trash.Add(new(1) { Unid = Meeting });
        await _sync.SyncOnceAsync(Ct);
        Assert.Empty(_store.Events());
    }

    [Fact]
    public async Task What_was_deleted_elsewhere_goes_instead_of_failing()
    {
        var saved = await _sync.SaveEventAsync(null, Draft(), Ct);
        _domino.Calendar.Clear();
        // Just made here, so ACMail looks whether it is only not listed yet.
        await _sync.SyncOnceAsync(Ct);
        Assert.Empty(_store.Events());
        _domino.Calendar.AddRange([new(1), new(2)]);
        await _sync.SyncOnceAsync(Ct);
        var (one, two) = (_store.Events()[0], _store.Events()[1]);
        _domino.Calendar.Clear();
        await _sync.DeleteEventAsync(one, Ct);
        var problem = await Assert.ThrowsAsync<DominoException>(() => _sync.SaveEventAsync(two, Draft(), Ct));
        Assert.Equal("This event was deleted somewhere else.", problem.Message);
        Assert.Empty(_store.Events());
    }

    // ---- answering

    [Theory]
    [InlineData("accepted", 1)] [InlineData("tentative", 1)] [InlineData("declined", 0)]
    public async Task Answers_an_invitation_once(string answer, int left)
    {
        Notice("I", Meeting, Next.AddDays(-9), Text(Next));
        await _sync.SyncOnceAsync(Ct);
        Assert.True(Only.CanAnswer);
        await _sync.AnswerAsync(Only, answer, Ct);
        Assert.Equal([(Meeting, answer)], _domino.Answers);
        Assert.Equal(left, _store.Events().Count(e => !e.Unanswered));
        Assert.All(_store.Events(), e => Assert.Equal("Staff meeting", e.Title));
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal((left, left), (_store.Events().Count, _store.Events().Count(e => !e.Unanswered)));
    }

    [Fact]
    public async Task Says_so_when_domino_does_not_keep_an_answer()
    {
        Notice("I", Meeting, Next.AddDays(-9), Text(Next));
        await _sync.SyncOnceAsync(Ct);
        _domino.IgnoresAnswers = true;
        var problem = await Assert.ThrowsAsync<DominoException>(() => _sync.AnswerAsync(Only, "accepted", Ct));
        Assert.Contains("didn't keep it", problem.Message);
        Assert.True(Only.Unanswered);
        _domino.Before = r => r.RequestUri!.AbsolutePath.Contains("calendarresponse") ? throw new TaskCanceledException() : null;
        Assert.Contains("may have been sent", (await Assert.ThrowsAsync<DominoException>(() => _sync.AnswerAsync(Only, "accepted", Ct))).Message);
        _domino.Before = _ => null;
        _domino.Notices.Clear();
        Assert.True((await Assert.ThrowsAsync<DominoException>(() => _sync.AnswerAsync(Only, "accepted", Ct))).IsGone);
        Assert.Empty(_store.Events());
    }

    [Fact]
    public async Task Another_answer_takes_the_place_of_the_first()
    {
        Notice("I", Meeting, Next.AddDays(-9), Text(Next));
        await _sync.SyncOnceAsync(Ct);
        await _sync.AnswerAsync(Only, "accepted", Ct);
        Assert.True(Only is { Answer: "accepted", CanAnswer: true, Unanswered: false });
        await _sync.AnswerAsync(Only, "tentative", Ct);
        Assert.Equal("tentative", Only.Answer);
        _domino.IgnoresAnswers = true;
        Assert.Contains("didn't keep it", (await Assert.ThrowsAsync<DominoException>(() => _sync.AnswerAsync(Only, "declined", Ct))).Message);
        Assert.Equal("tentative", Only.Answer);
        _domino.IgnoresAnswers = false;
        await _sync.AnswerAsync(Only, "declined", Ct);
        Assert.Empty(_store.Events());
        Assert.Equal(["accepted", "tentative", "declined", "declined"], _domino.Answers.Select(a => a.Answer));
    }

    [Fact]
    public async Task Answers_a_series_at_once_and_a_new_time_by_its_own_document()
    {
        Notice("I", Meeting, Next.AddDays(-9), new JsonArray(Text(Next), Text(Next.AddDays(7))), repeats: true);
        var other = new string('C', 32);
        _domino.Calendar.Add(new(1) { Unid = other, Kind = "3", Start = Next, End = Next.AddHours(1) });
        var moved = Notice("U", other, Next.AddDays(-7), Text(Next.AddHours(2)));
        await _sync.SyncOnceAsync(Ct);
        await _sync.AnswerAsync(_store.Events().Single(e => e.Times.Count == 2), "accepted", Ct);
        await _sync.AnswerAsync(_store.Events().Single(e => e.Moved), "accepted", Ct);
        Assert.Equal([(Meeting, "accepted"), (moved, "accepted")], _domino.Answers);
        (_domino.Calendar[0].Start, _domino.Calendar[0].Updated) = (Next.AddHours(2), "2");
        await _sync.SyncOnceAsync(Ct);
        Assert.DoesNotContain(_store.Events(), e => e.Unanswered);
        Assert.Equal([Next, Next.AddHours(2), Next.AddDays(7)], Starts);
    }

    [Fact]
    public async Task There_is_no_answer_to_an_event_of_ones_own()
    {
        _domino.Calendar.Add(new(1) { Kind = "3" });
        await _sync.SyncOnceAsync(Ct);
        Assert.False(Only.CanAnswer);
    }

    [Fact]
    public async Task Refresh_brings_changes_and_drops_what_is_gone()
    {
        _domino.Calendar.AddRange([new(1), new(2)]);
        await _sync.SyncOnceAsync(Ct);
        _domino.Calendar.RemoveAt(0);
        (_domino.Calendar[0].Title, _domino.Calendar[0].Updated) = ("New name", "2");
        _sync.Refresh();
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal("New name", Only.Title);
    }

    [Fact]
    public async Task A_long_calendar_is_read_in_parts_with_mail_in_between()
    {
        _domino.Inbox.Add(new(1));
        for (var n = 0; n < 150; n++) _domino.Calendar.Add(new(n));
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal((60, 1), (_store.Events().Count, _store.Count(Folder.Inbox)));
        _domino.Inbox.Add(new(2));
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal((120, 2), (_store.Events().Count, _store.Count(Folder.Inbox)));
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal((150, 1), (_store.Events().Count, _domino.CalendarLists.Count));
        Assert.Equal(2, _domino.Searches);
    }

    [Fact]
    public async Task Mail_goes_on_when_the_calendar_is_refused_or_an_event_is_broken()
    {
        _domino.Inbox.Add(new(1));
        _domino.RefusesCalendar = true;
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal("Body of message 1", _store.Content(1.ToString("X32"))!.Text);
        _domino.RefusesCalendar = false;
        _domino.Calendar.AddRange([new(1), new(2)]);
        _domino.Broken.Add(_domino.Calendar[0].Unid);
        _sync.Refresh();
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal("Event 2", Only.Title);
        Assert.DoesNotContain(_log, l => l.Contains("Event"));
    }

    // ---- what Domino's list leaves out

    private static readonly DateTime Next = DateTime.UtcNow.Date.AddDays(4).AddHours(20);
    private static string Text(DateTime at) => at.ToString("yyyy-MM-ddTHH:mm:ss") + ".00Z";
    private static readonly string Meeting = new('B', 32);

    private string Notice(string type, string about, DateTime sent, JsonNode? times, DateTime? instead = null, string form = "Notice", bool repeats = false)
    {
        var unid = type == "I" || form == "Appointment" ? about : (0xF0000 + _domino.Notices.Count).ToString("X32");
        var document = new JsonObject
        {
            ["Form"] = form, ["NoticeType"] = type, ["AppointmentType"] = "3", ["ApptUNID"] = about, ["Subject"] = "Invitation: Staff meeting (today)", ["Topic"] = "Staff meeting", ["Body"] = "Bring ideas.",
            ["Chair"] = "CN=Marcus Lee/O=Company", ["RequiredAttendees"] = new JsonArray("CN=Dana Ruiz/O=Company", "CN=Marcus Lee/O=Company"), ["Room"] = "Oak room/Main office@Company", ["DeliveredDate"] = Text(sent), ["StartDateTime"] = Text(Next)
        };
        if (times != null) (document["CalendarDateTime"], document["EndDateTime"]) = (times, Text(Next.AddMinutes(30)));
        if (instead is { } original) (document["OrgRepeat"], document["OriginalStartDate"]) = ("1", Text(original));
        if (repeats) (document["OrgRepeat"], document["Repeats"]) = ("1", "1");
        _domino.Notices[unid] = document;
        return unid;
    }

    private List<DateTime> Starts => _store.Events().SelectMany(e => e.Times).Select(t => t.Start.UtcDateTime).Order().ToList();
    private async Task SyncAgain() { _sync.Refresh(); await _sync.SyncOnceAsync(Ct); }

    [Fact]
    public async Task Shows_an_invitation_without_an_answer()
    {
        Notice("I", Meeting, Next.AddDays(-9), Text(Next));
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(("Staff meeting", "Oak room", "Bring ideas.", true, false, false), (Only.Title, Only.Place, Only.Notes, Only.Unanswered, Only.CanEdit, Only.CanDelete));
        Assert.Equal([new("Marcus Lee", true, null), new("Dana Ruiz", false, null)], Only.Guests);
        Assert.Equal([Next], Starts);
        // Once answered, it is in Domino's own list under the same id.
        _domino.Notices[Meeting]["Form"] = "Appointment";
        _domino.Notices[Meeting]["NoticeType"] = "A";
        _domino.Calendar.Add(new(1) { Unid = Meeting, Kind = "3" });
        await SyncAgain();
        Assert.False(Only.Unanswered);
    }

    [Fact]
    public async Task An_invitation_that_was_moved_has_only_its_newest_time()
    {
        Notice("I", Meeting, Next.AddDays(-9), Text(Next));
        Notice("U", Meeting, Next.AddDays(-8), Text(Next.AddHours(1)));
        Notice("U", Meeting, Next.AddDays(-7), Text(Next.AddHours(2)));
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal([Next.AddHours(2)], Starts);
        Notice("C", Meeting, Next.AddDays(-6), null);
        await SyncAgain();
        Assert.Empty(Starts);
    }

    [Fact]
    public async Task A_meeting_already_accepted_follows_a_move_and_a_cancellation()
    {
        _domino.Calendar.Add(new(1) { Unid = Meeting, Kind = "3", Start = Next, End = Next.AddHours(1) });
        await _sync.SyncOnceAsync(Ct);
        Notice("U", Meeting, Next.AddDays(-7), Text(Next.AddDays(1)));
        await SyncAgain();
        Assert.Equal([Next.AddDays(1)], Starts);
        Assert.True(Only.Unanswered);
        // Accepted: the meeting itself has the new time, and the note is done with.
        _domino.Notices.Values.Single()["RespActTaken"] = "1";
        (_domino.Calendar[0].Start, _domino.Calendar[0].End, _domino.Calendar[0].Updated) = (Next.AddDays(1), Next.AddDays(1).AddHours(1), "2");
        await SyncAgain();
        Assert.False(Only.Unanswered);
        Notice("C", Meeting, Next.AddDays(-6), null);
        await SyncAgain();
        Assert.Empty(Starts);
    }

    [Fact]
    public async Task One_time_of_a_series_can_be_moved_or_called_off()
    {
        Notice("A", Meeting, Next.AddDays(-9), new JsonArray(Text(Next), Text(Next.AddDays(7)), Text(Next.AddDays(14))), form: "Appointment", repeats: true);
        await _sync.SyncOnceAsync(Ct);
        Assert.False(Only.Unanswered);
        Assert.Equal([Next, Next.AddDays(7), Next.AddDays(14)], Starts);
        Notice("U", Meeting, Next.AddDays(-8), Text(Next.AddDays(8)), instead: Next.AddDays(7));
        Notice("C", Meeting, Next.AddDays(-8), null, instead: Next.AddDays(14));
        await SyncAgain();
        Assert.Equal([Next, Next.AddDays(8)], Starts);
    }

    [Fact]
    public async Task Answers_from_others_and_what_was_declined_are_not_shown()
    {
        Notice("A", Meeting, Next.AddDays(-9), Text(Next), form: "Notice");
        Notice("R", new('C', 32), Next.AddDays(-9), Text(Next), form: "Appointment");
        Notice("E", Meeting, Next.AddDays(-9), null);
        await _sync.SyncOnceAsync(Ct);
        Assert.Empty(Starts);
    }

    [Fact]
    public async Task Invitations_stay_when_a_later_search_is_refused()
    {
        _domino.RefusesSearch = true;
        _domino.Calendar.Add(new(1));
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal("Event 1", Only.Title);
        _domino.RefusesSearch = false;
        Notice("I", Meeting, Next.AddDays(-9), Text(Next));
        await SyncAgain();
        Assert.Equal(2, _store.Events().Count);
        _domino.RefusesSearch = true;
        await SyncAgain();
        Assert.Equal(2, _store.Events().Count);
        Assert.False(_sync.CalendarRefused);
    }

    // ---- the person's own changes

    private static EventDraft Draft(string title = "Plan, print", int hour = 15) => new(title, DateTime.UtcNow.Date.AddDays(3).AddHours(hour), DateTime.UtcNow.Date.AddDays(3).AddHours(hour + 1), "Maple room", "Notes here", true);

    [Fact]
    public async Task Makes_an_event_in_utc_and_reads_it_back()
    {
        var saved = await _sync.SaveEventAsync(null, Draft(), Ct);
        var sent = Assert.Single(_domino.SavedEvents);
        Assert.Equal(("UTC", "PT60M", "private"), ((string)sent["timeZone"]!, (string)sent["duration"]!, (string)sent["privacy"]!));
        Assert.Equal(Draft().Start.ToString("yyyy-MM-ddTHH:mm:ss"), (string)sent["start"]!);
        Assert.Equal(("Plan, print", "Maple room", "Notes here", true, true), (saved.Title, saved.Place, saved.Notes, saved.Private, saved.CanEdit));
        Assert.Equal(Draft().Start, Only.Times[0].Start);
    }

    [Fact]
    public async Task Own_changes_stay_while_dominos_list_is_behind()
    {
        _domino.ListLags = true;
        var saved = await _sync.SaveEventAsync(null, Draft(), Ct);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(saved.Unid, Only.Unid);
        await _sync.SaveEventAsync(saved, Draft("Later", 17), Ct);
        Assert.Equal(("Later", Draft(hour: 17).Start), (Only.Title, Only.Times[0].Start));
        Assert.Single(_domino.Calendar);
        await _sync.DeleteEventAsync(Only, Ct);
        Assert.Empty(_store.Events());
        Assert.Empty(_domino.Calendar);
    }

    [Fact]
    public async Task A_deleted_event_still_in_the_list_does_not_come_back()
    {
        _domino.Calendar.Add(new(1));
        await _sync.SyncOnceAsync(Ct);
        var entry = _domino.Calendar[0];
        await _sync.DeleteEventAsync(Only, Ct);
        _domino.Calendar.Add(entry);
        _sync.Refresh();
        await _sync.SyncOnceAsync(Ct);
        Assert.Empty(_store.Events());
    }

    [Fact]
    public async Task A_change_domino_refuses_changes_nothing_here()
    {
        _domino.Calendar.Add(new(1));
        await _sync.SyncOnceAsync(Ct);
        var before = Only;
        _domino.Before = r => r.Method == HttpMethod.Put || r.Method == HttpMethod.Delete ? new(HttpStatusCode.InternalServerError) : null;
        await Assert.ThrowsAsync<DominoException>(() => _sync.SaveEventAsync(before, Draft(), Ct));
        await Assert.ThrowsAsync<DominoException>(() => _sync.DeleteEventAsync(before, Ct));
        Assert.Equal("Event 1", Only.Title);
    }

    [Fact]
    public async Task Never_changes_or_deletes_a_meeting()
    {
        _domino.Calendar.Add(new(1) { Kind = "3" });
        await _sync.SyncOnceAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sync.SaveEventAsync(Only, Draft(), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sync.DeleteEventAsync(Only, Ct));
        Assert.Single(_domino.Calendar);
    }

    [Fact]
    public async Task Starting_over_drops_the_calendar()
    {
        await _sync.SaveEventAsync(null, Draft(), Ct);
        _store.StartOver();
        Assert.Empty(_store.Events());
    }

    // ---- what is on show

    private static readonly DateTime Day = new(2027, 1, 13);
    private static CalendarEvent At(string title, double from, double to, string place = "", string notes = "", params Guest[] guests) =>
        new(title, EventKind.Appointment, title, [new(Day.AddHours(from), Day.AddHours(to))], place, notes, false, guests);

    [Fact]
    public void Between_takes_what_touches_the_days()
    {
        CalendarEvent[] events = [At("late", 22, 24), At("over", 23, 25), At("next", 24, 25), At("moment", 9, 9), At("before", -2, 0)];
        Assert.Equal(["moment", "late", "over"], Agenda.Between(events, Day, Day.AddDays(1)).Select(o => o.Event.Title));
        Assert.Equal(["over", "next"], Agenda.Between(events, Day.AddDays(1), Day.AddDays(2)).Select(o => o.Event.Title));
        var late = Agenda.Between(events, Day, Day.AddDays(1))[1];
        Assert.True(late.IsOn(Day) && !late.IsOn(Day.AddDays(1)));
    }

    [Fact]
    public void Counts_what_is_left_of_today()
    {
        CalendarEvent[] events = [At("over", 8, 9), At("on now", 9, 11), At("later", 14, 15), At("moment", 16, 16), At("tomorrow", 33, 34), At("all day", 0, 24) with { Kind = EventKind.AllDay }, At("since yesterday", -2, 1)];
        Assert.Equal(3, Agenda.LeftToday(events, Day.AddHours(10)));
        Assert.Equal(0, Agenda.LeftToday(events, Day.AddHours(16.5)));
    }

    [Fact]
    public void Reminds_of_what_is_about_to_start()
    {
        CalendarEvent[] events = [At("going on", 9, 11), At("soon", 10.1, 11), At("on the dot", 10 + 1 / 6d, 11), At("later", 10.5, 11), At("asked", 10.1, 11) with { Unanswered = true }, At("all day", 0, 24) with { Kind = EventKind.AllDay }];
        IEnumerable<string> At10(int minutes) => Agenda.Upcoming(events, Day.AddHours(10), TimeSpan.FromMinutes(minutes)).Select(o => o.Event.Title);
        Assert.Equal(["soon", "on the dot"], At10(10));
        Assert.Equal(["soon", "on the dot", "later"], At10(30));
        Assert.Empty(At10(0));
        Assert.Equal(("In 10 minutes", "In 10 minutes", "In 1 minute"), (EventWords.Until(Day.AddMinutes(10), Day), EventWords.Until(Day.AddMinutes(10), Day.AddSeconds(19)), EventWords.Until(Day.AddSeconds(20), Day)));
    }

    [Fact]
    public void Search_has_what_is_coming_first_and_says_where_it_was_found()
    {
        CalendarEvent[] events =
        [
            At("Vendor visit", -48, -47, "Front office", "First line\nWe should all bring the printer list along"), At("Label printer swap", 72, 73), At("Label printer plan", 10, 11, "Maple room"),
            At("Printer budget", -72, -71), At("Blueprint", 12, 13), At("Review", 30, 31, guests: new Guest("Paula Printer", false, ""))
        ];
        Assert.Equal(["Label printer plan", "Review", "Label printer swap", "Vendor visit", "Printer budget"], Agenda.Search(events, " PRINT ", Day.AddHours(10.5)).Select(o => o.Event.Title));
        Assert.Equal("Maple room", Agenda.Where(events[2], "printer"));
        Assert.Equal("With Paula Printer", Agenda.Where(events[5], "printer"));
        var where = Agenda.Where(events[0], "printer");
        Assert.True(where.StartsWith("Notes: ...") && where.EndsWith("printer list along"), where);
        Assert.Empty(Agenda.Search(events, " - ", Day));
    }

    [Fact]
    public void Overlapping_events_share_the_width()
    {
        CalendarEvent[] events = [At("a", 13, 14.5), At("b", 14, 15), At("c", 14.5, 15.5), At("alone", 16, 17), At("short", 18, 18), At("after", 18.25, 19)];
        var placed = Agenda.SideBySide(Agenda.Between(events, Day, Day.AddDays(1)), TimeSpan.FromMinutes(30)).Select(p => (p.Event.Event.Title, p.Column, p.Columns));
        Assert.Equal([("a", 0, 2), ("b", 1, 2), ("c", 0, 2), ("alone", 0, 1), ("short", 0, 2), ("after", 1, 2)], placed);
    }

    [Theory]
    [InlineData("9", 9, 0)] [InlineData("9:30", 9, 30)] [InlineData("930", 9, 30)] [InlineData("2 pm", 14, 0)] [InlineData("2", 14, 0)] [InlineData("14:15", 14, 15)]
    [InlineData("12 am", 0, 0)] [InlineData("12p", 12, 0)] [InlineData("10:00 AM", 10, 0)] [InlineData("6 a.m.", 6, 0)] [InlineData("06:00", 6, 0)] [InlineData("0", 0, 0)]
    public void Reads_times_as_people_type_them(string typed, int hour, int minute) => Assert.Equal(new TimeSpan(hour, minute, 0), Agenda.Time(typed));

    [Theory]
    [InlineData("")] [InlineData("noon")] [InlineData("25")] [InlineData("9:75")] [InlineData("13 pm")] [InlineData("1:2:3")] [InlineData("am")] [InlineData("9:3")]
    public void Refuses_what_is_not_a_time(string typed) => Assert.Null(Agenda.Time(typed));

    // ---- in words

    [Fact]
    public void Says_days_and_times_the_short_way()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new("en-US");
            string Hours(double from, double to) => EventWords.Hours(Day.AddHours(from), Day.AddHours(to));
            Assert.Equal(("10 - 11:30 AM", "11 AM - 1 PM", "9:15 AM", "11 PM - 12 AM"), (Hours(10, 11.5), Hours(11, 13), Hours(9.25, 9.25), Hours(23, 24)));
            Assert.Equal(("January 11 - 15, 2027", "Jan 29 - Feb 2, 2027", "Dec 28, 2026 - Jan 1, 2027", "Jan 11 - 15"),
                (EventWords.Range(Day.AddDays(-2), Day.AddDays(2)), EventWords.Range(new(2027, 1, 29), new(2027, 2, 2)), EventWords.Range(new(2026, 12, 28), new(2027, 1, 1)), EventWords.Range(Day.AddDays(-2), Day.AddDays(2), true)));
            Assert.Equal("11 PM - 12 AM", EventWords.Hours(new Occurrence(At("a", 23, 24), Day.AddHours(23), Day.AddHours(24))));
            Assert.Equal("All day", EventWords.Hours(new Occurrence(At("a", 0, 24) with { Kind = EventKind.AllDay }, Day, Day.AddDays(1))));
            System.Globalization.CultureInfo.CurrentCulture = new("de-DE");
            Assert.Equal("10:00 - 13:30", Hours(10, 13.5));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public async Task Says_when_a_new_event_may_have_been_saved()
    {
        _domino.Before = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.Contains("calendar") ? throw new TaskCanceledException() : null;
        var problem = await Assert.ThrowsAsync<DominoException>(() => _sync.SaveEventAsync(null, Draft(), Ct));
        Assert.True(problem.MayBeDone);
        Assert.Contains("may have been saved", problem.Message);
        _domino.Before = r => throw new HttpRequestException(HttpRequestError.ConnectionError);
        Assert.False((await Assert.ThrowsAsync<DominoException>(() => _sync.SaveEventAsync(null, Draft(), Ct))).MayBeDone);
    }

    [Fact]
    public async Task Knows_when_the_calendar_is_refused()
    {
        _domino.RefusesCalendar = true;
        await _sync.SyncOnceAsync(Ct);
        Assert.True(_sync is { CalendarRefused: true, CalendarRead: false });
        _domino.RefusesCalendar = false;
        _sync.Refresh();
        await _sync.SyncOnceAsync(Ct);
        Assert.True(_sync is { CalendarRefused: false, CalendarRead: true });
    }
}
