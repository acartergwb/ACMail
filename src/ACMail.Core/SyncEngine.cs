using System.Diagnostics;
using System.Text.Json;

namespace ACMail.Core;

public enum SyncState { Working, UpToDate, Offline, NeedsSignIn }

public sealed record SyncStatus(SyncState State, string Text);

/// <summary>
/// Keeps the local copy current while going easy on the server. Every 30 seconds it asks for
/// the newest 50 rows of the inbox. Once an hour it compares the whole list. It downloads the
/// text of recent mail only; older mail, sent mail and
/// folders are fetched when someone opens them. It only reads.
/// </summary>
public sealed class SyncEngine(DominoClient domino, MailStore store, Action<string> log)
{
    private const int NewestCount = 50, WholeInboxCount = 10_000, RecentBodies = 200, BodiesAtOnce = 3, BodyBatch = 30;
    private const string SafeToDownload = "downloading keeps mail unread", FolderList = "folders";
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(30), CompareEvery = TimeSpan.FromHours(1);

    private DateTime _lastCompare = DateTime.MinValue;

    public event Action<SyncStatus>? StatusChanged;
    public event Action? MailChanged;

    /// <summary>Runs until cancelled, or until Domino rejects the password.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SyncOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (DominoException e)
            {
                log($"sync stopped: {e.Problem}");
                if (e.Problem == DominoProblem.WrongPassword) { Report(SyncState.NeedsSignIn, e.Message); return; }
                Report(SyncState.Offline, e.Message);
            }
            try { await Task.Delay(CheckEvery, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async Task SyncOnceAsync(CancellationToken ct)
    {
        var newest = await domino.ListAsync(Folder.Inbox, 0, NewestCount, ct);
        if (store.ReplaceNewest(Folder.Inbox, newest)) MailChanged?.Invoke();

        if (DateTime.UtcNow - _lastCompare > CompareEvery)
        {
            Report(SyncState.Working, store.Count(Folder.Inbox) <= NewestCount ? "Getting your mail list" : "Checking for changes");
            var timer = Stopwatch.StartNew();
            var inbox = await WholeInboxAsync(ct);
            if (store.Replace(Folder.Inbox, inbox)) MailChanged?.Invoke();
            _lastCompare = DateTime.UtcNow;
            store.SetFact(FolderList, JsonSerializer.Serialize(await domino.FoldersAsync(ct)));
            MailChanged?.Invoke();
            log($"whole inbox: {inbox.Count} messages, {inbox.Count(m => m.Unread)} unread, {timer.ElapsedMilliseconds} ms");
        }

        var safe = await CheckDownloadingKeepsUnreadAsync(newest, ct);
        await DownloadBodiesAsync(safe, ct);
        Report(SyncState.UpToDate, "Up to date");
    }

    /// <summary>The person's own folders, as of the last full check.</summary>
    public static IReadOnlyList<Folder> Folders(MailStore store) => store.Fact(FolderList) is { } saved ? JsonSerializer.Deserialize<List<Folder>>(saved)! : [];

    /// <summary>Fetches part of a list that isn't kept current on its own. False when there is no older mail left in it.</summary>
    public async Task<bool> FetchListAsync(Folder folder, int skip, int count, CancellationToken ct)
    {
        var page = await domino.ListAsync(folder, skip, count, ct);
        if (skip > 0) store.Add(folder, page);
        else if (page.Count == count) store.ReplaceNewest(folder, page);
        else store.Replace(folder, page);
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
            Report(SyncState.Working, done == 0 ? "Getting messages" : $"Getting messages, {done:N0} so far");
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
            if (timer.Elapsed > CheckEvery) { log($"messages: {done} copied, {failed} failed, {timer.ElapsedMilliseconds} ms"); if (store.ReplaceNewest(Folder.Inbox, await domino.ListAsync(Folder.Inbox, 0, NewestCount, ct))) MailChanged?.Invoke(); timer.Restart(); }
        }
        if (done + failed > 0) log($"messages: {done} copied, {failed} failed, finished");
    }

    private void Report(SyncState state, string text) => StatusChanged?.Invoke(new SyncStatus(state, text));
}
