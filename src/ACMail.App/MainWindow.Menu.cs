using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using ACMail.Core;

namespace ACMail.App;

/// <summary>The menus on a message in the list and on a folder, from the right mouse button or the menu key.</summary>
public partial class MainWindow
{
    /// <summary>Left to itself, the list would select the row, which opens it.</summary>
    private void OnRowRightDown(object sender, MouseButtonEventArgs e)
    {
        // The focus stays where it is as well, since a row that gets it can open too.
        e.Handled = RowOf(sender, e.OriginalSource) != null;
    }

    private static ListBoxItem? RowOf(object list, object source) => source is DependencyObject part ? ItemsControl.ContainerFromElement((ListBox)list, part) as ListBoxItem : null;

    private void OnRowMenu(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
        if (RowOf(sender, e.OriginalSource) is not { DataContext: MailRow { Message: var message } } row) return;
        var among = _picked.Contains(message.Unid);
        List<object> items = [.. among ? ForMany(Picked, Listed) : ForOne(message)];
        // Above Delete, which stays last.
        items.InsertRange(items.FindLastIndex(i => i is Separator) is var last and >= 0 ? last : items.Count,
        [
            new Separator(),
            Choice(among ? "Deselect" : "Select", "", "", () => PickOneAsync(message, !among)),
            Choice("Select all", "", "Ctrl+A", PickAllAsync)
        ]);
        OpenMenu(row, items, e);
    }

    private static void OpenMenu(ListBoxItem row, IEnumerable<object> items, ContextMenuEventArgs e)
    {
        var menu = new ContextMenu { ItemsSource = items, FontSize = 14, PlacementTarget = row, Placement = e.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint };
        menu.SetResourceReference(BackgroundProperty, "Raised");
        menu.SetResourceReference(BorderBrushProperty, "Line");
        // Outlined while the menu is open, since it may not be the one on show.
        row.Tag = "menu";
        menu.Closed += (_, _) => row.Tag = null;
        menu.IsOpen = true;
    }

    private void OnFolderMenu(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
        if (RowOf(sender, e.OriginalSource) is not { DataContext: FolderRow { Folder: var folder } } row || folder.Id == _deleting) return;
        OpenMenu(row,
        [
            Choice("Rename", "Write", "", () => RenameFolderAsync(folder)),
            new Separator(),
            DeleteChoice("", () => DeleteFolderAsync(folder))
        ], e);
    }

    /// <summary>The folder that is being deleted, which can take a while when it holds a lot.</summary>
    private string? _deleting;

    private async Task RenameFolderAsync(Folder folder)
    {
        CloseMenu();
        Folder? renamed = null;
        new FolderNameWindow(this, "Rename folder", "Rename", folder.Name, async name =>
        {
            if (name == folder.Name) return null;
            if (SyncEngine.FolderNameProblem(name, SyncEngine.Folders(_store).Where(f => f.Id != folder.Id)) is { } problem) return problem;
            try { renamed = await Task.Run(() => _sync.RenameFolderAsync(folder, name, _closing.Token)); return null; }
            catch (OperationCanceledException) { return null; }
            catch (DominoException e) { return "The folder was not renamed. " + e.Message; }
        }).ShowDialog();
        if (renamed == null) return;
        if (_folder.Id == folder.Id) _folder = renamed;
        ShowToast($"Renamed to {renamed.Name}", null);
        await ReloadAsync();
    }

    private async Task DeleteFolderAsync(Folder folder)
    {
        CloseMenu();
        if (_deleting != null || !ConfirmWindow.Ask(this, $"Delete the folder {folder.Name}?", "Any mail in it moves to your inbox.", "Delete")) return;
        _deleting = folder.Id;
        ShowToast($"Deleting {folder.Name}...", null, TimeSpan.FromMinutes(10));
        var deleted = await TryAsync(() => Task.Run(() => _sync.DeleteFolderAsync(folder, _closing.Token)), "The folder was not deleted.");
        _deleting = null;
        if (!deleted) { HideToast(); return; }
        ShowToast($"{folder.Name} deleted", null);
        if (_folder.Id != folder.Id) return;
        _folder = Folder.Inbox;
        CloseMessage();
        await ReloadAsync();
    }

    private List<object> ForOne(StoredMessage message)
    {
        var home = Listed ?? HomeOf(message.Unid);
        if (home == Folder.Drafts)
        {
            List<object> draft = [Choice("Open", "Drafts", "", () => { Messages.SelectedItem = RowFor(message); return Task.CompletedTask; })];
            if (!IsLocal(message)) draft.AddRange([new Separator(), DeleteChoice("", () => DeleteAsync([message]))]);
            return draft;
        }
        if (home == Folder.Trash) return ForMany([message], home);
        return
        [
            Choice("Reply", "Reply", "R", () => AnswerAsync(message, () => ReplyAsync(false))),
            Choice("Reply all", "ReplyAll", "A", () => AnswerAsync(message, () => ReplyAsync(true))),
            Choice("Forward", "Forward", "F", () => AnswerAsync(message, ForwardAsync)),
            new Separator(),
            .. ForMany([message], home)
        ];
    }

    private List<object> ForMany(IReadOnlyList<StoredMessage> messages, Folder? home)
    {
        if (home == Folder.Trash) return [Choice("Put back", "Inbox", "", () => PutBackAsync(messages))];
        // The open message goes the usual way, which opens the one after it.
        var open = messages.Count == 1 && messages[0].Unid == _open?.Unid;
        var (read, flag) = (messages.Any(m => m.Unread), messages.Any(m => !m.Flagged));
        List<object> items = [];
        if (!IsOwn(home)) items.Add(Choice(read ? "Mark read" : "Mark unread", read ? "Read" : "Unread", "U", () => MarkAsync(messages)));
        items.Add(Choice(flag ? "Flag" : "Remove flag", "Flagged", "S", () => FlagAsync(messages)));
        if (!IsOwn(home))
        {
            var places = Choice("Move to", "Move", "", () => Task.CompletedTask);
            places.ItemsSource = Places(home, to => open ? MoveAsync(messages[0], home!, to) : MoveAsync(messages, to));
            items.Add(places);
        }
        items.Add(new Separator());
        items.Add(DeleteChoice("Del", () => open ? DeleteAsync() : DeleteAsync(messages)));
        return items;
    }

    private static MenuItem Choice(string name, string icon, string key, Func<Task> chosen)
    {
        var item = Item(name, icon == "" ? null : icon, async () => await chosen());
        item.InputGestureText = key;
        return item;
    }

    private static MenuItem DeleteChoice(string key, Func<Task> chosen)
    {
        var item = Choice("Delete", "Trash", key, chosen);
        // On the parts, since the menu's own look sets the color of the item.
        ((TextBlock)item.Header).SetResourceReference(TextBlock.ForegroundProperty, "Bad");
        ((FrameworkElement)item.Icon).SetResourceReference(ForegroundProperty, "Bad");
        return item;
    }

    private MailRow? RowFor(StoredMessage message) => _rows.FirstOrDefault(r => r.Message.Unid == message.Unid);

    /// <summary>Opens the message, since an answer is written under it, and answers it once it is here.</summary>
    private async Task AnswerAsync(StoredMessage message, Func<Task> answer)
    {
        if (_open?.Unid != message.Unid)
        {
            await CloseComposeAsync();
            if (RowFor(message) is not { } row) return;
            EndPicking();
            _filling = true;
            Messages.SelectedItem = row;
            _filling = false;
            await OpenAsync(row.Message);
        }
        if (_open?.Unid == message.Unid && _shown != null) await answer();
    }
}
