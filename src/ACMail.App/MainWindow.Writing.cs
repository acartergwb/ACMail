using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using ACMail.Core;

namespace ACMail.App;

public partial class MainWindow
{
    private const string LocalId = "local:";

    private readonly Outbox _outbox;
    private readonly DispatcherTimer _sendTimer = new();
    private ComposeView? _compose;
    /// <summary>Where the message being written is kept: its id here, and its id on Domino if it came from there.</summary>
    private long _draftId;
    private string? _draftUnid;
    private bool _isReply;
    private (Draft Draft, bool IsReply)? _toSend;
    private Task _writing = Task.CompletedTask;
    private bool _leaving, _closingDown, _sendFailed;
    /// <summary>Drafts being sent or saved right now. They aren't listed, so nobody can open one and send it twice.</summary>
    private readonly HashSet<long> _onTheWay = [];

    /// <summary>Something is being written, sent or saved.</summary>
    public bool IsBusy => _compose != null || _toSend != null || !_writing.IsCompleted;

    private string ReplySignature => Chosen.SignReplies ? _data.Signature : "";
    private IReadOnlyList<string> OurDomains => [_account.Email.Split('@')[^1], .. SyncEngine.Related(_store)];

    private static MailRow LocalRow(Draft draft) => new(new StoredMessage(LocalId + draft.Id.ToString(CultureInfo.InvariantCulture), draft.Mail.Subject,
        "To " + string.Join(", ", draft.Mail.To.Select(MessageParser.DisplayName)), draft.Changed, "Only on this computer so far", false, false), null);

    // ---- starting

    private void OnNew(object sender, ExecutedRoutedEventArgs e) { if (_inCalendar) NewEvent(Calendar.Day); else NewMessage(); }

    public async void NewMessage()
    {
        CloseMenu();
        ShowSide(false);
        await CloseComposeAsync();
        StartCompose(OutgoingMail.New(_data.Signature), false);
    }

    private async void OnReply(object sender, RoutedEventArgs e) => await ReplyAsync(false);
    private async void OnReplyAll(object sender, RoutedEventArgs e) => await ReplyAsync(true);
    private async void OnForward(object sender, RoutedEventArgs e) => await ForwardAsync();

    private async Task ReplyAsync(bool all)
    {
        if (_open is not { } message || _shown is not { } content) return;
        await CloseComposeAsync();
        var reply = OutgoingMail.Reply(message, content, all, _account.Email, ReplySignature);
        StartCompose(reply, true);
        if (reply.To.Count == 0) _compose!.Warn($"Domino has no email address for {message.Sender}, so add it yourself.");
        else if (all && WithoutAddress(content.To, content.Cc) is { Length: > 0 } missing) _compose!.Warn($"Not on this reply, because Domino gives no email address for them: {missing}");
    }

