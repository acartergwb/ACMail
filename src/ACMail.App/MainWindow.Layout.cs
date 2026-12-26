using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace ACMail.App;

/// <summary>
/// Fits the window to its width. As it gets narrower, first the message takes the place of the
/// list, and then the folders move into a menu as well.
/// </summary>
public partial class MainWindow
{
    private const double SideBySide = 1080, FoldersShown = 620;
    private const double SideMin = 180, SideMax = 320, ListMin = 280, PaneMin = 440, SharedMin = 400, KeyStep = 16;
    /// <summary>What the bar over a message needs beside the folder name on the Back button.</summary>
    private const double BarWithoutName = 395;

    private FolderMenu? _menu;
    private bool _shared, _hasMenu, _offline;
    private double _side, _list;
    /// <summary>Mail that came in while a message had the place of the list.</summary>
    private int _waiting;

    private bool PaneOpen => Reader.Visibility == Visibility.Visible || ComposeSlot.Visibility == Visibility.Visible;

    private static Visibility When(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private void OnSize(object sender, SizeChangedEventArgs e) { if (e.WidthChanged) Arrange(); }

    private void Arrange()
    {
        var width = Whole.ActualWidth;
        if (width == 0) return; // Not on screen yet.
        _shared = width < SideBySide;
        _hasMenu = width < FoldersShown;
        if (!_hasMenu) CloseMenu();

        _side = _hasMenu ? 0 : Math.Clamp(Chosen.SidebarWidth, SideMin, Math.Min(SideMax, width - (_shared ? SharedMin : ListMin + PaneMin)));
        SideColumn.Width = new GridLength(_side);
        SideSlot.Visibility = SideEdge.Visibility = When(!_hasMenu);

        var room = width - _side;
        _list = _shared ? room : Math.Clamp(Chosen.ListWidth is var chosen and > 0 ? chosen : 384, ListMin, room - PaneMin);
        ListColumn.Width = _shared ? new GridLength(1, GridUnitType.Star) : new GridLength(_list);
        PaneColumn.Width = _shared ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ListEdge.Visibility = When(!_shared);

        // In one place, one of the two is hidden but keeps its size, so the list also keeps its position.
        var over = _shared && PaneOpen;
        var opened = over && Pane.Visibility != Visibility.Visible;
        Grid.SetColumn(Pane, _shared ? 1 : 2);
        Pane.Visibility = !_shared || over ? Visibility.Visible : Visibility.Hidden;
        ListPart.Visibility = over ? Visibility.Hidden : Visibility.Visible;
        PaneBack.CornerRadius = new CornerRadius(_hasMenu ? 0 : 10, 0, 0, 0);
        PaneBack.BorderThickness = new Thickness(_hasMenu ? 0 : 1, 1, 0, 0);
        // Otherwise the focus would stay behind in the hidden list, and keys such as R would do nothing.
        if (opened && _compose == null && !_inCalendar) Pane.Focus();
        // The browser draws over everything, so there a note gets a row of its own.
        Grid.SetRow(Toast, over ? 2 : 1);
        Grid.SetColumnSpan(Toast, over ? 2 : 1);

        MenuButton.Visibility = ShortNewButton.Visibility = When(_hasMenu);
        SearchLine.Margin = _hasMenu ? new Thickness(7, 0, 12, 0) : new Thickness(13, 0, 12, 0);
        ShowFolderName();
        ShowTrouble();

        var pane = _shared ? room : room - _list;
        BackButton.Visibility = When(_shared);
        BackName.MaxWidth = Math.Max(0, pane - BarWithoutName);
        BackName.Visibility = When(pane - BarWithoutName >= 40);
        Actions.HorizontalAlignment = _shared ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        Actions.Margin = _shared ? new Thickness(0, 0, 10, 0) : new Thickness(16, 0, 24, 0);
        var words = pane >= (_shared ? 680 : 520);
        ReplyLabel.Visibility = ReplyAllLabel.Visibility = ForwardLabel.Visibility = When(words);
        foreach (var button in new[] { ReplyButton, ReplyAllButton, ForwardButton })
        {
            if (words) { button.ClearValue(WidthProperty); button.ClearValue(PaddingProperty); }
            else (button.Width, button.Padding) = (36, default);
        }
        if (!over) _waiting = 0;
        ShowWaiting();

        double edge = pane < 560 ? 20 : 32, right = Math.Min(edge, 24);
        ReadSubject.FontSize = pane < 560 ? 20 : 24;
        Resources["PadReader"] = new Thickness(edge, 24, edge, 16);
        Resources["PadTitle"] = new Thickness(_shared ? 8 : edge, 0, 16, 0);
        Resources["PadNote"] = new Thickness(edge, 4, edge, 4);
        Resources["PadPeople"] = new Thickness(edge, 8, right, 8);
        Resources["PadSubject"] = new Thickness(edge, 6, right, 6);
        Resources["PadSend"] = new Thickness(edge, 8, right, 16);
        Resources["PadFiles"] = new Thickness(edge, 0, edge, 0);
        Resources["PadBody"] = new Thickness(edge - 2, 14, 16, 8);
        ArrangeCalendar();
    }

    // ---- what the sidebar would say

    private void ShowFolderName()
    {
        FolderName.Text = BackName.Text = SearchBox.Text != "" ? "Search" : _folder.Name;
        FolderName.Visibility = When(_hasMenu && SearchBox.Text == "" && _folder != ACMail.Core.Folder.Inbox);
    }

    private void ShowTrouble()
    {
        Trouble.Visibility = When(_hasMenu && _offline);
        TroubleText.Text = Status.Text;
    }

    private void ShowWaiting()
    {
        WaitingBadge.Visibility = When(_waiting > 0);
        WaitingText.Text = $"{_waiting} new";
        AutomationProperties.SetName(BackButton, $"Back to {BackName.Text}" + (_waiting > 0 ? $", {_waiting} new" : ""));
    }

    private void OnArrived(int count)
    {
        if (_inCalendar || ListPart.Visibility == Visibility.Visible) return;
        _waiting += count;
        ShowWaiting();
    }

    // ---- back to the list

    private void CanGoBack(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = _inCalendar ? Calendar.CanGoBack : IsPicking || (_shared && PaneOpen);
        e.ContinueRouting = !e.CanExecute;
    }

    private async void OnBack(object sender, RoutedEventArgs e)
    {
        if (_inCalendar) Calendar.GoBack(); else if (IsPicking) Messages.UnselectAll(); else await GoBackAsync();
    }

    /// <summary>Anything being written goes to Drafts, as it does when another message is opened.</summary>
    private async Task GoBackAsync()
    {
        var last = Messages.SelectedItem;
        await CloseComposeAsync();
        CloseMessage();
        // So that the same message can be picked again.
        Messages.SelectedItem = null;
        if (last != null) (Messages.ItemContainerGenerator.ContainerFromItem(last) as ListBoxItem)?.Focus();
    }

    /// <summary>Where picking a message covers the list, the arrow keys only move along it, and Enter opens.</summary>
    private async void OnListKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            await PickAllAsync();
            return;
        }
        if (!_shared || Keyboard.Modifiers != ModifierKeys.None || Keyboard.FocusedElement is not ListBoxItem row) return;
        switch (e.Key)
        {
            case Key.Up or Key.Down: row.MoveFocus(new TraversalRequest(e.Key == Key.Up ? FocusNavigationDirection.Up : FocusNavigationDirection.Down)); break;
            case Key.Enter: row.IsSelected = true; break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>The same keys as on the list, for when the message has its place. Not while writing.</summary>
    private void OnPaneKey(object sender, KeyEventArgs e) { if (_compose == null) OnMessageKey(sender, e); }

    // ---- the folder menu

    private void OnMenu(object sender, RoutedEventArgs e)
    {
        SideSlot.Child = null;
        SideBar.Margin = new Thickness(6, 11, 5, 10);
        _menu = new FolderMenu(this, SideBar);
        _menu.Closed += (_, _) =>
        {
            _menu = null;
            SideBar.Margin = new Thickness(10, 12, 10, 10);
            SideSlot.Child = SideBar;
        };
        _menu.Show();
    }

    private void OnShortNew(object sender, RoutedEventArgs e) => NewMessage();

    private void CloseMenu() => _menu?.Close();

    /// <summary>A click on a folder is done with the menu. On the folder already open, it also leads back to its list.</summary>
    private async void OnFolderClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement((ListBox)sender, (DependencyObject)e.OriginalSource) is not ListBoxItem { DataContext: FolderRow row }) return;
        CloseMenu();
        if (_shared && PaneOpen && row.Folder == _folder) await GoBackAsync();
    }

    private void OnFolderKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _menu == null) return;
        e.Handled = true;
        CloseMenu();
    }

    // ---- moving the borders

    /// <summary>The change is how far the pointer is from the border as it is now, since the border moves along.</summary>
    private void OnEdgeDrag(object sender, DragDeltaEventArgs e) => MoveEdge(sender, e.HorizontalChange);

    /// <summary>Saved once at the end, not at every step.</summary>
    private void OnEdgeEnd(object sender, DragCompletedEventArgs e) => App.Change(Chosen);

    private void OnEdgeKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return;
        e.Handled = true;
        MoveEdge(sender, e.Key == Key.Left ? -KeyStep : KeyStep);
        App.Change(Chosen);
    }

    private void MoveEdge(object edge, double change)
    {
        App.Preferences = edge == SideEdge ? Chosen with { SidebarWidth = _side + change } : Chosen with { ListWidth = Math.Max(_list + change, ListMin) };
        Arrange();
        // What there was room for, not where the pointer went.
        App.Preferences = edge == SideEdge ? Chosen with { SidebarWidth = _side } : Chosen with { ListWidth = _list };
    }
}
