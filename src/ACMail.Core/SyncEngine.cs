using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace ACMail.Core;

public enum SyncState { Working, UpToDate, Offline, NeedsSignIn }

public sealed record SyncStatus(SyncState State, string Text);

/// <summary>
/// Keeps the local copy current while going easy on the server. Every 30 seconds, or as chosen, it asks for
/// the newest 50 rows of the inbox. Every 10 minutes it asks for the folders and what is unread in
/// them, and once an hour it compares the whole inbox. It downloads the text of recent mail only;
/// older mail, sent mail and what is in folders are fetched when someone opens them.
/// </summary>
public sealed class SyncEngine(DominoClient domino, MailStore store, Action<string> log)
{
    private const int NewestCount = 50, WholeInboxCount = 10_000, RecentBodies = 200, BodiesAtOnce = 3, BodyBatch = 30;
    private const string SafeToDownload = "downloading keeps mail unread", FolderList = "folders", InboxId = "inbox id", SortedSince = "sorted since";
    internal const string DirectoryAsked = "directory asked", RelatedDomains = "related domains";
    private static readonly TimeSpan CompareEvery = TimeSpan.FromHours(1), FoldersEvery = TimeSpan.FromMinutes(10), DirectoryEvery = TimeSpan.FromDays(1);

    private readonly SemaphoreSlim _askedFor = new(0);
    private TimeSpan _checkEvery = TimeSpan.FromSeconds(30);

    /// <summary>The time between checks for new mail. A change also checks right away.</summary>
    public TimeSpan CheckEvery
    {
        get => _checkEvery;
        set { if (value == _checkEvery) return; _checkEvery = value; if (_askedFor.CurrentCount == 0) _askedFor.Release(); }
    }

    private DateTime _lastCompare = DateTime.MinValue, _lastFolders = DateTime.MinValue;

    /// <summary>What puts new mail in folders, by the id of the folder.</summary>
    public IReadOnlyDictionary<string, FolderRules> Rules { get; set; } = new Dictionary<string, FolderRules>();

    // Counts the person's own changes. A list that was asked for before a change, or during
    // one, is out of date by the time it arrives and would undo the change on screen.
    private int _changes, _changing;

    public event Action<SyncStatus>? StatusChanged;
    public event Action? MailChanged;
    public event Action? CalendarChanged;
    /// <summary>All the mail asked for is in the folder: the messages, and which of them were marked read on the way.</summary>
    public event Action<Folder, IReadOnlyList<string>, IReadOnlyList<string>>? Moved;
    /// <summary>Unread mail that wasn't there at the last check.</summary>
    public event Action<IReadOnlyList<MailEntry>>? MailArrived;

    private bool _moreToMove;
    private int _toMove;
    private readonly List<string> _moved = [], _movedRead = [];

    /// <summary>Moves inbox mail to a folder in the background. It goes on after a restart, or when Domino is back.</summary>
    public void MoveLater(IReadOnlyList<string> unids, Folder to, bool markRead)
    {
        store.SetToMove(unids, to, markRead);
        if (_askedFor.CurrentCount == 0) _askedFor.Release();
    }

    /// <summary>One request's worth. True when there is more.</summary>
    private async Task<bool> MoveSomeAsync(CancellationToken ct)
    {
        var waiting = store.ToMove();
        if (waiting.Count == 0) { _toMove = 0; return false; }
        _toMove = Math.Max(_toMove, _moved.Count + waiting.Count);
        if (_toMove > DominoClient.MostAtOnce) Report(SyncState.Working, $"Moving {_moved.Count:N0} of {_toMove:N0}");
        var folder = Folders(store).FirstOrDefault(f => f.Id == waiting[0].Folder);
        // The folder is gone, so there is nowhere to move it to.
        if (folder == null) { store.ForgetToMove(new Folder(waiting[0].Folder, "")); return waiting.Any(w => w.Folder != waiting[0].Folder); }

        var some = waiting.Where(w => w.Folder == folder.Id).Take(DominoClient.MostAtOnce).ToList();
        try { await MoveAsync(some); }
        catch (DominoException e) when (e.Problem is DominoProblem.Refused or DominoProblem.NotDomino)
        {
            // One message Domino won't move must not hold up the rest, nor be tried for ever.
            var refused = 0;
            foreach (var one in some)
                try { await MoveAsync([one]); }
                catch (DominoException again) when (again.Problem is DominoProblem.Refused or DominoProblem.NotDomino) { refused++; store.ForgetToMove([one.Unid]); }
            log($"moving: {refused} of {some.Count} refused");
        }
        var left = store.ToMove();
        if (left.Any(w => w.Folder == folder.Id)) return true;
        log($"moved {_moved.Count} messages");
        if (_moved.Count > 0) Moved?.Invoke(folder, [.. _moved], [.. _movedRead]);
        _moved.Clear();
        _movedRead.Clear();
        _toMove = 0;
        return left.Count > 0;

        async Task MoveAsync(List<(string Unid, string Folder, bool MarkRead, bool Unread)> these)
        {
            var (unids, unread) = (these.Select(w => w.Unid).ToList(), these.Where(w => w.MarkRead && w.Unread).Select(w => w.Unid).ToList());
            if (unread.Count > 0) await SetUnreadAsync(unread, false, ct);
            _movedRead.AddRange(unread);
            await this.MoveAsync(unids, Folder.Inbox, folder, ct);
            store.ForgetToMove(unids);
            _moved.AddRange(unids);
        }
    }

