using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using ACMail.Core;

namespace ACMail.App;

public partial class MainWindow : Window
{
    private const int PageSize = 200;

    private readonly DataFolder _data;
    private readonly Account _account;
    private readonly DominoClient _domino;
    private readonly MailStore _store;
    private readonly CancellationTokenSource _closing = new();
    private readonly ObservableCollection<StoredMessage> _rows = [];
    private Task _syncing = Task.CompletedTask;
    private int _wanted = PageSize, _loads;
    private string? _open, _fetching;
    private bool _synced, _filling;

    public MainWindow(DataFolder data, Account account, DominoClient domino)
    {
        InitializeComponent();
        (_data, _account, _domino) = (data, account, domino);
        _store = data.OpenMail();
        Messages.ItemsSource = _rows;
        Loaded += async (_, _) =>
        {
            await ReloadAsync();
            _syncing = SyncAsync();
        };
        Closed += async (_, _) =>
        {
            _closing.Cancel();
            await _syncing;
            _domino.Dispose();
        };
    }

    private async Task SyncAsync()
    {
        var sync = new SyncEngine(_domino, _store, _data.Log);
        sync.StatusChanged += status => Dispatcher.InvokeAsync(() => Show(status));
        sync.MailChanged += () => Dispatcher.InvokeAsync(async () => { await ReloadAsync(); await ShowOpenAsync(); });
        try { await Task.Run(() => sync.RunAsync(_closing.Token)); }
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

    /// <summary>Loads the rows on show from the local copy, touching the list only when they differ.</summary>
    private async Task ReloadAsync()
    {
        var load = ++_loads;
        var (typed, wanted) = (SearchBox.Text, _wanted);
        var rows = await Task.Run(() => string.IsNullOrWhiteSpace(typed) ? _store.List(0, wanted) : _store.Search(typed, 0, wanted));
        if (load != _loads) return;
        if (!rows.SequenceEqual(_rows))
        {
            _filling = true;
            var same = 0;
            while (same < rows.Count && same < _rows.Count && rows[same].Unid == _rows[same].Unid) { if (rows[same] != _rows[same]) _rows[same] = rows[same]; same++; }
            while (_rows.Count > same) _rows.RemoveAt(_rows.Count - 1);
            foreach (var row in rows.Skip(same)) _rows.Add(row);
            Messages.SelectedItem = _rows.FirstOrDefault(r => r.Unid == _open);
            _filling = false;
        }
        ShowListNote();
    }

    private void ShowListNote() => ListNote.Text = _rows.Count > 0 ? ""
        : !string.IsNullOrWhiteSpace(SearchBox.Text) ? "No mail matches. Try fewer words, or part of a name."
        : _synced ? "Your inbox is empty." : "Getting your mail.";

    private async void OnSelect(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || Messages.SelectedItem is not StoredMessage message) return;
        _open = message.Unid;
        ReadText.Text = "";
        ReadScroll.ScrollToTop();
        ReadSubject.Text = message.Subject == "" ? "(no subject)" : message.Subject;
        ReadFrom.Text = message.Sender;
        ReadDate.Text = message.Date.ToLocalTime().ToString("f", CultureInfo.CurrentCulture);
        ReaderNote.Visibility = Visibility.Collapsed;
        Reader.Visibility = Visibility.Visible;
        await ShowOpenAsync();
    }

    private async Task ShowOpenAsync()
    {
        if (_open is not { } unid) return;
        var content = await Task.Run(() => _store.Content(unid));
        var missing = "Getting this message.";
        if (content == null && _fetching != unid)
        {
            // Older mail is only downloaded when it is opened.
            _fetching = unid;
            if (unid == _open) ReadText.Text = missing;
            try
            {
                content = await Task.Run(() => _domino.MessageAsync(unid, _closing.Token));
                await Task.Run(() => _store.SaveContent(unid, content));
            }
            catch (OperationCanceledException) { return; }
            catch (DominoException e) { missing = e.Message; }
            finally { if (_fetching == unid) _fetching = null; }
        }
        if (unid != _open) return;
        ReadTo.Text = content == null ? "" : "To " + content.To + (content.Cc == "" ? "" : ", cc " + content.Cc);
        ReadFiles.Text = content?.Attachments.Count > 0 ? "Files: " + string.Join(", ", content.Attachments) : "";
        var text = content == null ? missing : content.Text == "" ? "This message has no text." : content.Text;
        if (ReadText.Text != text) ReadText.Text = text;
    }

    private async void OnSearch(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text == "" ? Visibility.Visible : Visibility.Collapsed;
        _wanted = PageSize;
        await ReloadAsync();
    }

    private async void OnScroll(object sender, ScrollChangedEventArgs e)
    {
        if (_filling || _rows.Count < _wanted || e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 20) return;
        _wanted += PageSize;
        await ReloadAsync();
    }

    private void OnFind(object sender, ExecutedRoutedEventArgs e)
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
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

/// <summary>Today as a time, this week as a day, older as a date.</summary>
public sealed class MailTime : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var date = ((DateTimeOffset)value).LocalDateTime;
        var format = date.Date == DateTime.Today ? "t" : date > DateTime.Today.AddDays(-6) && date < DateTime.Now ? "ddd" : date.Year == DateTime.Today.Year ? "MMM d" : "d";
        return date.ToString(format, CultureInfo.CurrentCulture);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
