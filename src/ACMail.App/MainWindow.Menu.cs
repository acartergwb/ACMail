using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using ACMail.Core;

namespace ACMail.App;

/// <summary>The menu on a message in the list, from the right mouse button or the menu key.</summary>
public partial class MainWindow
{
    /// <summary>Left to itself, the list would select the message, which opens it.</summary>
    private void OnRowRightDown(object sender, MouseButtonEventArgs e)
    {
        // The focus stays where it is as well, since a row that gets it can open too.
        e.Handled = RowOf(e.OriginalSource) != null;
    }

    private ListBoxItem? RowOf(object source) => source is DependencyObject part ? ItemsControl.ContainerFromElement(Messages, part) as ListBoxItem : null;

    private void OnRowMenu(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
        if (RowOf(e.OriginalSource) is not { DataContext: MailRow { Message: var message } } row) return;
        var among = _picked.Contains(message.Unid);
        List<object> items = [.. among ? ForMany(Picked, Listed) : ForOne(message)];
        // Above Delete, which stays last.
        items.InsertRange(items.FindLastIndex(i => i is Separator) is var last and >= 0 ? last : items.Count,
        [
            new Separator(),
            Choice(among ? "Deselect" : "Select", "", "", () => PickOneAsync(message, !among)),
            Choice("Select all", "", "Ctrl+A", PickAllAsync)
        ]);
        var menu = new ContextMenu { ItemsSource = items, FontSize = 14, PlacementTarget = row, Placement = e.CursorLeft < 0 ? PlacementMode.Bottom : PlacementMode.MousePoint };
        menu.SetResourceReference(BackgroundProperty, "Raised");
        menu.SetResourceReference(BorderBrushProperty, "Line");
        // Outlined while the menu is open, since it may not be the message on show.
        row.Tag = "menu";
        menu.Closed += (_, _) => row.Tag = null;
        menu.IsOpen = true;
    }

    private List<object> ForOne(StoredMessage message)
    {
        var home = Listed ?? HomeOf(message.Unid);
        if (home == Folder.Drafts)
        {
            List<object> draft = [Choice("Open", "Drafts", "", () => { Messages.SelectedItem = RowFor(message); return Task.CompletedTask; })];
            if (!IsLocal(message)) draft.AddRange([new Separator(), Choice("Delete", "Trash", "", () => DeleteAsync([message]))]);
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
        items.Add(Choice("Delete", "Trash", "Del", () => open ? DeleteAsync() : DeleteAsync(messages)));
        return items;
    }

    private static MenuItem Choice(string name, string icon, string key, Func<Task> chosen)
    {
        var item = Item(name, icon == "" ? null : icon, async () => await chosen());
        item.InputGestureText = key;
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