    // ---- the calendar

    private const int EventsAtOnce = 60;
    private static readonly TimeSpan SearchEvery = TimeSpan.FromMinutes(5), JustPast = TimeSpan.FromDays(31), Soon = TimeSpan.FromDays(183), WholeWay = TimeSpan.FromDays(365 * 20), InvitedSince = TimeSpan.FromDays(183), Edge = TimeSpan.FromDays(2);
    /// <summary>A change can take some minutes to show in Domino's own list. Until then, what is here counts.</summary>
    private static readonly TimeSpan ListLags = TimeSpan.FromMinutes(10);

    private const int TrashLooked = 200;
    private DateTime _lastSearch = DateTime.MinValue, _lastWholeCalendar = DateTime.MinValue;
    private bool _inboxChanged;
    private string _lastListed = "";
    private EventParser.Notices? _notices;
    private volatile bool _watched;
    private bool _moreEvents;
    /// <summary>Domino doesn't give out this person's calendar.</summary>
    public bool CalendarRefused { get; private set; }
    /// <summary>The whole calendar has been read since ACMail started.</summary>
    public bool CalendarRead { get; private set; }
    private int _eventsRead;
    private readonly Queue<ListedEvent> _toRead = [];
    /// <summary>When the person last changed or deleted an event here.</summary>
    private readonly ConcurrentDictionary<string, DateTime> _ownEvents = [], _deletedHere = [];

    private static bool IsRecent(ConcurrentDictionary<string, DateTime> changes, string unid) => changes.TryGetValue(unid, out var at) && DateTime.UtcNow - at < ListLags;

    /// <summary>The person is looking at the calendar, so all of it is asked for at every check, and right away.</summary>
    public bool CalendarWatched
    {
        set
        {
            if (value == _watched) return;
            _watched = value;
            if (value && _askedFor.CurrentCount == 0) _askedFor.Release();
        }
    }

