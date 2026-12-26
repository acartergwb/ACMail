using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using ACMail.Core;

namespace ACMail.App;

/// <summary>Several messages picked in the list, and what can be done to all of them.</summary>
public partial class MainWindow
{
    /// <summary>The ids of the picked messages. Empty while one message is open, or none.</summary>
    private HashSet<string> _picked = [];

    private bool IsPicking => _picked.Count > 0;

    private static string Count(int count) => count == 1 ? "1 message" : count.ToString("N0", CultureInfo.CurrentCulture) + " messages";

    private List<StoredMessage> Picked => _rows.Select(r => r.Message).Where(m => _picked.Contains(m.Unid)).ToList();

    /// <summary>The folder that everything in the list is in. Null for search results and Flagged, which mix several.</summary>
    private Folder? Listed => SearchBox.Text == "" && _folder != MailStore.Flagged ? _folder : null;

    /// <summary>Mail from the person, which isn't read or unread, and isn't filed.</summary>
    private static bool IsOwn(Folder? folder) => folder == Folder.Sent || folder == Folder.Drafts;

    /// <summary>True when this selection is of several messages, not one to open. Where a message would cover the list, holding Ctrl or Shift is enough.</summary>
    private bool WantsPicking => Messages.SelectedItems.Count > 1 || (Messages.SelectedItems.Count == 1 && _shared && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0);

    private async Task PickAsync()
    {
        await CloseComposeAsync();
        if (!WantsPicking && !IsPicking) return;
        _picked = Messages.SelectedItems.Cast<MailRow>().Select(r => r.Message.Unid).ToHashSet();
        if (_open != null) CloseMessage();
        ShowPicked();
    }

    private void EndPicking()
    {
        if (!IsPicking) return;
        _picked = [];
        ShowPicked();
    }

    private void OnClearPicked(object sender, RoutedEventArgs e) => Messages.UnselectAll();

    /// <summary>From anywhere in the window. A box that is being typed in selects its own text before this is asked.</summary>
    private void CanPickAll(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = !_inCalendar && ListPart.Visibility == Visibility.Visible && _compose == null && _rows.Count > 0;
        e.ContinueRouting = !e.CanExecute;
    }

    private async void OnPickAll(object sender, ExecutedRoutedEventArgs e)
    {
        CloseMenu();
        await PickAllAsync();
    }

