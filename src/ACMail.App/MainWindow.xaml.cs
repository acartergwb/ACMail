using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ACMail.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace ACMail.App;

public sealed record FolderRow(Folder Folder, string Count = "", bool IsOwn = false)
{
    // Looked up when drawn, since the lists are put together on another thread.
    public Geometry Icon => (Geometry)Application.Current.FindResource("Icon" + (IsOwn ? "Folder" : Folder.Name));
}

/// <summary>The mail window. Lists and reading are here; writing is in MainWindow.Writing.cs.</summary>
public partial class MainWindow : Window
{
    private const int PageSize = 200, NamesShown = 20;
    private const string LastLook = "last look";
    /// <summary>How long a message is open before it counts as read, unless the person chose otherwise. Moving down the list then doesn't mark everything.</summary>
    private static readonly TimeSpan ReadAfter = TimeSpan.FromSeconds(1);
    /// <summary>A shorter time away than this doesn't end the New group.</summary>
    private static readonly TimeSpan Away = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UndoFor = TimeSpan.FromSeconds(10);
    /// <summary>For the browser: as wide as ever, but far to the side of the window.</summary>
    private static readonly Thickness OutOfSight = new(-20_000, 0, 20_000, 0);
    private static App App => (App)Application.Current;
    private static Preferences Chosen => App.Preferences;

    private readonly DataFolder _data;
    private readonly Account _account;
    private readonly DominoClient _domino;
    private readonly MailStore _store;
    private readonly SyncEngine _sync;
    private readonly MessageView _view;
    private readonly CancellationTokenSource _closing = new();
    private readonly ObservableCollection<MailRow> _rows = [];
    private readonly ObservableCollection<FolderRow> _folderRows = [], _ownRows = [];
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
    /// <summary>When the person last had ACMail in front. Mail after this is what the taskbar counts.</summary>
    private DateTimeOffset _seen;
    private string? _alerted;
    private bool _begun;
    private Func<Task>? _undo;
    private readonly DispatcherTimer _toastTimer = new() { Interval = UndoFor };

    public MainWindow(DataFolder data, Account account, DominoClient domino)
    {
        InitializeComponent();
        (_data, _account, _domino) = (data, account, domino);
        _store = data.OpenMail();
        _sync = new SyncEngine(domino, _store, data.Log) { Rules = data.LoadRules() };
        _view = new MessageView(Browser, data.BrowserFolder);
        _view.Painted += () => { if (_shown != null) SayInBody(null); };
        _outbox = new Outbox(domino, _store, account.Email);
        _sendTimer.Tick += (_, _) => SendNow();
        _lastLook = long.TryParse(_store.Fact(LastLook), out var saved) ? DateTimeOffset.FromUnixTimeMilliseconds(saved) : DateTimeOffset.UtcNow;
        _seen = _lastLook;
        _sync.CheckEvery = TimeSpan.FromSeconds(Chosen.CheckSeconds);

        Messages.ItemsSource = _rows;
        Folders.ItemsSource = _folderRows;
        OwnFolders.ItemsSource = _ownRows;

        _toastTimer.Tick += (_, _) => HideToast();
        StartTitleBar();
        StartCalendar();

        Loaded += async (_, _) =>
        {
            // Starting the browser is slow, so the list is painted first.
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            await StartViewAsync();
        };
        Deactivated += (_, _) => { _leftAt ??= DateTime.UtcNow; _seen = DateTimeOffset.UtcNow; SaveLook(); };
        Activated += async (_, _) =>
        {
            ShowCount(0);
            if (_leftAt is { } left && DateTime.UtcNow - left > Away) { _lastLook = left; await ReloadAsync(); }
            _leftAt = null;
        };
        App.ColorsChanged += ShowPage;
        App.UpdateIsReady += ShowUpdate;
        App.PreferencesChanged += OnPreferences;
        ShowUpdate();
        Closing += OnClosing;
        Closed += async (_, _) =>
        {
            App.ColorsChanged -= ShowPage;
            App.UpdateIsReady -= ShowUpdate;
            App.PreferencesChanged -= OnPreferences;
            SaveLook();
            _closing.Cancel();
            Browser.Dispose();
            await _syncing;
            _domino.Dispose();
        };
    }