    /// <summary>
    /// With every check for mail, asks what is on the calendar from last month to half a year ahead, and once an hour
    /// for all of it. Domino's list doesn't have the right times, so each event that is new or changed is read on its own.
    /// True when there are more to read.
    /// </summary>
    private async Task<bool> FetchCalendarAsync(CancellationToken ct)
    {
        // What is left of a long calendar comes first.
        if (_toRead.Count == 0)
        {
            var (whole, now) = (DateTime.UtcNow - _lastWholeCalendar > CompareEvery, DateTimeOffset.UtcNow);
            var (from, to) = whole ? (now - WholeWay, now + WholeWay) : (now - JustPast, now + Soon);
            var listed = await domino.CalendarAsync(from, to, ct);
            var signature = string.Join('\n', listed.Select(e => e.Unid + e.Stamp).Order());
            // A search is more work for Domino, so it is for when something may have changed. Invitations come with the mail.
            if (whole || _watched || _inboxChanged || signature != _lastListed || DateTime.UtcNow - _lastSearch > SearchEvery)
            {
                (_inboxChanged, _lastSearch) = (false, DateTime.UtcNow);
                // Always as far back: a time that was called off before that would come back.
                _notices = await InvitationsAsync(now - InvitedSince, ct);
            }
            if (_notices is { } notices)
            {
                var own = listed.Select(e => e.Unid).ToHashSet();
                var extra = notices.Events.Where(e => !own.Contains(e.Unid)).ToList();
                if (whole) log($"calendar: {listed.Count} in Domino's list, {extra.Count(e => e.Unanswered)} invitations and {extra.Count(e => !e.Unanswered)} others besides, {(DateTimeOffset.UtcNow - now).TotalMilliseconds:0} ms");
                listed = [.. listed.Where(e => !notices.Gone.Contains(e.Unid)).Select(e => notices.Without.TryGetValue(e.Unid, out var times) ? e with { Without = times, Stamp = e.Stamp + "|" + string.Join(',', times) } : e), .. extra];
            }
            _lastListed = signature;
            if (whole) _lastWholeCalendar = DateTime.UtcNow;
            var here = store.EventStamps();
            var there = listed.Select(e => e.Unid).ToHashSet();
            // Without an answer about the invitations, what is here of them stays.
            var gone = here.Where(e => !there.Contains(e.Key) && (whole || (e.Value.Starts > from + Edge && e.Value.Starts < to - Edge)) && (_notices != null || !e.Value.Stamp.StartsWith(FromSearch, StringComparison.Ordinal))).Select(e => e.Key).ToList();
            // One that was made here a moment ago may only not be listed yet. Or it was deleted in Notes since.
            foreach (var unid in gone.Where(u => IsRecent(_ownEvents, u)).ToList()) if (await domino.HasEventAsync(unid, ct)) gone.Remove(unid);
            store.RemoveEvents(gone);
            // In case a change doesn't show in the list, what is on now is read again once an hour.
            foreach (var e in listed.Where(e => !IsRecent(_deletedHere, e.Unid) && (!here.TryGetValue(e.Unid, out var known) || known.Stamp != e.Stamp || (whole && known.Starts > now - JustPast && known.Starts < now + Soon)))) _toRead.Enqueue(e);
            if (gone.Count > 0) { log($"calendar: {gone.Count} gone"); CalendarChanged?.Invoke(); }
        }
        if (_toRead.Count == 0) { TellCalendar(true); return false; }

        Report(SyncState.Working, "Syncing...");
        var batch = new List<ListedEvent>();
        while (batch.Count < EventsAtOnce && _toRead.TryDequeue(out var next)) batch.Add(next);
        var began = DateTime.UtcNow;
        await Parallel.ForEachAsync(batch, new ParallelOptions { MaxDegreeOfParallelism = BodiesAtOnce, CancellationToken = ct }, async (e, token) =>
        {
            try
            {
                var read = await domino.EventAsync(e, token);
                // Asked last, since the person may have changed it while it was on its way.
                if ((_ownEvents.TryGetValue(e.Unid, out var own) && own >= began) || IsRecent(_deletedHere, e.Unid)) return;
                if (read != null) store.SaveEvent(read, e.Stamp); else store.RemoveEvents([e.Unid]);
                Interlocked.Increment(ref _eventsRead);
            }
            catch (DominoException problem) when (problem.IsGone) { store.RemoveEvents([e.Unid]); }
            catch (DominoException problem) when (problem.Problem is DominoProblem.Refused or DominoProblem.NotDomino) { log($"event not read: {problem.Problem}"); }
        });
        CalendarChanged?.Invoke();
        if (_toRead.Count > 0) return true;
        log($"calendar: {_eventsRead} events read");
        _eventsRead = 0;
        TellCalendar(true);
        return false;
    }

    private void TellCalendar(bool read)
    {
        if (CalendarRefused == !read && CalendarRead == (CalendarRead || read)) return;
        (CalendarRefused, CalendarRead) = (!read, CalendarRead || read);
        CalendarChanged?.Invoke();
    }

    /// <summary>At the start of the stamp of an event that isn't in Domino's own list.</summary>
    private const string FromSearch = "search|";

    /// <summary>Null when Domino doesn't let its documents be searched. The calendar goes on without them.</summary>
    private async Task<EventParser.Notices?> InvitationsAsync(DateTimeOffset since, CancellationToken ct)
    {
        try
        {
            var found = EventParser.FromSearch(await domino.CalendarDocumentsAsync(since, ct));
            // A search can still find what was deleted, as long as it is in the trash.
            var trash = (await domino.ListAsync(Folder.Trash, 0, TrashLooked, ct)).Select(m => m.Unid).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return found with { Events = found.Events.Where(e => !trash.Contains(e.Unid)).Select(e => e with { Stamp = FromSearch + e.Stamp }).ToList() };
        }
        catch (DominoException e) when (e.Problem is DominoProblem.Refused or DominoProblem.NotDomino) { log($"invitations not read: {e.Problem}"); return null; }
    }

