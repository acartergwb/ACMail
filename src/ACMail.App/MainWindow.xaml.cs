using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ACMail.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace ACMail.App;

public sealed record FolderRow(Folder Folder, string Unread);

public partial class MainWindow : Window
{
    private const int PageSize = 200;
    private const string LastLook = "last look";
    /// <summary>How long a message is open before it counts as read, so moving down the list doesn't mark everything.</summary>
    private static readonly TimeSpan ReadAfter = TimeSpan.FromSeconds(1);
    /// <summary>A shorter time away than this doesn't end the New group.</summary>
    private static readonly TimeSpan Away = TimeSpan.FromMinutes(10);

    private readonly DataFolder _data;
    private readonly Account _account;
    private readonly DominoClient _domino;
    private readonly MailStore _store;
    private readonly SyncEngine _sync;
    private readonly MessageView _view;
    private readonly CancellationTokenSource _closing = new();
    private readonly ObservableCollection<MailRow> _rows = [];
    private readonly ObservableCollection<FolderRow> _folderRows = [];
    private readonly HashSet<string> _wholeLists = [];

    private Task _syncing = Task.CompletedTask;
    private Folder _folder = Folder.Inbox;
    private int _wanted = PageSize, _loads;
    private StoredMessage? _open;
    private MessageContent? _shown;
    private string? _fetching;
    private bool _synced, _filling, _fetchingList, _pictures, _canShow;
    private DateTimeOffset _lastLook;
    private DateTime? _leftAt;