    /// <summary>For the lists of folders and the search box, which keep the key to themselves. An empty box has no text to select.</summary>
    private void OnPickAllKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.A || Keyboard.Modifiers != ModifierKeys.Control || (sender == SearchBox && SearchBox.Text != "")) return;
        e.Handled = true;
        ApplicationCommands.SelectAll.Execute(null, this);
    }

    /// <summary>Everything in the list, not only the part that has been scrolled to.</summary>
    private async Task PickAllAsync()
    {
        _wanted = WholeList;
        if (IsFetched(_folder) && SearchBox.Text == "" && !_wholeLists.Contains(_folder.Id)) await FetchListAsync(0, true); else await ReloadAsync();
        await PickTheseAsync(_rows.Select(r => r.Message.Unid).ToHashSet());
    }

    private Task PickOneAsync(StoredMessage message, bool on) => PickTheseAsync(on ? [.. _picked, message.Unid] : _picked.Where(u => u != message.Unid).ToHashSet());

    private async Task PickTheseAsync(HashSet<string> unids)
    {
        await CloseComposeAsync();
        if (_open != null) CloseMessage();
        _picked = unids;
        _filling = true;
        KeepPicked();
        _filling = false;
    }

    /// <summary>Puts the selection back after the list was filled again, without the messages that left it.</summary>
    private void KeepPicked()
    {
        var rows = _rows.Where(r => _picked.Contains(r.Message.Unid)).ToList();
        Messages.Pick(rows);
        _picked = rows.Select(r => r.Message.Unid).ToHashSet();
        ShowPicked();
    }

    private void ShowPicked()
    {
        PickBar.Visibility = When(IsPicking);
        SearchLine.Visibility = IsPicking ? Visibility.Hidden : Visibility.Visible;
        PickedNote.Visibility = When(IsPicking);
        if (Reader.Visibility != Visibility.Visible && ComposeSlot.Visibility != Visibility.Visible) Start.Visibility = When(!IsPicking);
        if (!IsPicking) return;
        var picked = Picked;
        PickCount.Text = picked.Count.ToString("N0", CultureInfo.CurrentCulture) + " selected";
        PickedText.Text = Count(picked.Count) + " selected";
        var (trash, own) = (Listed == Folder.Trash, IsOwn(Listed));
        PickPutBack.Visibility = When(trash);
        PickFlag.Visibility = PickDelete.Visibility = When(!trash);
        PickUnread.Visibility = PickMove.Visibility = When(!trash && !own);
        var (read, flag) = (picked.Any(m => m.Unread), picked.Any(m => !m.Flagged));
        PickUnreadIcon.Data = (Geometry)FindResource(read ? "IconRead" : "IconUnread");
        PickFlagIcon.Filled = !flag;
        PickFlag.SetResourceReference(ForegroundProperty, flag ? "Text" : "Flag");
        Label(PickUnread, read ? "Mark read" : "Mark unread", "U");
        Label(PickFlag, flag ? "Flag" : "Remove flag", "S");
    }

    private static void Label(System.Windows.Controls.Button button, string name, string key)
    {
        button.ToolTip = $"{name} ({key})";
        AutomationProperties.SetName(button, name);
    }

    private Func<Task>? PickedAction(Key key)
    {
        var (trash, own) = (Listed == Folder.Trash, IsOwn(Listed));
        return key switch
        {
            Key.U when !trash && !own => () => MarkAsync(Picked),
            Key.S when !trash => () => FlagAsync(Picked),
            Key.M when !trash && !own => () => { ShowPickedPlaces(); return Task.CompletedTask; },
            Key.Delete when !trash => () => DeleteAsync(Picked),
            _ => null
        };
    }

    private async void OnPickUnread(object sender, RoutedEventArgs e) => await MarkAsync(Picked);
    private async void OnPickFlag(object sender, RoutedEventArgs e) => await FlagAsync(Picked);
    private void OnPickMove(object sender, RoutedEventArgs e) => ShowPickedPlaces();
    private async void OnPickDelete(object sender, RoutedEventArgs e) => await DeleteAsync(Picked);

    /// <summary>All read if any isn't, and otherwise all unread. Only the ones that change are touched, so that Undo is exact.</summary>
    private async Task MarkAsync(IReadOnlyList<StoredMessage> messages)
    {
        var unread = !messages.Any(m => m.Unread);
        var differ = messages.Where(m => m.Unread != unread).Select(m => m.Unid).ToHashSet();
        var unids = (await HomesAsync(messages)).Where(h => !IsOwn(h.Home)).SelectMany(h => h.Unids).Where(differ.Contains).ToList();
        await ChangePickedAsync(unids, () => _sync.SetUnreadAsync(unids, unread, _closing.Token), $"{Count(unids.Count)} marked {(unread ? "unread" : "read")}", () => _sync.SetUnreadAsync(unids, !unread, _closing.Token));
    }

    private async Task FlagAsync(IReadOnlyList<StoredMessage> messages)
    {
        var flagged = messages.Any(m => !m.Flagged);
        var unids = messages.Where(m => m.Flagged != flagged && !IsLocal(m)).Select(m => m.Unid).ToList();
        await ChangePickedAsync(unids, () => _sync.SetFlaggedAsync(unids, flagged, _closing.Token), $"{Count(unids.Count)} {(flagged ? "flagged" : "no longer flagged")}", () => _sync.SetFlaggedAsync(unids, !flagged, _closing.Token));
    }

    private void ShowPickedPlaces() => ShowPlaces(PickMove, Listed, to => MoveAsync(Picked, to));

    private async Task MoveAsync(IReadOnlyList<StoredMessage> messages, Folder to)
    {
        var homes = (await HomesAsync(messages)).Where(h => h.Home != to && !IsOwn(h.Home)).ToList();
        await ChangePickedAsync(homes.SelectMany(h => h.Unids).ToList(), () => EachAsync(homes, h => _sync.MoveAsync(h.Unids, h.Home, to, _closing.Token)),
            $"{Count(homes.Sum(h => h.Unids.Count))} moved to {to.Name}", () => EachAsync(homes, h => _sync.MoveAsync(h.Unids, to, h.Home, _closing.Token)));
    }

    private bool AskToDelete(int count) => count == 1
        ? ConfirmWindow.Ask(this, "Delete this message?", "It goes to Trash, where you can put it back.", "Delete")
        : ConfirmWindow.Ask(this, $"Delete {Count(count)}?", "They go to Trash, where you can put them back.", "Delete");

    private async Task DeleteAsync(IReadOnlyList<StoredMessage> messages)
    {
        var homes = await HomesAsync(messages);
        var count = homes.Sum(h => h.Unids.Count);
        if (count == 0 || !AskToDelete(count)) return;
        await ChangePickedAsync(homes.SelectMany(h => h.Unids).ToList(), () => EachAsync(homes, h => _sync.DeleteAsync(h.Unids, h.Home, _closing.Token)),
            $"{Count(count)} moved to Trash", () => EachAsync(homes, h => _sync.RestoreAsync(h.Unids, h.Home, _closing.Token)));
    }

    private async void OnPickPutBack(object sender, RoutedEventArgs e) => await PutBackAsync(Picked);

    private async Task PutBackAsync(IReadOnlyList<StoredMessage> messages)
    {
        var unids = messages.Select(m => m.Unid).ToList();
        if (unids.Contains(_open?.Unid ?? "")) CloseMessage();
        if (await TryAsync(() => _sync.PutBackAsync(unids, _closing.Token), "Some messages were not put back.")) ShowToast($"{Count(unids.Count)} put back", null);
    }

    private static async Task EachAsync<T>(IEnumerable<T> all, Func<T, Task> change) { foreach (var one in all) await change(one); }

    private async Task ChangePickedAsync(List<string> unids, Func<Task> change, string done, Func<Task> undo)
    {
        if (unids.Count == 0) return;
        ShowToast(done, undo);
        if (!await TryAsync(change, "Some messages were not changed.") && _undo == undo) HideToast();
    }

    private static bool IsLocal(StoredMessage message) => message.Unid.StartsWith(LocalId, StringComparison.Ordinal);

    /// <summary>Messages by the list each is in. Search results and Flagged mix several. A draft that is only on this computer isn't on Domino to be changed.</summary>
    private async Task<List<(Folder Home, List<string> Unids)>> HomesAsync(IReadOnlyList<StoredMessage> messages)
    {
        var unids = messages.Where(m => !IsLocal(m)).Select(m => m.Unid).ToList();
        if (Listed is { } folder) return [(folder, unids)];
        return await Task.Run(() => unids.Select(u => (Unid: u, Home: HomeOf(u))).Where(u => u.Home != null).GroupBy(u => u.Home!).Select(g => (g.Key, g.Select(u => u.Unid).ToList())).ToList());
    }
}