    /// <summary>Remembers when the person last looked. Not after signing out: the mail is gone, and writing would bring an empty file back.</summary>
    private void SaveLook()
    {
        if (!_closing.IsCancellationRequested && File.Exists(_data.MailFile)) _store.SetFact(LastLook, _seen.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Starts on the mail. Not tied to the window being shown, since ACMail can start hidden.</summary>
    public async Task BeginAsync()
    {
        if (_begun) return;
        _begun = true;
        await ReloadAsync();
        await LoadEventsAsync();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        _syncing = SyncAsync();
    }

    private async void OnPreferences()
    {
        _sync.CheckEvery = TimeSpan.FromSeconds(Chosen.CheckSeconds);
        var before = _followed;
        _followed = Chosen;
        if (before.ShowUnanswered != Chosen.ShowUnanswered) await LoadEventsAsync();
        Calendar.Follow(before);
        await ReloadAsync();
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

    private void Update()
    {
        // Closing sends or saves anything unfinished first. The new version starts once this one has gone.
        (App.AfterUpdate, App.Quitting) = (AfterUpdate.Open, true);
        Close();
    }

    private async Task SyncAsync()
    {
        _sync.MailArrived += mail => Dispatcher.InvokeAsync(() => { OnArrived(mail.Count); Alert(mail); });
        _sync.Moved += (folder, unids, read) => Dispatcher.InvokeAsync(() => OnMoved(folder, unids, read));
        _sync.StatusChanged += status => Dispatcher.InvokeAsync(() => Show(status));
        _sync.MailChanged += () => Dispatcher.InvokeAsync(async () => { await ReloadAsync(); if (_shown == null) await ShowOpenAsync(); });
        _sync.CalendarChanged += () => Dispatcher.InvokeAsync(LoadEventsAsync);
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
        if (status.State == SyncState.NeedsSignIn) { _leaving = true; App.ShowSetup(_account, status.Text); return; }
        _synced |= status.State == SyncState.UpToDate;
        ShowWorking(status.State == SyncState.Working);
        Status.Text = status.Text;
        _offline = status.State == SyncState.Offline;
        Status.SetResourceReference(ForegroundProperty, _offline ? "Warn" : "Second");
        ShowTrouble();
        ShowListNote();
    }

    private void ShowWorking(bool working)
    {
        if (working == !RefreshButton.IsEnabled) return;
        RefreshButton.IsEnabled = !working;
        RefreshIcon.Data = (Geometry)FindResource(working ? "IconWorking" : "IconRefresh");
        // Windows has a setting for people who don't want things moving.
        var turning = working && SystemParameters.ClientAreaAnimation ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever } : null;
        RefreshIcon.RenderTransform.BeginAnimation(RotateTransform.AngleProperty, turning);
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (!RefreshButton.IsEnabled) return;
        _sync.Refresh();
        // The inbox and drafts are part of every full check. Another list on show is fetched here.
        if (!_inCalendar && IsFetched(_folder) && _folder != Folder.Drafts) await FetchListAsync(0);
    }

    // ---- lists

    /// <summary>Loads the rows on show from the local copy, touching the lists only where they differ.</summary>
    private async Task ReloadAsync()
    {
        var load = ++_loads;
        var (typed, wanted, folder, lastLook, filter, open) = (SearchBox.Text, _wanted, _folder, _lastLook, _filter, _open?.Unid);
        var searching = !string.IsNullOrWhiteSpace(typed);
        var (inUse, seen) = (App.InUse, _seen);
        var onTheWay = _onTheWay.ToHashSet();
        var (rows, folders, own, fresh, unreadNow) = await Task.Run(() =>
        {
            var listed = searching ? _store.Search(typed, 0, wanted, filter, open) : _store.List(folder, 0, wanted, filter, open);
            var found = searching || filter.Sort != MailSort.Newest ? listed.Select(m => new MailRow(m, null)).ToList()
                : MailRow.Group(listed, folder == Folder.Inbox ? lastLook : DateTimeOffset.MaxValue, DateTime.Today);
            var waiting = _store.Drafts().Where(d => !onTheWay.Contains(d.Id)).ToList();
            if (folder == Folder.Drafts && !searching && !filter.HidesSome)
                // Drafts Domino doesn't have yet come first, in place of any older copy of them.
                found = [.. waiting.Select(LocalRow), .. found.Where(r => waiting.All(d => d.Unid != r.Message.Unid))];
            string Count(int n) => n == 0 ? "" : n.ToString("N0", CultureInfo.CurrentCulture);
            var (unread, inInbox) = (_store.UnreadIn(), _store.UnreadCount(Folder.Inbox));
            List<FolderRow> all =
            [
                new(Folder.Inbox, Count(inInbox)), new(MailStore.Flagged, Count(_store.FlaggedCount())),
                new(Folder.Drafts, Count(_store.Count(Folder.Drafts) + waiting.Count(d => d.Unid == null))), new(Folder.Sent), new(Folder.Trash)
            ];
            return (found, all, SyncEngine.Folders(_store).Select(f => new FolderRow(f, Count(unread.GetValueOrDefault(f.Id)), true)).ToList(), inUse ? 0 : _store.UnreadSince(Folder.Inbox, seen), inInbox);
        });
        if (load != _loads) return;
        ShowCount(fresh);
        _unread = unreadNow;
        ShowCounts();
        ShowFolderName();
        ShowFilter();
        _filling = true;
        Fill(_folderRows, folders, r => r.Folder.Id);
        Fill(_ownRows, own, r => r.Folder.Id);
        Folders.SelectedItem = searching ? null : _folderRows.FirstOrDefault(r => r.Folder == _folder);
        OwnFolders.SelectedItem = searching ? null : _ownRows.FirstOrDefault(r => r.Folder == _folder);
        NoFolders.Visibility = _synced && own.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchNote.Visibility = searching && rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchNote.Text = rows.Count == wanted ? $"The newest {wanted} matches" : rows.Count == 1 ? "1 message" : $"{rows.Count} messages";
        Fill(_rows, rows, r => r.Message.Unid);
        if (IsPicking) KeepPicked(); else Messages.SelectedItem = _rows.FirstOrDefault(r => r.Message.Unid == _open?.Unid);
        _filling = false;
        if (_open != null && rows.FirstOrDefault(r => r.Message.Unid == _open.Unid) is { } now) { _open = now.Message; ShowActions(); }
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
        : _filter.HidesSome ? _fetchingList ? "Getting this folder." : "No mail matches this filter."
        : !string.IsNullOrWhiteSpace(SearchBox.Text) ? "No mail matches. Try fewer words, or part of a name."
        : _folder != Folder.Inbox ? _fetchingList ? "Getting this folder." : $"Nothing in {_folder.Name}."
        : _synced ? "Your inbox is empty. New mail shows up here by itself." : "Getting your mail.";

    private async void OnFolder(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || ((ListBox)sender).SelectedItem is not FolderRow row) return;
        _folder = row.Folder;
        // The order stays. A filter left on would make the next folder look empty.
        _filter = new(Sort: _filter.Sort);
        CloseMessage();
        await CloseComposeAsync();
        _wanted = PageSize;
        if (SearchBox.Text != "") SearchBox.Text = "";
        await ReloadAsync();
        // The inbox is kept current. Other lists are fetched when someone looks at them.
        if (IsFetched(_folder)) { _wholeLists.Remove(_folder.Id); await FetchListAsync(0); }
    }

    private static bool IsFetched(Folder folder) => folder != Folder.Inbox && folder != MailStore.Flagged;

    private async Task FetchListAsync(int skip, bool whole = false)
    {
        if (_fetchingList) return;
        var folder = _folder;
        // Part of a list can't be filtered or sorted.
        var count = _filter == MailFilter.None && !whole ? PageSize : WholeList;
        _fetchingList = true;
        ShowListNote();
        try { if (!await Task.Run(() => _sync.FetchListAsync(folder, skip, count, _closing.Token))) _wholeLists.Add(folder.Id); }
        catch (OperationCanceledException) { return; }
        catch (DominoException e) { Show(new SyncStatus(SyncState.Offline, e.Message)); }
        finally { _fetchingList = false; }
        await ReloadAsync();
        // Another folder was picked while this one loaded.
        if (_folder != folder && IsFetched(_folder)) await FetchListAsync(0);
    }

    private async void OnSearch(object sender, TextChangedEventArgs e)
    {
        (SearchHint.Visibility, ClearSearch.Visibility) = SearchBox.Text == "" ? (Visibility.Visible, Visibility.Collapsed) : (Visibility.Collapsed, Visibility.Visible);
        _wanted = PageSize;
        await ReloadAsync();
    }

    private async void OnScroll(object sender, ScrollChangedEventArgs e)
    {
        // Two screens ahead, so that older mail is there by the time it is reached.
        if (_filling || _rows.Count == 0 || e.VerticalChange <= 0 || e.VerticalOffset + 3 * e.ViewportHeight < e.ExtentHeight) return;
        if (_rows.Count >= _wanted) { _wanted += PageSize; await ReloadAsync(); }
        else if (IsFetched(_folder) && SearchBox.Text == "" && !_wholeLists.Contains(_folder.Id)) { _wanted += PageSize; await FetchListAsync(_rows.Count); }
    }

    // ---- new mail

    /// <summary>How much unread mail came in since the person last looked, on the taskbar and by the clock.</summary>
    private void ShowCount(int count)
    {
        App.TrayTip = count == 0 ? "ACMail" : $"ACMail, {count} new";
        Taskbar.Description = count == 0 ? "" : $"{count} new";
        Taskbar.Overlay = count == 0 || !Chosen.CountOnTaskbar ? null : Badge(count > 9 ? "9+" : count.ToString(CultureInfo.CurrentCulture));
    }

    private static DrawingImage Badge(string text)
    {
        const double size = 16;
        var drawing = new DrawingGroup();
        using (var draw = drawing.Open())
        {
            draw.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xCC, 0x2F, 0x2F)), null, new Point(size / 2, size / 2), size / 2, size / 2);
            var letters = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), text.Length > 1 ? 9 : 11, Brushes.White, 1);
            draw.DrawText(letters, new Point((size - letters.Width) / 2, (size - letters.Height) / 2));
        }
        drawing.Freeze();
        return new DrawingImage(drawing);
    }

    private void Alert(IReadOnlyList<MailEntry> mail)
    {
        if (!Chosen.Alerts || App.InUse || _closing.IsCancellationRequested) return;
        _data.Log($"told about {mail.Count} new");
        _remindedOf = null;
        _alerted = mail.Count == 1 ? mail[0].Unid : null;
        var details = Chosen.AlertDetails;
        if (mail.Count == 1) App.Notify(details ? mail[0].Sender : "New mail", details ? mail[0].Subject == "" ? "(no subject)" : mail[0].Subject : "1 new message");
        else App.Notify($"{mail.Count} new messages", details ? string.Join("\n", mail.Take(3).Select(m => $"{m.Sender}: {m.Subject}")) : "");
    }

    /// <summary>Goes to the message a notification was about, or to the inbox when it was about several.</summary>
    public async void OpenAlerted()
    {
        if (_remindedOf is { } reminded) { OpenReminded(reminded); return; }
        ShowSide(false);
        var unid = _alerted;
        // A rule may have moved it by now.
        (_folder, _filter) = (unid != null && HomeOf(unid) is { } home ? home : Folder.Inbox, MailFilter.None);
        _wanted = PageSize;
        if (SearchBox.Text != "") SearchBox.Text = "";
        await ReloadAsync();
        if (_rows.FirstOrDefault(r => r.Message.Unid == unid) is not { } row) { if (_shared && _compose == null) await GoBackAsync(); return; }
        Messages.ScrollIntoView(row);
        Messages.SelectedItem = row;
    }

    // ---- finding

    private void OnClearSearch(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    private async void OnFind(object sender, ExecutedRoutedEventArgs e)
    {
        CloseMenu();
        if (_inCalendar) { Calendar.Find(); return; }
        if (_shared && PaneOpen) await GoBackAsync();
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    // ---- reading

    private async void OnSelect(object sender, SelectionChangedEventArgs e)
    {
        if (_filling) return;
        if (WantsPicking || (IsPicking && Messages.SelectedItems.Count > 0 && Keyboard.Modifiers != ModifierKeys.None && _shared)) { await PickAsync(); return; }
        EndPicking();
        if (Messages.SelectedItem is not MailRow { Message: var message } || (message.Unid == _open?.Unid && Reader.IsVisible)) return;
        await CloseComposeAsync();
        if (Messages.SelectedItem is not MailRow { Message: var still } || still.Unid != message.Unid) return;
        if (_folder == Folder.Drafts && SearchBox.Text == "") { await OpenDraftAsync(message); return; }
        await OpenAsync(message);
    }

    private async Task OpenAsync(StoredMessage message)
    {
        (_open, _shown, _pictures) = (message, null, Chosen.AlwaysShowPictures);
        ReadSubject.Text = message.Subject == "" ? "(no subject)" : message.Subject;
        ShowSender(new Person(message.Sender, ""));
        ReadDate.Text = When(message.Date.LocalDateTime);
        ReadTo.Inlines.Clear();
        Files.ItemsSource = null;
        // The browser still has the last message, and keeps it until the next one is painted.
        _view.Forget();
        SayInBody("");
        PicturesBar.Visibility = Visibility.Collapsed;
        Start.Visibility = Visibility.Collapsed;
        Reader.Visibility = Visibility.Visible;
        Arrange();
        ShowActions();
        await ShowOpenAsync();
        _ = MarkReadAsync(message);
    }

    private async Task MarkReadAsync(StoredMessage message)
    {
        if (!message.Unread || _shown == null || Chosen.ReadWhen == ReadWhen.WhenIChoose) return;
        if (Chosen.ReadWhen != ReadWhen.AtOnce) await Task.Delay(ReadAfter);
        if (_open?.Unid == message.Unid && _open.Unread) await SetUnreadAsync(message.Unid, false);
    }

    private static string When(DateTime date) =>
        (date.Date == DateTime.Today ? "Today " : date.Date == DateTime.Today.AddDays(-1) ? "Yesterday " : date.ToString("D", CultureInfo.CurrentCulture) + " ") + date.ToString("t", CultureInfo.CurrentCulture);

    /// <summary>Lists people by name. Pointing at a name shows the address.</summary>
    private void AddPeople(string label, IReadOnlyList<Person> people)
    {
        if (people.Count == 0) return;
        if (ReadTo.Inlines.Count > 0) ReadTo.Inlines.Add(new LineBreak());
        ReadTo.Inlines.Add(label + " ");
        for (var i = 0; i < Math.Min(people.Count, NamesShown); i++)
        {
            if (i > 0) ReadTo.Inlines.Add(", ");
            ReadTo.Inlines.Add(new Italic(NameOf(people[i])));
        }
        if (people.Count > NamesShown)
            ReadTo.Inlines.Add(new Run($" and {people.Count - NamesShown} more") { ToolTip = string.Join("\n", people.Skip(NamesShown).Select(p => p.Name)) });
    }

    /// <summary>Sent mail is listed as "To" someone, which is said again below.</summary>
    private void ShowSender(Person sender)
    {
        ReadFrom.Inlines.Clear();
        var name = NameOf(sender);
        name.FontWeight = FontWeights.SemiBold;
        if (Home != Folder.Sent) ReadFrom.Inlines.Add(new Run("From: "));
        ReadFrom.Inlines.Add(name);
    }

    private static Run NameOf(Person person)
    {
        var name = new Run(person.Name) { ToolTip = About(person) };
        name.SetResourceReference(TextElement.ForegroundProperty, "Accent");
        return name;
    }

    private static string About(Person person) => person.Address == "" ? person.Name + "\nNo email address on this message" : person.Name == person.Address ? person.Address : person.Name + "\n" + person.Address;

    /// <summary>Fills in names for people known only by address.</summary>
    private IReadOnlyList<Person> WithNames(IReadOnlyList<Person> people)
    {
        var names = _store.NamesOf(people.Where(p => p.Name == "" || p.Name.Contains('@')).Select(p => p.Address));
        return people.Select(p => p.Name == "" || p.Name.Contains('@') ? p with { Name = names.GetValueOrDefault(p.Address, p.Address) } : p).ToList();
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
            catch (DominoException e)
            {
                if (unid == _open?.Unid) SayInBody(e.IsGone ? "This message isn't on Domino any more. It was deleted somewhere else." : e.Message);
                if (e.IsGone) _sync.Refresh();
                return;
            }
            finally { if (_fetching == unid) _fetching = null; }
        }
        if (unid != _open?.Unid) return;
        var stored = content;
        content = await Task.Run(() => _store.WithAddresses(stored));
        var (to, cc, bcc) = await Task.Run(() => (WithNames(MessageParser.Names(content.To)), WithNames(MessageParser.Names(content.Cc)), WithNames(MessageParser.Names(content.Bcc))));
        if (unid != _open?.Unid) return;
        _shown = content;
        if (Home != Folder.Sent && MessageParser.Names(content.FromAddress).FirstOrDefault() is { } sender) ShowSender(sender with { Name = _open.Sender });
        ReadTo.Inlines.Clear();
        AddPeople("To:", to);
        AddPeople("Cc:", cc);
        AddPeople("Bcc:", bcc);
        Files.ItemsSource = content.Attachments;
        ShowPage();
        if (MessageParser.LacksPictures(content)) await FetchPicturesAsync(unid, stored);
    }

    /// <summary>Only for messages someone opens, and once each. The text is already on show, so a failure costs only the pictures.</summary>
    private async Task FetchPicturesAsync(string unid, MessageContent content)
    {
        try { content = await Task.Run(() => _domino.PicturesAsync(unid, content, _closing.Token)); }
        catch (OperationCanceledException) { return; }
        catch (DominoException e) { _data.Log($"pictures not fetched: {e.Problem}"); return; }
        await Task.Run(() => _store.SaveContent(unid, content));
        if (unid != _open?.Unid || _shown == null) return;
        _shown = _shown with { Html = content.Html };
        ShowPage();
    }

    private void ShowPage()
    {
        if (!_canShow || _shown == null) return;
        if (_shown is { Html: "", Text: "" }) { PicturesBar.Visibility = Visibility.Collapsed; _view.Forget(); SayInBody("This message has no text."); return; }
        var page = MessagePage.Build(_shown, App.PageColors, _pictures);
        PicturesBar.Visibility = page.HasHiddenPictures ? Visibility.Visible : Visibility.Collapsed;
        // It has to be somewhere to paint, but not in sight yet. A message on show already stays until its new page is ready.
        if (BodyNote.Visibility == Visibility.Visible) (Browser.Margin, Browser.Visibility) = (OutOfSight, Visibility.Visible);
        _view.Show(page, _pictures);
    }

    /// <summary>Shows a note in place of the message. The browser is hidden, since it draws over everything else.</summary>
    private void SayInBody(string? note)
    {
        BodyNoteText.Text = note ?? "";
        BodyNote.Visibility = note == null ? Visibility.Collapsed : Visibility.Visible;
        (Browser.Margin, Browser.Visibility) = note == null ? (default, Visibility.Visible) : (OutOfSight, Visibility.Hidden);
    }

    private void OnShowPictures(object sender, RoutedEventArgs e)
    {
        _pictures = true;
        ShowPage();
    }

    private void CloseMessage()
    {
        (_open, _shown) = (null, null);
        Reader.Visibility = Visibility.Hidden;
        Start.Visibility = Visibility.Visible;
        Arrange();
    }

    // ---- changes

    /// <summary>The list the open message is in. In search results and Flagged that isn't the folder on show.</summary>
    private Folder? Home => _open == null ? null : Listed ?? HomeOf(_open.Unid);

    private Folder? HomeOf(string unid) => _store.FoldersOf(unid).Select(id => new[] { Folder.Inbox, Folder.Sent, Folder.Drafts }.FirstOrDefault(f => f.Id == id) ?? SyncEngine.Folders(_store).FirstOrDefault(f => f.Id == id)).FirstOrDefault(f => f != null);

    private void ShowActions()
    {
        var (home, trash) = (Home, Home == Folder.Trash);
        PutBackButton.Visibility = When(trash);
        ReplyButton.Visibility = ReplyAllButton.Visibility = ForwardButton.Visibility = FlagButton.Visibility = DeleteButton.Visibility = When(!trash);
        UnreadButton.Visibility = MoveButton.Visibility = When(!trash && home != Folder.Sent && home != Folder.Drafts);
        FlagIcon.Filled = _open is { Flagged: true };
        FlagButton.SetResourceReference(ForegroundProperty, FlagIcon.Filled ? "Flag" : "Text");
        UnreadIcon.Data = (Geometry)FindResource(_open is { Unread: true } ? "IconRead" : "IconUnread");
        Name(UnreadButton, _open is { Unread: true } ? "Mark read" : "Mark unread", "U");
        Name(FlagButton, FlagIcon.Filled ? "Remove flag" : "Flag", "S");

        static void Name(Button button, string name, string key)
        {
            button.ToolTip = $"{name} ({key})";
            AutomationProperties.SetName(button, name);
        }
    }

    private async void OnMessageKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (IsPicking && PickedAction(e.Key) is { } many)
        {
            e.Handled = true;
            await many();
        }
        if (_open == null) return;
        var home = Home;
        if (home == Folder.Trash) return;
        var sent = home == Folder.Sent;
        Func<Task>? action = e.Key switch
        {
            Key.R => () => ReplyAsync(false),
            Key.A => () => ReplyAsync(true),
            Key.F => ForwardAsync,
            Key.S => ToggleFlagAsync,
            Key.U when !sent => () => SetUnreadAsync(_open.Unid, !_open.Unread),
            Key.M when !sent => () => { ShowPlaces(); return Task.CompletedTask; },
            Key.Delete => DeleteAsync,
            _ => null
        };
        if (action == null) return;
        e.Handled = true;
        await action();
    }

    private async void OnToggleUnread(object sender, RoutedEventArgs e) { if (_open != null) await SetUnreadAsync(_open.Unid, !_open.Unread); }
    private async void OnToggleFlag(object sender, RoutedEventArgs e) => await ToggleFlagAsync();
    private async void OnDelete(object sender, RoutedEventArgs e) => await DeleteAsync();
    private void OnMove(object sender, RoutedEventArgs e) => ShowPlaces();

    private Task SetUnreadAsync(string unid, bool unread) => TryAsync(() => _sync.SetUnreadAsync([unid], unread, _closing.Token));

    private async Task ToggleFlagAsync()
    {
        if (_open is { } message) await TryAsync(() => _sync.SetFlaggedAsync([message.Unid], !message.Flagged, _closing.Token));
    }

    /// <summary>A menu is a window of its own, so it can lie over the message, and the arrow keys work in it.</summary>
    private void ShowPlaces()
    {
        if (_open is { } message && Home is { } home) ShowPlaces(MoveButton, home, to => MoveAsync(message, home, to));
    }

    private void ShowPlaces(Button from, Folder? home, Func<Folder, Task> move)
    {
        ShowMenu(from, (menu, button) => new(button.Width - menu.Width, button.Height), Places(home, move));
    }

    private List<object> Places(Folder? home, Func<Folder, Task> move)
    {
        var items = SyncEngine.Folders(_store).Prepend(Folder.Inbox).Where(f => f != home)
            .Select(f => (object)Item(f.Name, f == Folder.Inbox ? "Inbox" : "Folder", async () => await move(f))).ToList();
        items.Add(new Separator());
        items.Add(Item("New folder", "Plus", async () => { if (NewFolder() is { } made) await move(made); }));
        return items;
    }

    private Task MoveAsync(StoredMessage message, Folder from, Folder to) =>
        LeaveListAsync(message, () => _sync.MoveAsync([message.Unid], from, to, _closing.Token), $"Moved to {to.Name}", () => _sync.MoveAsync([message.Unid], to, from, _closing.Token));

    internal static MenuItem Item(string text, string? icon, Action chosen)
    {
        // A text block, because a header given as text would take an underscore for a shortcut key.
        var item = new MenuItem { Header = new TextBlock { Text = text }, Icon = icon == null ? null : new Icon { Data = (Geometry)Application.Current.FindResource("Icon" + icon) } };
        AutomationProperties.SetName(item, text);
        item.Click += (_, _) => chosen();
        return item;
    }

    /// <summary>Opens a menu at a place worked out from the sizes of the menu and of what it belongs to. Left to itself, Windows picks the side by a system setting.</summary>
    internal static void ShowMenu(FrameworkElement from, Func<Size, Size, Point> place, IEnumerable<object> items)
    {
        var menu = new ContextMenu { PlacementTarget = from, Placement = PlacementMode.Custom, CustomPopupPlacementCallback = (menu, target, _) => [new(place(menu, target), PopupPrimaryAxis.None)], ItemsSource = items, FontSize = 14 };
        menu.SetResourceReference(BackgroundProperty, "Raised");
        menu.SetResourceReference(BorderBrushProperty, "Line");
        menu.IsOpen = true;
    }

    private void OnNewFolder(object sender, RoutedEventArgs e)
    {
        _moving = false;
        if (NewFolder() is not null && !_moving) ShowToast("Folder created", null);
    }

    /// <summary>Asks for a name and makes the folder. Null when that didn't happen, or Domino hasn't listed it yet.</summary>
    private Folder? NewFolder()
    {
        CloseMenu();
        Folder? made = null;
        var (exists, asked) = (false, false);
        var window = new FolderWindow(this, "New folder", "Create folder", "", async choice =>
        {
            if (!exists)
            {
                if (SyncEngine.FolderNameProblem(choice.Name, SyncEngine.Folders(_store)) is { } problem) return new(problem);
                try { made = await Task.Run(() => _sync.CreateFolderAsync(choice.Name, _closing.Token)); exists = true; }
                catch (OperationCanceledException) { return null; }
                catch (DominoException e) { return new("The folder was not made. " + e.Message); }
            }
            asked = choice.Rules is { Rules.Count: > 0 };
            return made != null && choice.Rules is { Rules.Count: > 0 } ? SaveRules(made, choice) : null;
        }, RulesFor(null));
        window.ShowDialog();
        if (exists && made == null) ShowToast(asked ? "Folder created. Domino hasn't listed it yet, so add its rules in a minute." : "Folder created", null);
        return made;
    }

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        CloseMenu();
        var signature = _data.Signature;
        var window = new SettingsWindow(this, _data, _account)
        {
            PersonName = _store.NamesOf([OutgoingMail.BareAddress(_account.Email)]).Values.FirstOrDefault() ?? _account.User,
            UpdatePassword = UpdatePasswordAsync, FreshCopy = StartOver
        };
        window.ShowDialog();
        if (window.UpdateWanted) { Update(); return; }
        if (_data.Signature != signature && (Chosen.SignReplies || !_isReply)) _compose?.ReplaceSignature(signature, _data.Signature);
        if (_compose != null) _compose.CheckSpelling = Chosen.CheckSpelling;
        if (window.SignOutWanted) SignOut();
    }

    /// <summary>Tries the new password once, so a typing mistake can't lock the account, and keeps it only if Domino takes it.</summary>
    private async Task<string?> UpdatePasswordAsync(string password)
    {
        using var trial = new DominoClient(new Uri(_account.Server), _account.User, password);
        try
        {
            await Task.Run(() => trial.SignInAsync(_closing.Token));
            PasswordStore.Save(_account, password);
        }
        catch (OperationCanceledException) { return null; }
        catch (DominoException e) { return e.Message; }
        catch (Win32Exception e) { return "Windows could not save your password. " + e.Message; }
        _domino.UsePassword(password);
        _sync.Refresh();
        return null;
    }

    private async void StartOver()
    {
        CloseMessage();
        await Task.Run(_store.StartOver);
        _synced = false;
        _sync.Refresh();
        await ReloadAsync();
    }

    private async Task DeleteAsync()
    {
        if (_open is not { } message || Home is not { } home || !AskToDelete(1)) return;
        await LeaveListAsync(message, () => _sync.DeleteAsync([message.Unid], home, _closing.Token), "Moved to Trash", () => _sync.RestoreAsync([message.Unid], home, _closing.Token));
    }

    /// <summary>Takes a message off the list, opens the one after it, and offers to undo.</summary>
    private async Task LeaveListAsync(StoredMessage message, Func<Task> change, string done, Func<Task> undo)
    {
        // The next message is opened before this one goes, so a reload in between can't lose the place.
        var at = _rows.ToList().FindIndex(r => r.Message.Unid == message.Unid);
        var next = at < 0 || !Chosen.OpenNext ? null : at + 1 < _rows.Count ? _rows[at + 1] : at > 0 ? _rows[at - 1] : null;
        CloseMessage();
        if (next != null)
        {
            Messages.SelectedItem = next;
            Messages.UpdateLayout();
            (Messages.ItemContainerGenerator.ContainerFromItem(next) as ListBoxItem)?.Focus();
        }
        ShowToast(done, undo);
        var changing = TryAsync(change);
        await ReloadAsync();
        if (!await changing && _undo == undo) HideToast();
    }

    /// <summary>
    /// Makes a change. The local copy is changed before this first waits, so a reload right after
    /// calling it already shows the result. False, with the reason on show, when Domino didn't make it.
    /// </summary>
    private async Task<bool> TryAsync(Func<Task> change, string failed = "That change was not made.")
    {
        try { await change(); return true; }
        catch (OperationCanceledException) { return false; }
        catch (DominoException e)
        {
            Show(new SyncStatus(SyncState.Offline, (failed + " " + e.Message).Trim()));
            return false;
        }
    }

    private void ShowToast(string text, Func<Task>? undo, TimeSpan? time = null)
    {
        _toastTimer.Interval = time ?? UndoFor;
        _undo = undo;
        UndoButton.Visibility = undo == null ? Visibility.Collapsed : Visibility.Visible;
        ToastText.Text = text;
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
        CommandManager.InvalidateRequerySuggested();
    }

    private void HideToast()
    {
        _undo = null;
        _toastTimer.Stop();
        Toast.Visibility = Visibility.Collapsed;
    }

    private void CanUndo(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = _undo != null;

    private async void OnPutBack(object sender, RoutedEventArgs e)
    {
        if (_open is not { } message) return;
        CloseMessage();
        if (await TryAsync(() => _sync.PutBackAsync([message.Unid], _closing.Token))) ShowToast("Put back", null);
    }

    private async void OnUndo(object sender, ExecutedRoutedEventArgs e)
    {
        if (_undo is not { } undo) return;
        HideToast();
        await TryAsync(undo);
    }

    private async void OnFile(object sender, RoutedEventArgs e)
    {
        if (_open == null || sender is not Button { DataContext: string name } button) return;
        var unid = _open.Unid;
        var choice = Attachment.CanOpen(name) ? FileWindow.Ask(this, name) : FileChoice.Download;
        if (choice == FileChoice.Open) await OpenFileAsync(unid, name, button);
        if (choice == FileChoice.Download) await SaveFileAsync(unid, name, button);
    }

    /// <summary>Opens a copy in the app Windows has for it. Only for the kinds of file that Attachment allows.</summary>
    private async Task OpenFileAsync(string unid, string name, Button button)
    {
        button.IsEnabled = false;
        Status.Text = "Opening " + name;
        try
        {
            var file = await Task.Run(() => _domino.AttachmentAsync(unid, name, _closing.Token));
            if (!Attachment.IsWhatItSays(name, file)) { Show(new SyncStatus(SyncState.Offline, $"{name} was not opened, because it isn't the kind of file its name says. Be careful with it.")); return; }
            var path = await Task.Run(() => _data.SaveToOpen(name, file));
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            Status.Text = "";
        }
        catch (OperationCanceledException) { }
        catch (Win32Exception) { Show(new SyncStatus(SyncState.Offline, $"Windows has no app that opens {name}. You can download it instead.")); }
        catch (Exception problem) when (problem is DominoException or IOException or UnauthorizedAccessException) { Show(new SyncStatus(SyncState.Offline, "The file was not opened. " + problem.Message)); }
        finally { button.IsEnabled = true; }
    }

    private async Task SaveFileAsync(string unid, string name, Button button)
    {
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

    private async void SignOut()
    {
        if (MessageBox.Show(this, "Sign out of ACMail? This removes your password and the copy of your mail from this computer. Your mail on Domino is not affected, and the server address is remembered.",
                "Sign out", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        SettingsButton.IsEnabled = false;
        if (!await FinishWritingAsync()) { SettingsButton.IsEnabled = true; return; }
        _leaving = true;
        _closing.Cancel();
        await _syncing;
        App.ShowSetup(_data.SignOut(_account), null);
    }
}