    /// <summary>
    /// Saves an event of the person's own, and reads it back. Returns what Domino now has, which is what counts:
    /// a server that gets a time wrong gives no error.
    /// </summary>
    public async Task<CalendarEvent> SaveEventAsync(CalendarEvent? old, EventDraft draft, CancellationToken ct)
    {
        if (old is { CanEdit: false }) throw new InvalidOperationException("This event can't be changed here.");
        if (old != null) _ownEvents[old.Unid] = DateTime.UtcNow;
        string unid;
        try { unid = await domino.SaveEventAsync(old?.Unid, draft, ct); }
        catch (DominoException e) when (old == null && e.MayBeDone)
        {
            // Trying again could make a second one.
            Refresh();
            throw new DominoException(e.Problem, "Domino didn't answer, so this may have been saved. Check your calendar before you try again.") { MayBeDone = true };
        }
        catch (DominoException e) when (old != null && e.IsGone) { Forget(old.Unid); throw new DominoException(e.Problem, "This event was deleted somewhere else.") { IsGone = true }; }
        _ownEvents[unid] = DateTime.UtcNow;
        var saved = new CalendarEvent(unid, EventKind.Appointment, draft.Title, [new(draft.Start, draft.End)], draft.Place, draft.Notes, draft.Private, []);
        try { saved = await domino.EventAsync(new(unid, "", draft.Private, []), ct) ?? saved; }
        // It is saved, so this must not look like a failure and be tried again.
        catch (DominoException e) { log($"event not read back: {e.Problem}"); }
        store.SaveEvent(saved, "");
        CalendarChanged?.Invoke();
        return saved;
    }

    public async Task DeleteEventAsync(CalendarEvent e, CancellationToken ct)
    {
        if (!e.CanDelete) throw new InvalidOperationException("This event can't be deleted here.");
        try { await domino.DeleteEventAsync(e.Unid, ct); }
        // Deleted somewhere else already, which is what was wanted.
        catch (DominoException gone) when (gone.IsGone) { }
        Forget(e.Unid);
    }

    private void Forget(string unid)
    {
        _deletedHere[unid] = DateTime.UtcNow;
        store.RemoveEvents([unid]);
        CalendarChanged?.Invoke();
    }

    /// <summary>
    /// Answers an invitation, and looks whether Domino has the answer. The organizer is told, so an answer that
    /// may have been sent is never sent again without the person knowing.
    /// </summary>
    public async Task AnswerAsync(CalendarEvent invitation, string answer, CancellationToken ct)
    {
        if (!invitation.CanAnswer) throw new InvalidOperationException("There is nothing to answer.");
        try { await domino.AnswerAsync(invitation.Unid, answer, ct); }
        catch (DominoException e) when (e.MayBeDone)
        {
            Refresh();
            throw new DominoException(e.Problem, "Domino didn't confirm your answer, so it may have been sent. If the calendar still shows your old answer in a minute, answer again.") { MayBeDone = true };
        }
        catch (DominoException e) when (e.IsGone)
        {
            // Or the server has no way to answer this, which it says in the same way.
            if (await domino.InvitationAsync(invitation, ct) != null) throw new DominoException(e.Problem, "Domino can't take an answer to this one, so nothing was sent. Let the organizer know another way.");
            Forget(invitation.Unid);
            throw new DominoException(e.Problem, "This invitation was deleted somewhere else.") { IsGone = true };
        }
        _ownEvents[invitation.Unid] = DateTime.UtcNow;
        var now = await domino.InvitationAsync(invitation, ct);
        var kind = invitation.Moved ? "a new time" : invitation.Times.Count > 1 ? "a series" : "a meeting";
        log($"answered {kind}: {(invitation.Answer == "" ? "nothing yet" : invitation.Answer)} to {answer}, " + (now is { } state ? $"now {(state.Answered ? "answered" : "waiting")}, code {state.Code}, {(state.Event == null ? "not on the calendar" : "on the calendar")}" : "now gone"));
        // The first answer only has to be there. Another one has to be in place of it.
        var kept = now == null || (invitation.Unanswered ? now.Value.Answered : answer == "declined" ? now.Value.Event == null : now.Value.Event?.Answer == answer);
        if (!kept) { Refresh(); throw new DominoException(DominoProblem.Refused, "Domino took your answer but didn't keep it. Let the organizer know another way.") { MayBeDone = true }; }
        if (now is { Event: { } e2 } && answer != "declined") store.SaveEvent(e2, ""); else store.RemoveEvents([invitation.Unid]);
        CalendarChanged?.Invoke();
        // The invitation may have left the inbox.
        Refresh();
    }

    /// <summary>Checks the whole inbox and the folders right away, instead of at the next turn.</summary>
    public void Refresh()
    {
        _lastCompare = _lastFolders = _lastWholeCalendar = DateTime.MinValue;
        Report(SyncState.Working, "Syncing...");
        if (_askedFor.CurrentCount == 0) _askedFor.Release();
    }

