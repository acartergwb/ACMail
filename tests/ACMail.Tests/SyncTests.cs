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
}
