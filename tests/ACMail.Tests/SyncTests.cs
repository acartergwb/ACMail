using System.Net;
using System.Security.Cryptography;
using ACMail.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ACMail.Tests;

public sealed class SyncTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _folder = Directory.CreateTempSubdirectory("acmail-test-").FullName;
    private readonly FakeDomino _domino = new();
    private readonly MailStore _store;
    private readonly SyncEngine _sync;
    private readonly List<string> _log = [];

    public SyncTests()
    {
        for (var n = 1; n <= 120; n++) _domino.Inbox.Add(new(n) { Unread = n % 10 == 0 });
        _store = new MailStore(Path.Combine(_folder, "mail.db"), RandomNumberGenerator.GetBytes(32));
        _sync = Engine();
    }

    private SyncEngine Engine(string password = "right") => new(new DominoClient(FakeDomino.Address, "sam", password, _domino), _store, line => { lock (_log) _log.Add(line); });

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    [Fact]
    public async Task First_sync_lists_everything_and_copies_recent_text()
    {
        for (var n = 1; n <= 300; n++) _domino.Inbox.Add(new(-n));
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(420, _store.Count(Folder.Inbox));
        Assert.Empty(_store.WithoutBody(200, 10, true));
        // 200 copied, plus one message read twice to check that downloading keeps mail unread.
        Assert.Equal(201, _domino.MessageReads);
        Assert.Null(_store.Content((-300).ToString("X32")));
        Assert.Equal(12, _store.List(Folder.Inbox, 0, 200).Count(m => m.Unread));
        Assert.Equal("Body of message 7", _store.Content(7.ToString("X32"))!.Text);
    }

    [Fact]
    public async Task Later_syncs_fetch_only_what_is_new()
    {
        await _sync.SyncOnceAsync(Ct);
        var before = _domino.MessageReads;
        _domino.Inbox.Add(new(121));
        _domino.Inbox[119].Unread = false;
        var lists = _domino.Lists;
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(lists + 1, _domino.Lists);
        Assert.Equal(before + 1, _domino.MessageReads);
        Assert.Equal(121, _store.Count(Folder.Inbox));
        Assert.False(_store.List(Folder.Inbox, 1, 1)[0].Unread);
    }

    [Fact]
    public async Task Recent_mail_deleted_elsewhere_goes_at_the_next_check()
    {
        await _sync.SyncOnceAsync(Ct);
        _domino.Inbox.RemoveAt(115);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(119, _store.Count(Folder.Inbox));
    }

    [Fact]
    public async Task A_full_compare_drops_mail_that_left_the_inbox()
    {
        await _sync.SyncOnceAsync(Ct);
        _domino.Inbox.RemoveAt(0);
        await Engine().SyncOnceAsync(Ct);
        Assert.Equal(119, _store.Count(Folder.Inbox));
    }

    [Fact]
    public async Task Leaves_unread_mail_alone_when_downloading_would_mark_it_read()
    {
        _domino.ReadingMarksRead = true;
        await _sync.SyncOnceAsync(Ct);
        await _sync.SyncOnceAsync(Ct);
        // Only the one message used for the check lost its mark.
        Assert.Equal(11, _domino.Inbox.Count(m => m.Unread));
        Assert.Equal(11, _store.WithoutBody(200, 50, true).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Folders_and_sent_mail_are_fetched_only_when_asked_for(bool sortable)
    {
        _domino.SortsOtherLists = sortable;
        for (var n = 500; n < 530; n++) _domino.Projects.Add(new(n));
        await _sync.SyncOnceAsync(Ct);
        var projects = Assert.Single(SyncEngine.Folders(_store));
        Assert.Equal("Projects", projects.Name);
        Assert.Equal(0, _store.Count(projects));

        Assert.Equal(sortable, await _sync.FetchListAsync(projects, 0, 20, Ct));
        Assert.Equal(529.ToString("X32"), _store.List(projects, 0, 1)[0].Unid.PadLeft(32, '0'));
        await _sync.FetchListAsync(projects, 20, 20, Ct);
        Assert.Equal(30, _store.Count(projects));
        Assert.Equal(120, _store.Count(Folder.Inbox));

        await _sync.FetchListAsync(Folder.Sent, 0, 20, Ct);
        Assert.Equal("To Lee Park, Tom Weller", _store.List(Folder.Sent, 0, 1)[0].Sender);
    }

    [Fact]
    public async Task One_broken_message_does_not_stop_the_rest()
    {
        _domino.Broken.Add(5.ToString("X32"));
        await _sync.SyncOnceAsync(Ct);
        Assert.Null(_store.Content(5.ToString("X32")));
        Assert.NotNull(_store.Content(4.ToString("X32")));
    }

    [Fact]
    public async Task A_failed_list_never_removes_local_mail()
    {
        await _sync.SyncOnceAsync(Ct);
        foreach (var answer in new Func<HttpResponseMessage>[] { () => new(HttpStatusCode.InternalServerError), () => new(HttpStatusCode.OK) { Content = new StringContent("<html>") }, () => throw new HttpRequestException("down") })
        {
            _domino.Before = r => r.RequestUri!.AbsolutePath.EndsWith("/inbox") ? answer() : null;
            await Assert.ThrowsAsync<DominoException>(() => Engine().SyncOnceAsync(Ct));
        }
        Assert.Equal(120, _store.Count(Folder.Inbox));
    }

    [Fact]
    public async Task Stops_and_asks_when_the_password_is_rejected()
    {
        var statuses = new List<SyncStatus>();
        var engine = Engine("wrong");
        engine.StatusChanged += statuses.Add;
        await engine.RunAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(SyncState.NeedsSignIn, statuses.Single().State);
        Assert.Equal(1, _domino.SignIns);
    }

    [Fact]
    public async Task The_log_holds_no_mail_or_names()
    {
        await _sync.SyncOnceAsync(Ct);
        Assert.NotEmpty(_log);
        Assert.DoesNotContain(_log, l => l.Contains("Subject") || l.Contains("Dana") || l.Contains("company") || l.Contains("sam"));
    }

    private string Newest => _domino.Inbox.MaxBy(m => m.Date)!.Unid;

    [Fact]
    public async Task Delete_and_move_can_be_undone()
    {
        await _sync.SyncOnceAsync(Ct);
        var (unid, projects) = (Newest, SyncEngine.Folders(_store).Single());
        await _sync.DeleteAsync([unid], Folder.Inbox, Ct);
        Assert.Equal((119, 119, 1), (_store.Count(Folder.Inbox), _domino.Inbox.Count, _domino.Trash.Count));
        Assert.DoesNotContain(_store.Search("120", 0, 10), m => m.Unid == unid);
        await _sync.RestoreAsync([unid], Folder.Inbox, Ct);
        Assert.Equal((120, 120), (_store.Count(Folder.Inbox), _domino.Inbox.Count));
        Assert.NotNull(_store.Content(unid));

        await _sync.MoveAsync([unid], Folder.Inbox, projects, Ct);
        Assert.Equal((119, 1), (_store.Count(Folder.Inbox), _store.Count(projects)));
        Assert.Equal(unid, Assert.Single(_domino.Projects).Unid);
        await _sync.MoveAsync([unid], projects, Folder.Inbox, Ct);
        Assert.Equal((120, 0), (_store.Count(Folder.Inbox), _store.Count(projects)));
        Assert.Empty(_domino.Projects);
    }

    [Fact]
    public async Task A_change_domino_refuses_is_put_back()
    {
        await _sync.SyncOnceAsync(Ct);
        var unid = Newest;
        _domino.Broken.Add(unid);
        await Assert.ThrowsAsync<DominoException>(() => _sync.DeleteAsync([unid], Folder.Inbox, Ct));
        await Assert.ThrowsAsync<DominoException>(() => _sync.MoveAsync([unid], Folder.Inbox, SyncEngine.Folders(_store).Single(), Ct));
        await Assert.ThrowsAsync<DominoException>(() => _sync.SetFlaggedAsync([unid], true, Ct));
        var first = _store.List(Folder.Inbox, 0, 1)[0];
        Assert.Equal((unid, false), (first.Unid, first.Flagged));
    }

    [Fact]
    public async Task A_list_asked_for_before_a_delete_does_not_bring_the_message_back()
    {
        await _sync.SyncOnceAsync(Ct);
        var unid = Newest;
        _domino.AfterList = async () => { _domino.AfterList = () => Task.CompletedTask; await _sync.DeleteAsync([unid], Folder.Inbox, Ct); };
        await _sync.SyncOnceAsync(Ct);
        Assert.NotEqual(unid, _store.List(Folder.Inbox, 0, 1)[0].Unid);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(119, _store.Count(Folder.Inbox));
    }

    [Fact]
    public async Task Flags_set_here_or_in_notes_are_listed()
    {
        _domino.Inbox[3].Flagged = true;
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(_domino.Inbox[3].Unid, Assert.Single(_store.List(MailStore.Flagged, 0, 10)).Unid);
        await _sync.SetFlaggedAsync([Newest], true, Ct);
        Assert.Equal(2, _store.List(MailStore.Flagged, 0, 10).Count);
        Assert.Contains(_domino.Inbox, m => m.Unid == Newest && m.Flagged);
        await _sync.SetFlaggedAsync([Newest], false, Ct);
        Assert.Single(_store.List(MailStore.Flagged, 0, 10));
    }

    [Fact]
    public async Task The_inbox_syncs_even_when_drafts_are_refused()
    {
        _domino.RefusesDrafts = true;
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(120, _store.Count(Folder.Inbox));
        Assert.Empty(_store.WithoutBody(200, 10, true));
    }

    [Fact]
    public async Task Drafts_and_trash_are_listed_and_trash_can_be_put_back()
    {
        await _sync.SyncOnceAsync(Ct);
        var unid = Newest;
        await _sync.DeleteAsync([unid], Folder.Inbox, Ct);
        await _sync.FetchListAsync(Folder.Trash, 0, 200, Ct);
        var row = Assert.Single(_store.List(Folder.Trash, 0, 10));
        Assert.Equal((unid, "Subject 120", "Dana Ruiz", _domino.Trash[0].Date), (row.Unid, row.Subject, row.Sender, row.Date));
        await _sync.PutBackAsync([unid], Ct);
        Assert.Empty(_store.List(Folder.Trash, 0, 10));
        Assert.Equal(unid, _store.List(Folder.Inbox, 0, 1)[0].Unid);

        await new DominoClient(FakeDomino.Address, "sam", "right", _domino).CreateDraftAsync("sam@company.example", OutgoingMail.New("") with { Subject = "Plan" }, Ct);
        await _sync.FetchListAsync(Folder.Drafts, 0, 200, Ct);
        var draft = Assert.Single(_store.List(Folder.Drafts, 0, 10));
        Assert.Equal(("Plan", "To Lee Park", 2030), (draft.Subject, draft.Sender, draft.Date.Year));
    }

    [Fact]
    public async Task A_new_folder_is_listed_right_away()
    {
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal("N0", (await _sync.CreateFolderAsync("Printers", Ct))!.Id);
        Assert.Equal(["Projects", "Printers"], SyncEngine.Folders(_store).Select(f => f.Name));
    }

    [Fact]
    public async Task A_folder_is_renamed()
    {
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(new Folder("F1", "Printers"), await _sync.RenameFolderAsync(SyncEngine.Folders(_store).Single(), "Printers", Ct));
        Assert.Equal(["Printers"], SyncEngine.Folders(_store).Select(f => f.Name));
        _domino.RefusesFolders = true;
        await Assert.ThrowsAsync<DominoException>(() => _sync.RenameFolderAsync(SyncEngine.Folders(_store).Single(), "Scanners", Ct));
        Assert.Equal(["Printers"], SyncEngine.Folders(_store).Select(f => f.Name));
    }

    [Fact]
    public async Task Deleting_a_folder_moves_all_its_mail_to_the_inbox_first()
    {
        await _sync.SyncOnceAsync(Ct);
        // Only some of it has ever been seen on this computer.
        var moved = Fill(150);
        await _sync.FetchListAsync(SyncEngine.Folders(_store).Single(), 0, 20, Ct);
        await _sync.DeleteFolderAsync(SyncEngine.Folders(_store).Single(), Ct);
        Assert.Equal((0, 270, 270), (_domino.LeftBehind, _domino.Inbox.Count, _store.Count(Folder.Inbox)));
        Assert.All(moved, u => Assert.Equal([Folder.Inbox.Id], _store.FoldersOf(u)));
        Assert.Empty(SyncEngine.Folders(_store));
    }

    [Fact]
    public async Task A_folder_whose_mail_cannot_be_moved_is_kept()
    {
        await _sync.SyncOnceAsync(Ct);
        var mail = Fill(150);
        var asked = 0;
        _domino.Before = r => r.Method == HttpMethod.Patch && ++asked == 2 ? new(HttpStatusCode.InternalServerError) : null;
        await Assert.ThrowsAsync<DominoException>(() => _sync.DeleteFolderAsync(SyncEngine.Folders(_store).Single(), Ct));
        Assert.Null(_domino.LeftBehind);
        Assert.Equal((50, 220, 220), (_domino.Projects.Count, _domino.Inbox.Count, _store.Count(Folder.Inbox)));
        Assert.Single(SyncEngine.Folders(_store));
        Assert.Equal(150, mail.Count);
    }

    [Fact]
    public async Task A_folder_with_folders_inside_it_is_kept()
    {
        await _sync.SyncOnceAsync(Ct);
        _domino.NewFolders.Add("Projects\\Old");
        await Assert.ThrowsAsync<DominoException>(() => _sync.DeleteFolderAsync(SyncEngine.Folders(_store).Single(), Ct));
        Assert.Null(_domino.LeftBehind);
    }

    private List<string> Fill(int count)
    {
        var mail = Enumerable.Range(0, count).Select(i => new FakeDomino.Mail(0) { Unid = (500000 + i).ToString("X32") }).ToList();
        _domino.Projects.AddRange(mail);
        return mail.Select(m => m.Unid).ToList();
    }

    [Fact]
    public async Task A_refused_folder_is_an_error_and_changes_nothing()
    {
        await _sync.SyncOnceAsync(Ct);
        _domino.RefusesFolders = true;
        await Assert.ThrowsAsync<DominoException>(() => _sync.CreateFolderAsync("Printers", Ct));
        Assert.Equal(["Projects"], SyncEngine.Folders(_store).Select(f => f.Name));
    }

    [Fact]
    public async Task A_folder_made_just_before_domino_drops_out_is_not_reported_as_failed()
    {
        await _sync.SyncOnceAsync(Ct);
        _domino.Before = r => r.RequestUri!.AbsolutePath.EndsWith("/labels") ? new(HttpStatusCode.InternalServerError) : null;
        Assert.Null(await _sync.CreateFolderAsync("Printers", Ct));
        _domino.Before = _ => null;
        await _sync.SyncOnceAsync(Ct);
        Assert.Contains(SyncEngine.Folders(_store), f => f.Name == "Printers");
    }

    [Theory]
    [InlineData("Printers", true)]
    [InlineData("Vendors (old)", true)]
    [InlineData("", false)]
    [InlineData("projects", false)]
    [InlineData("INBOX", false)]
    [InlineData("a\\b", false)]
    [InlineData("a|b", false)]
    [InlineData("(hidden)", false)]
    public void Folder_names_are_checked(string name, bool good) =>
        Assert.Equal(good, SyncEngine.FolderNameProblem(name, [new Folder("F1", "Projects")]) == null);

    [Fact]
    public async Task Flags_are_counted_and_files_are_marked()
    {
        await _sync.SyncOnceAsync(Ct);
        await _sync.SetFlaggedAsync([5.ToString("X32")], true, Ct);
        await _sync.SetFlaggedAsync([6.ToString("X32")], true, Ct);
        await _sync.DeleteAsync([6.ToString("X32")], Folder.Inbox, Ct);
        Assert.Equal(1, _store.FlaggedCount());
        _store.SaveContent(7.ToString("X32"), _store.Content(7.ToString("X32"))! with { Attachments = ["a.pdf"] });
        Assert.Equal([7.ToString("X32")], _store.List(Folder.Inbox, 0, 200).Where(m => m.HasFiles).Select(m => m.Unid));
    }

    [Fact]
    public async Task People_come_from_the_directory_first_and_from_mail_after()
    {
        await _sync.SyncOnceAsync(Ct);
        _store.SaveContent(5.ToString("X32"), _store.Content(5.ToString("X32"))! with { FromAddress = "Dora Outside <dora@vendor.example>" });
        Assert.Equal(["Dana Ruiz", "Dora Outside"], _store.People("d", 8).Where(p => p.Name[0] == 'D').Select(p => p.Name));
        Assert.Equal("dana@company.example", Assert.Single(_store.People("ruiz", 8)).Address);
        Assert.Equal("Front Desk", Assert.Single(_store.People("kiosk", 8)).Name);
        Assert.Empty(_store.People("address", 8));
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(1, _domino.DirectoryReads);
    }

    [Fact]
    public async Task Mail_still_works_when_the_directory_is_refused()
    {
        _domino.RefusesDirectory = true;
        await _sync.SyncOnceAsync(Ct);
        Assert.Contains("directory: not available", _log);
        Assert.Equal(120, _store.Count(Folder.Inbox));
        Assert.Contains(_store.People("dana", 8), p => p.Address == "dana@company.example");
        _domino.Token = "token-2";
        await _sync.SyncOnceAsync(Ct);
    }

    [Fact]
    public async Task A_directory_that_never_answers_does_not_hold_up_mail()
    {
        _domino.Before = r => r.RequestUri!.AbsolutePath == "/api/v1/query" ? throw new HttpRequestException("down") : null;
        await _sync.SyncOnceAsync(Ct);
        Assert.Contains("directory: Unreachable", _log);
        Assert.Empty(_store.WithoutBody(200, 10, true));
    }

    [Fact]
    public async Task Only_new_unread_mail_is_announced_and_only_once()
    {
        var told = new List<string>();
        _sync.MailArrived += list => told.AddRange(list.Select(m => m.Subject));
        await _sync.SyncOnceAsync(Ct);
        Assert.Empty(told); // The first copy is old mail.
        _domino.Inbox.Add(new(200) { Unread = true });
        _domino.Inbox.Add(new(201));
        _domino.Inbox.Add(new(-50) { Unread = true }); // Old mail put back in the inbox.
        await _sync.SyncOnceAsync(Ct);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(["Subject 200"], told);
        Assert.Equal(1, _store.UnreadSince(Folder.Inbox, new FakeDomino.Mail(150).Date));
    }

    [Fact]
    public async Task A_fresh_copy_keeps_unsent_work_and_announces_nothing()
    {
        await _sync.SyncOnceAsync(Ct);
        _store.SaveDraft(new Draft(0, null, OutgoingMail.New("") with { Subject = "Precious" }, DateTimeOffset.UtcNow));
        var told = 0;
        _sync.MailArrived += _ => told++;
        _store.StartOver();
        Assert.Equal(0, _store.Count(Folder.Inbox));
        Assert.Empty(_store.Search("subject", 0, 10));
        _sync.Refresh();
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal((120, 0), (_store.Count(Folder.Inbox), told));
        Assert.Equal("Precious", Assert.Single(_store.Drafts()).Mail.Subject);
        Assert.NotEmpty(_store.Search("subject", 0, 10));
    }

    [Fact]
    public async Task A_changed_password_is_used_from_then_on()
    {
        var domino = new DominoClient(FakeDomino.Address, "sam", "old", _domino);
        await Assert.ThrowsAsync<DominoException>(() => domino.SignInAsync(Ct));
        domino.UsePassword("right");
        Assert.Equal("sam@company.example", await domino.SignInAsync(Ct));
    }

    [Fact]
    public async Task Groups_and_people_at_related_companies_are_suggested_but_private_addresses_are_not()
    {
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal("branches@company.example", Assert.Single(_store.People("all b", 8)).Address);
        Assert.Equal("Pat Moss", Assert.Single(_store.People("pmoss", 8)).Name);
        Assert.Equal("help@sisterco.example", Assert.Single(_store.People("help", 8)).Name);
        Assert.Empty(_store.People("private", 8));
        // The domains of private addresses are not among these.
        Assert.Equal(["company.example", "sisterco.example"], SyncEngine.Related(_store));
        Assert.Equal("dana@company.example", _store.AddressOf("dana q ruiz"));
        Assert.Null(_store.AddressOf("Everyone"));
        // Once real mail gives a name, it wins.
        _store.SaveContent(5.ToString("X32"), _store.Content(5.ToString("X32"))! with { FromAddress = "Pat J. Moss <pmoss@sisterco.example>" });
        _store.SaveDirectory(new([new("Dana Ruiz", "dana@company.example")], [new("Pat Moss", "pmoss@sisterco.example")]));
        Assert.Equal("Pat J. Moss", Assert.Single(_store.People("pmoss", 8)).Name);
    }

    [Fact]
    public async Task People_known_by_name_get_their_address_back()
    {
        await _sync.SyncOnceAsync(Ct);
        var content = _store.WithAddresses(_store.Content(5.ToString("X32"))! with { To = "\"All Branches\":;, \"Everyone\":;, lee@company.example", Cc = "\"Dana Q Ruiz\":;" });
        Assert.Equal(["All Branches|branches@company.example", "Everyone|", "|lee@company.example"], MessageParser.Names(content.To).Select(p => p.Name + "|" + p.Address));
        Assert.Equal("dana@company.example", Assert.Single(MessageParser.Names(content.Cc)).Address);
    }

    [Fact]
    public async Task Lists_can_be_filtered_and_sorted()
    {
        foreach (var m in _domino.Inbox) m.Unread = false;
        foreach (var n in new[] { 10, 20, 30 }) _domino.Inbox[n].Unread = true;
        await _sync.SyncOnceAsync(Ct);
        string[] Shown(MailFilter filter, string? keep = null) => _store.List(Folder.Inbox, 0, 200, filter, keep).Select(m => m.Unid).ToArray();
        string Id(int n) => _domino.Inbox[n].Unid;
        await _sync.SetFlaggedAsync([Id(30)], true, Ct);
        Assert.Equal(3, Shown(new(Unread: true)).Length);
        Assert.Equal([Id(30)], Shown(new(Unread: true, Flagged: true)));
        await _sync.SetUnreadAsync([Id(10)], false, Ct);
        Assert.Contains(Id(10), Shown(new(Unread: true), Id(10)));
        Assert.DoesNotContain(Id(10), Shown(new(Unread: true)));
        Assert.Equal(Shown(MailFilter.None).Reverse(), Shown(new(Sort: MailSort.Oldest)));
        var subjects = _store.List(Folder.Inbox, 0, 200, new(Sort: MailSort.Subject)).Select(m => m.Subject).ToList();
        Assert.Equal(subjects.Order(StringComparer.OrdinalIgnoreCase), subjects);
        Assert.Equal(2, _store.Search("subject", 0, 200, new(Unread: true)).Count);
    }

    [Fact]
    public void Files_are_known_from_the_list_until_the_message_is_downloaded()
    {
        MailEntry entry = new(new('A', 32), "One", "Dana", DateTimeOffset.UtcNow, "", false, true);
        _store.Replace(Folder.Inbox, [entry]);
        Assert.True(Assert.Single(_store.List(Folder.Inbox, 0, 9, new(Files: true))).HasFiles);
        _store.Add(Folder.Inbox, [entry with { HasFiles = null }]);
        Assert.Single(_store.List(Folder.Inbox, 0, 9, new(Files: true)));
        _store.SaveContent(entry.Unid, new("Dana", "", "", "", "", "x", []));
        Assert.Empty(_store.List(Folder.Inbox, 0, 9, new(Files: true)));
    }

    [Fact]
    public async Task Many_messages_are_changed_a_hundred_at_a_time()
    {
        await _sync.SyncOnceAsync(Ct);
        var all = _store.List(Folder.Inbox, 0, 500).Select(m => m.Unid).ToList();
        await _sync.SetFlaggedAsync(all, true, Ct);
        Assert.Equal([100, 20], _domino.Changes);
        Assert.Equal(120, _store.FlaggedCount());
        Assert.All(_domino.Inbox, m => Assert.True(m.Flagged));
        await _sync.DeleteAsync(all[..30], Folder.Inbox, Ct);
        Assert.Equal((90, 30), (_store.Count(Folder.Inbox), _domino.Trash.Count));
        await _sync.RestoreAsync(all[..30], Folder.Inbox, Ct);
        Assert.Equal((120, 0), (_store.Count(Folder.Inbox), _domino.Trash.Count));
    }

    [Fact]
    public async Task When_a_big_change_fails_partway_only_the_rest_is_put_back()
    {
        await _sync.SyncOnceAsync(Ct);
        var all = _store.List(Folder.Inbox, 0, 500).Select(m => m.Unid).ToList();
        var asked = 0;
        _domino.Before = r => r.Method == HttpMethod.Patch && ++asked == 2 ? new(System.Net.HttpStatusCode.InternalServerError) : null;
        await Assert.ThrowsAsync<DominoException>(() => _sync.SetFlaggedAsync(all, true, Ct));
        Assert.Equal(100, _store.FlaggedCount());
        Assert.Equal(100, _domino.Inbox.Count(m => m.Flagged));
    }

    // ---- rules

    private Folder Projects => SyncEngine.Folders(_store).First();
    private void Sort(string folder, bool read, params Rule[] rules) => _sync.Rules = new Dictionary<string, FolderRules>(_sync.Rules) { [folder] = new(false, read, rules) };
    private static Rule Says(string words) => new(RuleField.Text, false, [words]);
    private string Arrive(int number) { _domino.Inbox.Add(new(number) { Unread = true }); return number.ToString("X32"); }

    [Fact]
    public async Task Rules_move_new_mail_and_leave_what_was_there()
    {
        var told = new List<string>();
        _sync.MailArrived += mail => told.AddRange(mail.Select(m => m.Unid));
        await _sync.SyncOnceAsync(Ct);
        // This also matches messages 50 and 51, which were here first.
        Sort("F1", false, Says("message 5"));
        var (moved, stays) = (Arrive(500), Arrive(600));
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal([moved], _domino.Projects.Select(m => m.Unid));
        Assert.Equal(["F1"], _store.FoldersOf(moved));
        Assert.Equal(["inbox"], _store.FoldersOf(stays));
        Assert.True(_domino.Projects.Single().Unread);
        Assert.Equal([stays, moved], told.OrderDescending());
        Assert.Equal(1, _store.UnreadIn()["F1"]);
    }

    [Fact]
    public async Task Mail_a_rule_marks_read_is_not_announced()
    {
        var told = 0;
        _sync.MailArrived += _ => told++;
        await _sync.SyncOnceAsync(Ct);
        Sort("F1", true, Says("message 500"));
        Arrive(500);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal((false, 0, 0), (_domino.Projects.Single().Unread, told, _store.UnreadIn()["F1"]));
    }

    [Fact]
    public async Task Mail_moved_back_to_the_inbox_stays_there()
    {
        await _sync.SyncOnceAsync(Ct);
        Sort("F1", false, Says("message"));
        var unid = Arrive(500);
        await _sync.SyncOnceAsync(Ct);
        await _sync.MoveAsync([unid], Projects, Folder.Inbox, Ct);
        await _sync.SyncOnceAsync(Ct);
        _sync.Refresh();
        await _sync.SyncOnceAsync(Ct);
        Assert.Empty(_domino.Projects);
    }

    [Fact]
    public async Task Mail_from_a_folder_put_in_the_inbox_is_not_new()
    {
        _domino.Projects.Add(new(500));
        await _sync.SyncOnceAsync(Ct);
        await _sync.FetchListAsync(Projects, 0, 50, Ct);
        Sort("F1", false, Says("message"));
        await _sync.MoveAsync([500.ToString("X32")], Projects, Folder.Inbox, Ct);
        await _sync.SyncOnceAsync(Ct);
        Assert.Empty(_domino.Projects);
    }

    [Fact]
    public async Task Mail_that_came_while_closed_is_sorted_at_the_next_start()
    {
        await _sync.SyncOnceAsync(Ct);
        for (var n = 500; n < 570; n++) Arrive(n);
        var next = Engine();
        next.Rules = new Dictionary<string, FolderRules> { ["F1"] = new(false, false, [new(RuleField.Subject, false, ["Subject 5"])]) };
        await next.SyncOnceAsync(Ct);
        Assert.Equal((70, 120), (_domino.Projects.Count, _domino.Inbox.Count));
    }

    [Fact]
    public async Task A_rule_that_fails_is_tried_again()
    {
        await _sync.SyncOnceAsync(Ct);
        Sort("F1", false, Says("message 500"));
        Arrive(500);
        _domino.Before = r => r.Method == HttpMethod.Patch ? new(HttpStatusCode.InternalServerError) : null;
        await _sync.SyncOnceAsync(Ct);
        Assert.Empty(_domino.Projects);
        Assert.Equal(["inbox"], _store.FoldersOf(500.ToString("X32")));
        _domino.Before = _ => null;
        await _sync.SyncOnceAsync(Ct);
        Assert.Single(_domino.Projects);
    }

    [Fact]
    public async Task What_cannot_be_read_without_marking_it_read_stays()
    {
        _domino.ReadingMarksRead = true;
        await _sync.SyncOnceAsync(Ct);
        Sort("F1", false, new Rule(RuleField.Text, true, ["nowhere in it"]));
        Arrive(500);
        await _sync.SyncOnceAsync(Ct);
        Assert.Empty(_domino.Projects);
        Assert.True(_domino.Inbox.Single(m => m.Unid == 500.ToString("X32")).Unread);
    }

    [Fact]
    public async Task The_first_folder_that_matches_gets_the_mail()
    {
        _domino.NewFolders.Add("Printers");
        await _sync.SyncOnceAsync(Ct);
        Sort("N0", false, Says("message"));
        Sort("F1", false, Says("message"));
        var unid = Arrive(500);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(["F1"], _store.FoldersOf(unid));
    }

    [Fact]
    public async Task Rules_know_a_sender_by_name_only_when_nobody_shares_it()
    {
        await _sync.SyncOnceAsync(Ct);
        // The oldest message, which has not been downloaded, so all that is known is "Dana Ruiz".
        string? Known() => _store.ForRules([1.ToString("X32")]).Single().Address;
        _domino.RefusesDirectory = true;
        _store.StartOver();
        _store.Add(Folder.Inbox, [new(1.ToString("X32"), "Plan", "Pat Moss", DateTimeOffset.UtcNow, "", false)]);
        Assert.Equal("pmoss@sisterco.example", Known());
        _store.SaveDirectory(new([new("Pat Moss", "pat@company.example")], []));
        Assert.Null(Known());
    }

    [Fact]
    public async Task Unread_mail_in_folders_is_counted_and_kept_current()
    {
        for (var n = 500; n < 504; n++) _domino.Projects.Add(new(n) { Unread = n < 503 });
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(3, _store.UnreadIn()["F1"]);
        await _sync.FetchListAsync(Projects, 0, 50, Ct);
        var (read, unread) = (503.ToString("X32"), 500.ToString("X32"));
        await _sync.SetUnreadAsync([unread, read], true, Ct);
        Assert.Equal(4, _store.UnreadIn()["F1"]);
        await _sync.SetUnreadAsync([unread], false, Ct);
        await _sync.MoveAsync([read], Projects, Folder.Inbox, Ct);
        Assert.Equal(2, _store.UnreadIn()["F1"]);
        await _sync.MoveAsync([120.ToString("X32"), unread], Folder.Inbox, Projects, Ct);
        Assert.Equal(3, _store.UnreadIn()["F1"]);
        Assert.Equal(_domino.Projects.Count(m => m.Unread), _store.UnreadIn()["F1"]);
    }

    // ---- big moves

    private async Task<List<string>> Queue(int count, bool read = false)
    {
        await _sync.SyncOnceAsync(Ct);
        var unids = _store.List(Folder.Inbox, 0, 500).Take(count).Select(m => m.Unid).ToList();
        _sync.MoveLater(unids, Projects, read);
        return unids;
    }

    [Fact]
    public async Task A_big_move_goes_a_part_at_a_time_and_finds_new_mail_in_between()
    {
        for (var n = 200; n < 380; n++) _domino.Inbox.Add(new(n));
        List<string> said = [], arrived = [];
        (Folder Folder, int Count)? done = null;
        _sync.StatusChanged += s => said.Add(s.Text);
        _sync.MailArrived += m => arrived.AddRange(m.Select(x => x.Unid));
        _sync.Moved += (f, unids, _) => done = (f, unids.Count);
        await Queue(250);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal((100, null), (_domino.Projects.Count, done));
        var fresh = Arrive(900);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal((200, [fresh]), (_domino.Projects.Count, arrived.ToArray()), (a, b) => a.Item1 == b.Item1 && a.Item2.SequenceEqual(b.Item2));
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal((250, (Projects, 250)), (_domino.Projects.Count, done!.Value));
        Assert.Contains("Moving 100 of 250", said);
        Assert.Equal("Up to date", said[^1]);
        Assert.Equal(51, _store.Count(Folder.Inbox));
    }

    [Fact]
    public async Task A_big_move_goes_on_after_a_restart()
    {
        await Queue(120, read: true);
        await _sync.SyncOnceAsync(Ct);
        var next = Engine();
        await next.SyncOnceAsync(Ct);
        await next.SyncOnceAsync(Ct);
        Assert.Equal((120, 0), (_domino.Projects.Count, _domino.Projects.Count(m => m.Unread)));
        Assert.Empty(_store.ToMove());
    }

    [Fact]
    public async Task A_big_move_waits_while_domino_is_away()
    {
        await Queue(20);
        _domino.Before = r => r.Method == HttpMethod.Patch ? throw new HttpRequestException("away") : null;
        await Assert.ThrowsAsync<DominoException>(() => _sync.SyncOnceAsync(Ct));
        Assert.Equal((0, 20), (_domino.Projects.Count, _store.ToMove().Count));
        _domino.Before = _ => null;
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal(20, _domino.Projects.Count);
    }

    [Fact]
    public async Task A_message_domino_will_not_move_does_not_hold_up_the_rest()
    {
        var unids = await Queue(20);
        _domino.Broken.Add(unids[5]);
        await _sync.SyncOnceAsync(Ct);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal((19, 0), (_domino.Projects.Count, _store.ToMove().Count));
        Assert.Equal(["inbox"], _store.FoldersOf(unids[5]));
    }

    [Fact]
    public async Task What_left_the_inbox_or_lost_its_folder_is_not_moved()
    {
        var unids = await Queue(20);
        await _sync.DeleteAsync([unids[0]], Folder.Inbox, Ct);
        await _sync.SyncOnceAsync(Ct);
        Assert.Equal((19, 1), (_domino.Projects.Count, _domino.Trash.Count));
        _sync.MoveLater([_store.List(Folder.Inbox, 0, 1)[0].Unid], new Folder("gone", "Gone"), false);
        await _sync.SyncOnceAsync(Ct);
        Assert.Empty(_store.ToMove());
    }
}