    public MainWindow(DataFolder data, Account account, DominoClient domino)
    {
        InitializeComponent();
        (_data, _account, _domino) = (data, account, domino);
        _store = data.OpenMail();
        _sync = new SyncEngine(domino, _store, data.Log);
        _view = new MessageView(Browser, data.BrowserFolder);
        _lastLook = long.TryParse(_store.Fact(LastLook), out var saved) ? DateTimeOffset.FromUnixTimeMilliseconds(saved) : DateTimeOffset.UtcNow;

        Messages.ItemsSource = _rows;
        Folders.ItemsSource = _folderRows;

        Loaded += async (_, _) =>
        {
            await ReloadAsync();
            // Starting the browser is slow, so the list is painted first.
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            _syncing = SyncAsync();
            await StartViewAsync();
        };
        Deactivated += (_, _) => _leftAt ??= DateTime.UtcNow;
        Activated += async (_, _) =>
        {
            if (_leftAt is { } left && DateTime.UtcNow - left > Away) { _lastLook = left; await ReloadAsync(); }
            _leftAt = null;
        };
        ((App)Application.Current).ColorsChanged += ShowPage;
        Closed += async (_, _) =>
        {
            ((App)Application.Current).ColorsChanged -= ShowPage;
            _closing.Cancel();
            if (File.Exists(_data.MailFile)) _store.SetFact(LastLook, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
            Browser.Dispose();
            await _syncing;
            _domino.Dispose();
        };
    }

    private async Task StartViewAsync()
    {
        try
        {
            await _view.StartAsync();
            _canShow = true;
            ShowPage();
        }
        catch (Exception e) when (!_closing.IsCancellationRequested)
        {
            _data.Log($"message view failed: {e.GetType().Name}");
            SayInBody(e is WebView2RuntimeNotFoundException ? "ACMail needs the Microsoft Edge WebView2 Runtime to show messages. Install it, then restart ACMail." : "The message view could not start. Restart ACMail to try again.");
        }
        catch (Exception) { }
    }

    private async Task SyncAsync()
    {
        _sync.StatusChanged += status => Dispatcher.InvokeAsync(() => Show(status));
        _sync.MailChanged += () => Dispatcher.InvokeAsync(async () => { await ReloadAsync(); if (_shown == null) await ShowOpenAsync(); });
        try { await Task.Run(() => _sync.RunAsync(_closing.Token)); }
        catch (Exception e)
        {
            // Local trouble, such as a full disk. What is already here stays readable.
            _data.Log($"sync failed: {e.GetType().Name}");
            Show(new SyncStatus(SyncState.Offline, "Checking for mail stopped. Restart ACMail to try again."));
        }
    }

    private void Show(SyncStatus status)
    {
        if (_closing.IsCancellationRequested) return;
        if (status.State == SyncState.NeedsSignIn) { ((App)Application.Current).ShowSetup(_account, status.Text); return; }
        _synced |= status.State == SyncState.UpToDate;
        Status.Text = status.Text;
        Status.SetResourceReference(ForegroundProperty, status.State == SyncState.Offline ? "Warn" : "Second");
        ShowListNote();
    }

    // ---- lists

    /// <summary>Loads the rows on show from the local copy, touching the lists only where they differ.</summary>
    private async Task ReloadAsync()
    {
        var load = ++_loads;
        var (typed, wanted, folder, lastLook) = (SearchBox.Text, _wanted, _folder, _lastLook);
        var searching = !string.IsNullOrWhiteSpace(typed);
        var (rows, folders) = await Task.Run(() =>
        {
            var found = searching ? _store.Search(typed, 0, wanted).Select(m => new MailRow(m, null)).ToList()
                : MailRow.Group(_store.List(folder, 0, wanted), folder == Folder.Inbox ? lastLook : DateTimeOffset.MaxValue, DateTime.Today);
            var unread = _store.UnreadCount(Folder.Inbox);
            var all = new[] { new FolderRow(Folder.Inbox, unread == 0 ? "" : unread.ToString("N0", CultureInfo.CurrentCulture)), new FolderRow(Folder.Sent, "") };
            return (found, all.Concat(SyncEngine.Folders(_store).Select(f => new FolderRow(f, ""))).ToList());
        });
        if (load != _loads) return;
        _filling = true;
        Fill(_folderRows, folders, r => r.Folder.Id);
        Folders.SelectedItem = searching ? null : _folderRows.FirstOrDefault(r => r.Folder == _folder);
        Fill(_rows, rows, r => r.Message.Unid);
        Messages.SelectedItem = _rows.FirstOrDefault(r => r.Message.Unid == _open?.Unid);
        _filling = false;
        if (_open != null && rows.FirstOrDefault(r => r.Message.Unid == _open.Unid) is { } now) { _open = now.Message; ShowUnreadButton(); }
        ShowListNote();
    }

    /// <summary>Changes, adds and removes only what differs, so the list keeps its place.</summary>
    private static void Fill<T>(ObservableCollection<T> shown, List<T> wanted, Func<T, string> id) where T : notnull
    {
        var keep = wanted.Select(id).ToHashSet();
        for (var i = shown.Count - 1; i >= 0; i--) if (!keep.Contains(id(shown[i]))) shown.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < shown.Count && id(shown[i]) == id(wanted[i])) { if (!shown[i].Equals(wanted[i])) shown[i] = wanted[i]; }
            else shown.Insert(i, wanted[i]);
        }
        while (shown.Count > wanted.Count) shown.RemoveAt(shown.Count - 1);
    }

    private void ShowListNote() => ListNote.Text = _rows.Count > 0 ? ""
        : !string.IsNullOrWhiteSpace(SearchBox.Text) ? "No mail matches. Try fewer words, or part of a name."
        : _folder != Folder.Inbox ? _fetchingList ? "Getting this folder." : $"Nothing in {_folder.Name}."
        : _synced ? "Your inbox is empty." : "Getting your mail.";

    private async void OnFolder(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || Folders.SelectedItem is not FolderRow row) return;
        _folder = row.Folder;
        (_open, _shown) = (null, null);
        Reader.Visibility = Visibility.Hidden;
        ReaderNote.Visibility = Visibility.Visible;
        _wanted = PageSize;
        if (SearchBox.Text != "") SearchBox.Text = "";
        await ReloadAsync();
        // The inbox is kept current. Other lists are fetched when someone looks at them.
        if (_folder != Folder.Inbox) { _wholeLists.Remove(_folder.Id); await FetchListAsync(0); }
    }

    private async Task FetchListAsync(int skip)
    {
        if (_fetchingList) return;
        var folder = _folder;
        _fetchingList = true;
        ShowListNote();
        try { if (!await Task.Run(() => _sync.FetchListAsync(folder, skip, PageSize, _closing.Token))) _wholeLists.Add(folder.Id); }
        catch (OperationCanceledException) { return; }
        catch (DominoException e) { Show(new SyncStatus(SyncState.Offline, e.Message)); }
        finally { _fetchingList = false; }
        await ReloadAsync();
        // Another folder was picked while this one loaded.
        if (_folder != folder && _folder != Folder.Inbox) await FetchListAsync(0);
    }

    private async void OnSearch(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text == "" ? Visibility.Visible : Visibility.Collapsed;
        _wanted = PageSize;
        await ReloadAsync();
    }

    private async void OnScroll(object sender, ScrollChangedEventArgs e)
    {
        if (_filling || _rows.Count == 0 || e.VerticalChange <= 0 || e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 20) return;
        if (_rows.Count >= _wanted) { _wanted += PageSize; await ReloadAsync(); }
        else if (_folder != Folder.Inbox && SearchBox.Text == "" && !_wholeLists.Contains(_folder.Id)) { _wanted += PageSize; await FetchListAsync(_rows.Count); }
    }

    private void OnFind(object sender, ExecutedRoutedEventArgs e)
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    // ---- reading

    private async void OnSelect(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || Messages.SelectedItem is not MailRow { Message: var message } || message.Unid == _open?.Unid) return;
        (_open, _shown, _pictures) = (message, null, false);
        ReadSubject.Text = message.Subject == "" ? "(no subject)" : message.Subject;
        ReadFrom.Text = message.Sender;
        ReadDate.Text = message.Date.LocalDateTime.ToString("f", CultureInfo.CurrentCulture);
        ReadTo.Text = "";
        Files.ItemsSource = null;
        PicturesBar.Visibility = Visibility.Collapsed;
        ReaderNote.Visibility = Visibility.Collapsed;
        Reader.Visibility = Visibility.Visible;
        ShowUnreadButton();
        await ShowOpenAsync();
        if (!message.Unread || _shown == null) return;
        await Task.Delay(ReadAfter);
        if (_open?.Unid == message.Unid && _open.Unread) await SetUnreadAsync(message.Unid, false);
    }

    private async Task ShowOpenAsync()
    {
        if (_open?.Unid is not { } unid || _fetching == unid) return;
        var content = await Task.Run(() => _store.Content(unid));
        if (content == null)
        {
            // Older mail, sent mail and folders are only downloaded when opened.
            _fetching = unid;
            if (unid == _open?.Unid) SayInBody("Getting this message.");
            try
            {
                content = await Task.Run(() => _domino.MessageAsync(unid, _closing.Token));
                await Task.Run(() => _store.SaveContent(unid, content));
            }
            catch (OperationCanceledException) { return; }
            catch (DominoException e) { if (unid == _open?.Unid) SayInBody(e.Message); return; }
            finally { if (_fetching == unid) _fetching = null; }
        }
        if (unid != _open?.Unid) return;
        _shown = content;
        ReadTo.Text = (content.To == "" ? "" : "To " + content.To) + (content.Cc == "" ? "" : ", cc " + content.Cc);
        Files.ItemsSource = content.Attachments;
        ShowPage();
    }

    private void ShowPage()
    {
        if (!_canShow || _shown == null) return;
        if (_shown is { Html: "", Text: "" }) { PicturesBar.Visibility = Visibility.Collapsed; SayInBody("This message has no text."); return; }
        var page = MessagePage.Build(_shown, ((App)Application.Current).PageColors, _pictures);
        PicturesBar.Visibility = page.HasHiddenPictures ? Visibility.Visible : Visibility.Collapsed;
        SayInBody(null);
        _view.Show(page, _pictures);
    }

    /// <summary>Shows a note in place of the message. The browser is hidden, since it draws over everything else.</summary>
    private void SayInBody(string? note)
    {
        BodyNoteText.Text = note ?? "";
        BodyNote.Visibility = note == null ? Visibility.Collapsed : Visibility.Visible;
        Browser.Visibility = note == null ? Visibility.Visible : Visibility.Hidden;
    }

    private void OnShowPictures(object sender, RoutedEventArgs e)
    {
        _pictures = true;
        ShowPage();
    }

    private void ShowUnreadButton()
    {
        UnreadButton.Visibility = _folder == Folder.Sent ? Visibility.Hidden : Visibility.Visible;
        UnreadButton.Content = _open is { Unread: true } ? "Mark read" : "Mark unread";
    }

    private async void OnToggleUnread(object sender, RoutedEventArgs e)
    {
        if (_open != null) await SetUnreadAsync(_open.Unid, !_open.Unread);
    }

    private async void OnMessageKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.U || Keyboard.Modifiers != ModifierKeys.None || _open == null || _folder == Folder.Sent) return;
        e.Handled = true;
        await SetUnreadAsync(_open.Unid, !_open.Unread);
    }

    /// <summary>Changes here first, then on Domino, and puts it back if Domino refuses.</summary>
    private async Task SetUnreadAsync(string unid, bool unread)
    {
        await Task.Run(() => _store.SetUnread(unid, unread));
        await ReloadAsync();
        try { await Task.Run(() => _domino.SetUnreadAsync(unid, unread, _closing.Token)); }
        catch (OperationCanceledException) { }
        catch (DominoException e)
        {
            await Task.Run(() => _store.SetUnread(unid, !unread));
            await ReloadAsync();
            Show(new SyncStatus(SyncState.Offline, e.Message));
        }
    }

    private async void OnSaveFile(object sender, RoutedEventArgs e)
    {
        if (_open == null || sender is not Button { DataContext: string name } button) return;
        var unid = _open.Unid;
        var dialog = new SaveFileDialog { FileName = SafeFile.Name(name), Title = "Save file", Filter = "All files|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        button.IsEnabled = false;
        try
        {
            var file = await Task.Run(() => _domino.AttachmentAsync(unid, name, _closing.Token));
            await Task.Run(() => SafeFile.Save(dialog.FileName, file));
            Status.Text = "Saved " + Path.GetFileName(dialog.FileName);
        }
        catch (OperationCanceledException) { }
        catch (Exception problem) when (problem is DominoException or IOException or UnauthorizedAccessException) { Show(new SyncStatus(SyncState.Offline, "The file was not saved. " + problem.Message)); }
        finally { button.IsEnabled = true; }
    }

    private async void OnSignOut(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Sign out of ACMail? This removes your password and the copy of your mail from this computer. Your mail on Domino is not affected, and the server address is remembered.",
                "Sign out", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        SignOutButton.IsEnabled = false;
        _closing.Cancel();
        await _syncing;
        ((App)Application.Current).ShowSetup(_data.SignOut(_account), null);
    }
}