    /// <summary>Runs until cancelled, or until Domino rejects the password.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SyncOnceAsync(ct);
                if (_moreToMove || _moreEvents) continue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (DominoException e)
            {
                log($"sync stopped: {e.Problem}");
                if (e.Problem == DominoProblem.WrongPassword) { Report(SyncState.NeedsSignIn, e.Message); return; }
                Report(SyncState.Offline, e.Message);
            }
            try { await _askedFor.WaitAsync(CheckEvery, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async Task SyncOnceAsync(CancellationToken ct)
    {
        var newest = await CheckNewestAsync(ct);
        if (DateTime.UtcNow - _lastFolders > FoldersEvery)
        {
            try { await FetchFoldersAsync(ct); }
            // The inbox matters more than these. They are asked for again later.
            catch (DominoException e) when (e.Problem is DominoProblem.Refused or DominoProblem.NotDomino) { log($"folders refused: {e.Problem}"); }
            MailChanged?.Invoke();
        }

        if (DateTime.UtcNow - _lastCompare > CompareEvery)
        {
            Report(SyncState.Working, "Syncing...");
            var timer = Stopwatch.StartNew();
            var before = Volatile.Read(ref _changes);
            var inbox = await WholeInboxAsync(ct);
            if (IsCurrent(before))
            {
                var changed = store.Replace(Folder.Inbox, inbox);
                _lastCompare = DateTime.UtcNow;
                // Rules are for new mail. What is here the first time isn't.
                if (store.Fact(SortedSince) == null)
                {
                    store.SetSorted(inbox.Select(m => m.Unid).ToList());
                    // By the clock, since a message can be dated in the future. A day early is safe: what is here is marked.
                    store.SetFact(SortedSince, DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds().ToString());
                }
                await SortAsync(ct);
                _inboxChanged |= changed;
                if (changed) MailChanged?.Invoke();
            }
            try { await FetchListAsync(Folder.Drafts, 0, NewestCount, ct); }
            catch (DominoException e) when (e.Problem is DominoProblem.Refused or DominoProblem.NotDomino) { log($"drafts refused: {e.Problem}"); }
            await FetchDirectoryAsync(ct);
            MailChanged?.Invoke();
            log($"whole inbox: {inbox.Count} messages, {inbox.Count(m => m.Unread)} unread, {timer.ElapsedMilliseconds} ms");
        }

        // Part of a big move at a time, with a look for new mail in between.
        _moreToMove = await MoveSomeAsync(ct);
        if (_moreToMove) return;

        // The same goes for the first copy of a long calendar.
        try { _moreEvents = await FetchCalendarAsync(ct); }
        catch (DominoException e) when (e.Problem is DominoProblem.Refused or DominoProblem.NotDomino) { _moreEvents = false; log($"calendar refused: {e.Problem}"); TellCalendar(false); }
        if (_moreEvents) return;

        var safe = await CheckDownloadingKeepsUnreadAsync(newest, ct);
        await DownloadBodiesAsync(safe, ct);
        Report(SyncState.UpToDate, "Up to date");
    }

    private async Task<IReadOnlyList<MailEntry>> CheckNewestAsync(CancellationToken ct)
    {
        var before = Volatile.Read(ref _changes);
        var newest = await domino.ListAsync(Folder.Inbox, 0, NewestCount, ct);
        if (!IsCurrent(before)) return newest;
        var arrived = store.Arrivals(Folder.Inbox, newest);
        var changed = store.ReplaceNewest(Folder.Inbox, newest);
        _inboxChanged |= changed;
        // Before anyone sees it, so that mail doesn't show up in the inbox only to leave it.
        var read = await SortAsync(ct);
        if (changed) MailChanged?.Invoke();
        arrived = arrived.Where(m => !read.Contains(m.Unid)).ToList();
        if (arrived.Count > 0) MailArrived?.Invoke(arrived);
        return newest;
    }

    /// <summary>
    /// Moves new mail to the first folder whose rules match it. Every message gets one look, so one that
    /// the person moves back stays. Returns what was marked read on the way, which needs no alert.
    /// </summary>
    private async Task<IReadOnlySet<string>> SortAsync(CancellationToken ct)
    {
        var read = new HashSet<string>();
        if (!long.TryParse(store.Fact(SortedSince), out var since) || store.Unsorted(DateTimeOffset.FromUnixTimeMilliseconds(since)) is not { Count: > 0 } fresh) return read;
        var folders = Folders(store).Where(f => Rules.ContainsKey(f.Id)).Select(f => (Folder: f, Rules: Rules[f.Id])).ToList();
        try
        {
            if (folders.Count > 0)
            {
                // Only what the list can't answer is downloaded, and only when that keeps mail unread.
                var unsure = store.ForRules(fresh).Where(m => !m.IsWhole && folders.Select(f => f.Rules.Matches(m)).FirstOrDefault(a => a != false) == null && folders.Any(f => f.Rules.Matches(m) == null)).ToList();
                if (store.Fact(SafeToDownload) == "yes")
                    await Parallel.ForEachAsync(unsure, new ParallelOptions { MaxDegreeOfParallelism = BodiesAtOnce, CancellationToken = ct }, async (m, token) =>
                    {
                        try { store.SaveContent(m.Unid, await domino.MessageAsync(m.Unid, token)); }
                        catch (DominoException e) when (e.Problem is DominoProblem.Refused or DominoProblem.NotDomino) { store.BodyFailed(m.Unid); }
                    });
                foreach (var group in store.ForRules(fresh).Select(m => (Mail: m, To: folders.FirstOrDefault(f => f.Rules.Matches(m) == true))).Where(m => m.To.Folder != null).GroupBy(m => m.To))
                {
                    var unread = group.Where(m => m.Mail.Unread).Select(m => m.Mail.Unid).ToList();
                    if (group.Key.Rules.MarkRead && unread.Count > 0)
                    {
                        await SetUnreadAsync(unread, false, ct);
                        read.UnionWith(unread);
                    }
                    await MoveAsync(group.Select(m => m.Mail.Unid).ToList(), Folder.Inbox, group.Key.Folder, ct);
                    log($"rules moved {group.Count()} messages");
                }
            }
            store.SetSorted(fresh);
        }
        // Tried again at the next check, since none of these are marked as sorted.
        catch (DominoException e) when (e.Problem != DominoProblem.WrongPassword) { log($"rules stopped: {e.Problem}"); }
        return read;
    }

    /// <summary>The person's own folders, as of the last full check.</summary>
    public static IReadOnlyList<Folder> Folders(MailStore store) => store.Fact(FolderList) is { } saved ? JsonSerializer.Deserialize<List<Folder>>(saved)! : [];

    /// <summary>The mail domains of the company and related ones, as of the last look at the directory.</summary>
    public static IReadOnlyList<string> Related(MailStore store) => store.Fact(RelatedDomains)?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];

    /// <summary>Once a day. When it is refused, the people from mail on this computer are suggested instead.</summary>
    private async Task FetchDirectoryAsync(CancellationToken ct)
    {
        if (store.Fact(RelatedDomains) != null && long.TryParse(store.Fact(DirectoryAsked), out var asked) && DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(asked) < DirectoryEvery) return;
        AddressBook? book;
        // Mail matters more. This is tried again at the next full check.
        try { book = await domino.PeopleAsync(ct); }
        catch (DominoException e) { log($"directory: {e.Problem}"); return; }
        if (book is { Listed.Count: > 0 }) store.SaveDirectory(book);
        if (book != null || store.Fact(RelatedDomains) == null) store.SetFact(RelatedDomains, string.Join(' ', book?.Related ?? []));
        store.SetFact(DirectoryAsked, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
        log(book == null ? "directory: not available" : $"directory: {book.Listed.Count} people and groups, {book.FromGroups.Count} more from groups, {book.FromGroups.Count(p => !p.Name.Contains('@'))} of them with a name, {book.Related.Count} domains");
    }

    private async Task FetchFoldersAsync(CancellationToken ct)
    {
        var before = Volatile.Read(ref _changes);
        var (inboxId, own, unread) = await domino.FoldersAsync(ct);
        // Asked again at the next check, since this list may be from before a folder was renamed or deleted.
        if (!IsCurrent(before)) { _lastFolders = DateTime.MinValue; return; }
        _lastFolders = DateTime.UtcNow;
        store.SaveUnreadIn(unread.Where(u => own.Any(f => f.Id == u.Key)).ToDictionary());
        store.SetFact(InboxId, inboxId);
        SaveFolders(own);
    }

    /// <summary>Why a folder can't have this name, or null when it can.</summary>
    public static string? FolderNameProblem(string name, IEnumerable<Folder> own) =>
        name == "" ? "Give the folder a name."
        // Domino reads these as a folder inside another, a second name, and a hidden folder.
        : name.Contains('\\') || name.Contains('|') || name[0] == '(' ? "A folder name can't have \\ or | in it, or start with (."
        : own.Concat([Folder.Inbox, MailStore.Flagged, Folder.Drafts, Folder.Sent, Folder.Trash]).FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } taken ? $"You already have a folder called {taken.Name}."
        : null;

    /// <summary>Makes a folder on Domino. Null when it was made but Domino hasn't listed it yet.</summary>
    public async Task<Folder?> CreateFolderAsync(string name, CancellationToken ct)
    {
        await domino.CreateFolderAsync(name, ct);
        return await ListedAsync(name, ct);
    }

    /// <summary>Renames a folder on Domino, and returns it as Domino now lists it.</summary>
    public async Task<Folder> RenameFolderAsync(Folder folder, string name, CancellationToken ct)
    {
        var renamed = folder with { Name = name };
        await WhileChangingAsync(async () =>
        {
            await domino.RenameFolderAsync(folder, name, ct);
            SaveFolders(Folders(store).Select(f => f.Id == folder.Id ? renamed : f));
        });
        var listed = await ListedAsync(name, ct) ?? renamed;
        if (listed.Id != folder.Id) store.RedirectToMove(folder, listed);
        return listed;
    }

    /// <summary>
    /// Moves everything in a folder to the inbox, and then deletes the folder. Domino's list is what counts,
    /// since this computer may hold only part of it. The folder stays if any of its mail can't be moved.
    /// </summary>
    public async Task DeleteFolderAsync(Folder folder, CancellationToken ct)
    {
        var inbox = store.Fact(InboxId);
        if (string.IsNullOrEmpty(inbox)) throw new DominoException(DominoProblem.Refused, "ACMail doesn't know your inbox yet. Try again in a minute.");
        if (await domino.HasFoldersInsideAsync(folder, ct)) throw new DominoException(DominoProblem.Refused, "It has other folders inside it. Delete those first.");
        store.ForgetToMove(folder);
        try
        {
            await WhileChangingAsync(async () =>
            {
                HashSet<string> moved = [];
                while (await domino.ListAsync(folder, 0, WholeInboxCount, ct) is { Count: > 0 } mail)
                {
                    if (mail.Any(m => moved.Contains(m.Unid))) throw new DominoException(DominoProblem.Refused, "Some of its mail could not be moved to your inbox.");
                    foreach (var part in mail.Chunk(DominoClient.MostAtOnce))
                    {
                        var unids = part.Select(m => m.Unid).ToList();
                        await domino.MoveAsync(unids, inbox, ct);
                        store.Add(Folder.Inbox, part);
                        Here(unids, folder, Folder.Inbox);
                        moved.UnionWith(unids);
                    }
                }
                await domino.DeleteFolderAsync(folder, ct);
                store.Replace(folder, []);
                SaveFolders(Folders(store).Where(f => f.Id != folder.Id));
                log($"folder deleted, {moved.Count} messages moved to the inbox");
            });
        }
        finally { MailChanged?.Invoke(); }
    }

    private void SaveFolders(IEnumerable<Folder> own) => store.SetFact(FolderList, JsonSerializer.Serialize(own));

    /// <summary>The folder with this name, from a new list. Null when Domino hasn't listed it yet.</summary>
    private async Task<Folder?> ListedAsync(string name, CancellationToken ct)
    {
        try { await FetchFoldersAsync(ct); }
        catch (DominoException e)
        {
            // The change was made, so this must not look like a failure and be tried again. The next check lists it.
            log($"folders after a change: {e.Problem}");
            _lastFolders = DateTime.MinValue;
        }
        MailChanged?.Invoke();
        return Folders(store).FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Fetches part of a list that isn't kept current on its own. False when there is no older mail left in it.</summary>
    public async Task<bool> FetchListAsync(Folder folder, int skip, int count, CancellationToken ct)
    {
        var before = Volatile.Read(ref _changes);
        var page = await domino.ListAsync(folder, skip, count, ct);
        if (!IsCurrent(before)) return page.Count == count;
        if (skip > 0) store.Add(folder, page);
        else if (page.Count == count) store.ReplaceNewest(folder, page);
        else { store.Replace(folder, page); store.CountUnreadIn(folder); }
        return page.Count == count;
    }

    private async Task<IReadOnlyCollection<MailEntry>> WholeInboxAsync(CancellationToken ct)
    {
        var all = new Dictionary<string, MailEntry>();
        while (true)
        {
            var page = await domino.ListAsync(Folder.Inbox, all.Count, WholeInboxCount, ct);
            var before = all.Count;
            foreach (var entry in page) all[entry.Unid] = entry;
            if (page.Count < WholeInboxCount || all.Count == before) return all.Values;
        }
    }

    /// <summary>
    /// If fetching a message marked it read on Domino, a background copy would wipe out every
    /// unread mark. So one unread message is fetched and checked before any others are.
    /// </summary>
    private async Task<bool> CheckDownloadingKeepsUnreadAsync(IReadOnlyList<MailEntry> newest, CancellationToken ct)
    {
        if (store.Fact(SafeToDownload) is { } known) return known == "yes";
        if (newest.FirstOrDefault(m => m.Unread) is not { } one) return false;
        await domino.MessageAsync(one.Unid, ct);
        var after = (await domino.ListAsync(Folder.Inbox, 0, NewestCount, ct)).FirstOrDefault(m => m.Unid == one.Unid);
        if (after == null) return false;
        store.SetFact(SafeToDownload, after.Unread ? "yes" : "no");
        log($"downloading keeps mail unread: {after.Unread}");
        return after.Unread;
    }

    private async Task DownloadBodiesAsync(bool includeUnread, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        int done = 0, failed = 0;
        while (store.WithoutBody(RecentBodies, BodyBatch, includeUnread) is { Count: > 0 } batch)
        {
            Report(SyncState.Working, "Syncing...");
            await Parallel.ForEachAsync(batch, new ParallelOptions { MaxDegreeOfParallelism = BodiesAtOnce, CancellationToken = ct }, async (unid, token) =>
            {
                try
                {
                    store.SaveContent(unid, await domino.MessageAsync(unid, token));
                    Interlocked.Increment(ref done);
                }
                catch (DominoException e) when (e.Problem is DominoProblem.Refused or DominoProblem.NotDomino)
                {
                    store.BodyFailed(unid);
                    Interlocked.Increment(ref failed);
                }
            });
            MailChanged?.Invoke();
            // New mail comes first, even during a long first copy.
            if (timer.Elapsed <= CheckEvery) continue;
            log($"messages: {done} copied, {failed} failed, {timer.ElapsedMilliseconds} ms");
            await CheckNewestAsync(ct);
            timer.Restart();
        }
        if (done + failed > 0) log($"messages: {done} copied, {failed} failed, finished");
    }

    public Task SetUnreadAsync(IReadOnlyList<string> unids, bool on, CancellationToken ct) =>
        ChangeAsync(unids, some => store.SetUnread(some, on), some => domino.SetUnreadAsync(some, on, ct), some => store.SetUnread(some, !on));

    public Task SetFlaggedAsync(IReadOnlyList<string> unids, bool on, CancellationToken ct) =>
        ChangeAsync(unids, some => store.SetFlagged(some, on), some => domino.SetFlaggedAsync(some, on, ct), some => store.SetFlagged(some, !on));

    public Task MoveAsync(IReadOnlyList<string> unids, Folder from, Folder to, CancellationToken ct)
    {
        var id = to == Folder.Inbox ? store.Fact(InboxId) : to.Id;
        if (string.IsNullOrEmpty(id)) throw new DominoException(DominoProblem.Refused, "ACMail doesn't know your inbox yet. Try again in a minute.");
        return ChangeAsync(unids, some => Here(some, from, to), some => domino.MoveAsync(some, id, ct), some => store.Move(some, to, from));
    }

    /// <summary>Mail that someone puts in the inbox isn't new, so rules leave it there. Not used to undo a change that failed.</summary>
    private void Here(IReadOnlyList<string> unids, Folder from, Folder to)
    {
        store.Move(unids, from, to);
        if (to == Folder.Inbox) store.SetSorted(unids);
    }

    public Task DeleteAsync(IReadOnlyList<string> unids, Folder from, CancellationToken ct) =>
        ChangeAsync(unids, some => store.Delete(some, from), some => domino.SetDeletedAsync(some, true, ct), some => store.Restore(some, from));

    public Task RestoreAsync(IReadOnlyList<string> unids, Folder to, CancellationToken ct) =>
        ChangeAsync(unids, some => Here(some, Folder.Trash, to), some => domino.SetDeletedAsync(some, false, ct), some => store.Delete(some, to));

    /// <summary>Takes messages out of the trash. Domino decides which list each goes back to, so the inbox is checked again.</summary>
    public async Task PutBackAsync(IReadOnlyList<string> unids, CancellationToken ct)
    {
        await RestoreAsync(unids, Folder.Inbox, ct);
        await FetchListAsync(Folder.Inbox, 0, Math.Max(NewestCount, unids.Count), ct);
        MailChanged?.Invoke();
    }

    /// <summary>
    /// Changes the local copy at once, then Domino, a part at a time. If Domino can't do it, the local
    /// copy is put back for the messages that Domino hasn't changed.
    /// </summary>
    private Task ChangeAsync(IReadOnlyList<string> unids, Action<IReadOnlyList<string>> here, Func<IReadOnlyList<string>, Task> there, Action<IReadOnlyList<string>> back) => WhileChangingAsync(async () =>
    {
        var done = 0;
        try
        {
            here(unids);
            MailChanged?.Invoke();
            foreach (var part in unids.Chunk(DominoClient.MostAtOnce))
            {
                await there(part);
                done += part.Length;
            }
        }
        catch
        {
            back(unids.Skip(done).ToList());
            MailChanged?.Invoke();
            throw;
        }
    });

    /// <summary>Lists that Domino sent from before or during a change are out of date, and are not kept.</summary>
    private async Task WhileChangingAsync(Func<Task> change)
    {
        Interlocked.Increment(ref _changing);
        Interlocked.Increment(ref _changes);
        try { await change(); }
        finally
        {
            Interlocked.Increment(ref _changes);
            Interlocked.Decrement(ref _changing);
        }
    }

    private bool IsCurrent(int before) => Volatile.Read(ref _changing) == 0 && Volatile.Read(ref _changes) == before;

    private void Report(SyncState state, string text) => StatusChanged?.Invoke(new SyncStatus(state, text));
}