    /// <summary>The same people, with names for those typed or stored by address only.</summary>
    private IReadOnlyList<string> Named(IReadOnlyList<string> people) =>
        WithNames(people.SelectMany(MessageParser.Names).ToList()).Select(p => p.Name == p.Address ? p.Address : OutgoingMail.Address($"\"{p.Name.Replace("\"", "")}\" <{p.Address}>") ?? p.Address).ToList();

    /// <summary>Groups, and people saved by Notes name only. They must not drop off without a word.</summary>
    private static string WithoutAddress(params string[] lists) => string.Join(", ", lists.SelectMany(MessageParser.Names).Where(p => p.Address == "").Select(p => p.Name));

    private async Task ForwardAsync()
    {
        if (_open is not { } message || _shown is not { } content) return;
        await CloseComposeAsync();
        if (await FilesAsync(message.Unid, content) is not { } files) return;
        if (_open?.Unid == message.Unid) StartCompose(OutgoingMail.Forward(message, content, ReplySignature) with { Files = files }, false);
    }

    /// <summary>Opens a draft to go on with it.</summary>
    private async Task OpenDraftAsync(StoredMessage message)
    {
        if (message.Unid.StartsWith(LocalId, StringComparison.Ordinal))
        {
            if (_store.Drafts().FirstOrDefault(d => LocalId + d.Id == message.Unid) is { } local) StartCompose(local.Mail, false, local.Id, local.Unid);
            return;
        }
        var usual = StartText.Text;
        StartText.Text = "Getting this draft.";
        try
        {
            // Always read again: it may have been changed in Notes.
            var content = await Task.Run(async () => _store.WithAddresses(await _domino.MessageAsync(message.Unid, _closing.Token)));
            if (await FilesAsync(message.Unid, content) is { } files && _folder == Folder.Drafts && _compose == null && (Messages.SelectedItem as MailRow)?.Message.Unid == message.Unid)
            {
                var draft = OutgoingMail.FromDraft(message.Subject, content, files);
                StartCompose(draft, false, 0, message.Unid);
                if (WithoutAddress(content.To, content.Cc, content.Bcc) is { Length: > 0 } lost) _compose!.Warn("These were saved by name only, without an address, so add them again: " + lost);
            }
        }
        catch (OperationCanceledException) { }
        catch (DominoException e) { Show(new SyncStatus(SyncState.Offline, "The draft could not be opened. " + e.Message)); }
        finally { StartText.Text = usual; }
    }

    /// <summary>The files on a message. Null, with the reason on show, when one can't be fetched: going on without it would lose it quietly.</summary>
    private async Task<IReadOnlyList<OutgoingFile>?> FilesAsync(string unid, MessageContent content)
    {
        var files = new List<OutgoingFile>();
        try
        {
            foreach (var name in content.Attachments)
            {
                Status.Text = "Getting " + name;
                files.Add(new OutgoingFile(name, await Task.Run(() => _domino.AttachmentAsync(unid, name, _closing.Token))));
            }
            if (files.Count > 0) Status.Text = "";
            return files;
        }
        catch (OperationCanceledException) { return null; }
        catch (DominoException e)
        {
            Show(new SyncStatus(SyncState.Offline, "A file on this message could not be fetched. " + e.Message));
            return null;
        }
    }

    private void StartCompose(OutgoingMail mail, bool isReply, long id = 0, string? unid = null)
    {
        (_draftId, _draftUnid, _isReply) = (id, unid, isReply);
        var view = _compose = new ComposeView(mail, isReply, typed => _store.People(typed, 8), Named, OurDomains) { CheckSpelling = Chosen.CheckSpelling };
        view.Paused += () => { if (_compose == view) KeepDraft(); };
        view.SendRequested += Send;
        view.DiscardRequested += Discard;
        if (isReply && _open != null) { ReplySlot.Content = view; return; }
        Reader.Visibility = Visibility.Hidden;
        Start.Visibility = Visibility.Hidden;
        ComposeSlot.Content = view;
        ComposeSlot.Visibility = Visibility.Visible;
        Arrange();
    }

    // ---- keeping

    /// <summary>Saves what has been written on this computer.</summary>
    private Draft KeepDraft()
    {
        var draft = new Draft(_draftId, _draftUnid, _compose!.Current, DateTimeOffset.UtcNow);
        _draftId = _store.SaveDraft(draft);
        return draft with { Id = _draftId };
    }

    /// <summary>Takes the writing pane away, without saving.</summary>
    private void HideCompose()
    {
        _compose = null;
        ReplySlot.Content = ComposeSlot.Content = null;
        ComposeSlot.Visibility = Visibility.Collapsed;
        (Reader.Visibility, Start.Visibility) = _open == null ? (Visibility.Hidden, Visibility.Visible) : (Visibility.Visible, Visibility.Collapsed);
        Arrange();
    }

    /// <summary>Leaves the message being written. If anything was written, it goes to Drafts on Domino.</summary>
    private async Task CloseComposeAsync()
    {
        if (_compose == null) return;
        _compose.Commit();
        var draft = _compose.IsChanged ? KeepDraft() : null;
        HideCompose();
        if (draft == null) return;
        ShowToast("Saved in Drafts", null);
        // One at a time, so two saves of the same draft can't cross.
        var before = _writing;
        _onTheWay.Add(draft.Id);
        _writing = PutOnDominoAsync();
        await ReloadAsync();

        async Task PutOnDominoAsync()
        {
            await before;
            // It stays on this computer if Domino can't be reached, and is listed in Drafts from here.
            if (await TryAsync(() => _outbox.SaveAsync(draft, _closing.Token), "The draft is saved on this computer only.")) await RefreshAsync(Folder.Drafts);
            _onTheWay.Remove(draft.Id);
            await ReloadAsync();
        }
    }

    private void Discard()
    {
        if (_compose == null) return;
        if ((_compose.IsChanged || _draftId != 0 || _draftUnid != null) && !ConfirmWindow.Ask(this, "Discard this message?", "What you wrote is deleted.", "Discard")) return;
        var (mail, isReply, id, unid, changed) = (_compose.Current, _isReply, _draftId, _draftUnid, _compose.IsChanged || _draftId != 0 || _draftUnid != null);
        HideCompose();
        if (id != 0) _store.RemoveDraft(id);
        if (unid != null) _ = DeleteDraftAsync(unid);
        if (changed) ShowToast("Discarded", async () => { await CloseComposeAsync(); StartCompose(mail, isReply && _open != null); KeepDraft(); });
        _ = ReloadAsync();
    }

    private async Task DeleteDraftAsync(string unid)
    {
        if (await TryAsync(() => _sync.DeleteAsync([unid], Folder.Drafts, _closing.Token))) await RefreshAsync(Folder.Drafts);
    }

    private async Task RefreshAsync(Folder folder)
    {
        if (await TryAsync(() => _sync.FetchListAsync(folder, 0, PageSize, _closing.Token), "")) await ReloadAsync();
    }

    // ---- sending

    /// <summary>Says the message is sent, and holds it for as long as Undo is offered. Nothing has left until then, so Undo is exact.</summary>
    private async void Send()
    {
        if (_compose == null) return;
        if (Chosen.AskOutside && _compose.Outside is { Count: > 0 } outside && MessageBox.Show(this, $"This goes outside the company, to:\n\n{string.Join("\n", outside)}\n\nSend it?",
                "ACMail", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var draft = KeepDraft();
        var isReply = _isReply;
        HideCompose();
        // Only one message waits at a time. An earlier one goes now.
        if (_toSend != null) SendNow();
        _toSend = (draft, isReply);
        _onTheWay.Add(draft.Id);
        var undoFor = TimeSpan.FromSeconds(Chosen.UndoSeconds);
        ShowToast("Sent", undoFor > TimeSpan.Zero ? UndoSendAsync : null, undoFor > TimeSpan.Zero ? undoFor : null);
        _sendTimer.Interval = undoFor;
        if (undoFor > TimeSpan.Zero) _sendTimer.Start(); else SendNow();
        await ReloadAsync();
    }

    private async Task UndoSendAsync()
    {
        _sendTimer.Stop();
        if (_toSend is not var (draft, isReply)) return;
        _toSend = null;
        _onTheWay.Remove(draft.Id);
        await CloseComposeAsync();
        StartCompose(draft.Mail, isReply && _open != null, draft.Id, draft.Unid);
        await ReloadAsync();
    }

    private void SendNow()
    {
        _sendTimer.Stop();
        if (_toSend is not var (draft, _)) return;
        _toSend = null;
        if (_undo == UndoSendAsync) HideToast();
        var before = _writing;
        _writing = SendAsync();

        async Task SendAsync()
        {
            await before;
            var sent = await TryAsync(() => _outbox.SendAsync(draft, _closing.Token), "Your message is kept in Drafts.");
            _onTheWay.Remove(draft.Id);
            _sendFailed = !sent;
            if (sent && _folder == Folder.Sent) await RefreshAsync(Folder.Sent);
            if (draft.Unid != null) await RefreshAsync(Folder.Drafts);
            await ReloadAsync();
            // It said "Sent", so this can't be a passing note. While closing, the question asked then covers it.
            if (!sent && !_closingDown && !_closing.IsCancellationRequested) MessageBox.Show(this, $"Your message \"{draft.Mail.Subject}\" was not sent.\n\n{Status.Text}", "ACMail");
        }
    }

    // ---- leaving

    /// <summary>Sends or saves whatever is unfinished. False when that failed and the person wants to stay.</summary>
    private async Task<bool> FinishWritingAsync()
    {
        await CloseComposeAsync();
        if (_toSend != null) SendNow();
        await _writing;
        return _store.Drafts().Count == 0 || MessageBox.Show(this,
            "Some of your writing isn't on Domino yet. It stays on this computer if you close ACMail, but signing out removes it. Go on?", "ACMail", MessageBoxButton.OKCancel) == MessageBoxResult.OK;
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closingDown && !_leaving) { e.Cancel = true; return; }
        if (Chosen.KeepRunning && !App.Quitting && !App.WindowsIsClosing && !_leaving)
        {
            // What is being written stays as it is, and what is waiting to be sent goes at its time.
            e.Cancel = true;
            await Dispatcher.Yield();
            App.HideCurrent();
            return;
        }
        if (_leaving || (_compose == null && _toSend == null && _writing.IsCompleted)) return;
        // Out of the way at once, but the app stays until a message on its way out has gone.
        e.Cancel = true;
        (_closingDown, _sendFailed) = (true, false);
        await Dispatcher.Yield();
        Hide();
        await CloseComposeAsync();
        if (_toSend != null) SendNow();
        await _writing;
        if (_sendFailed)
        {
            Show();
            if (MessageBox.Show(this, $"You have a message that failed to send. If you close ACMail now, it won't be sent.\n\n{Status.Text}\n\nClose anyway?",
                    "ACMail", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                (_closingDown, App.Quitting, App.AfterUpdate) = (false, false, AfterUpdate.StayClosed);
                UpdateButton.IsEnabled = true;
                return;
            }
        }
        _leaving = true;
        Close();
    }
}
