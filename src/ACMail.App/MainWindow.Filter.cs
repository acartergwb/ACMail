using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using ACMail.Core;

namespace ACMail.App;

/// <summary>Showing part of a list, or showing it in another order.</summary>
public partial class MainWindow
{
    private const int WholeList = 10_000;
    private static readonly (MailSort Sort, string Name)[] Sorts = [(MailSort.Newest, "Newest first"), (MailSort.Oldest, "Oldest first"), (MailSort.Sender, "Sender"), (MailSort.Subject, "Subject")];

    private MailFilter _filter = MailFilter.None;

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        List<MenuItem> sorts = [];
        List<object> items =
        [
            Title("Show only"),
            Choice("Unread", _filter.Unread, on => _filter with { Unread = on }),
            Choice("Flagged", _filter.Flagged, on => _filter with { Flagged = on }),
            Choice("With files", _filter.Files, on => _filter with { Files = on }),
            new Separator(),
            Title("Sort by")
        ];
        foreach (var (sort, name) in Sorts)
        {
            var item = Choice(name, _filter.Sort == sort, _ => _filter with { Sort = sort });
            item.Click += (_, _) => { foreach (var other in sorts) other.IsChecked = other == item; };
            sorts.Add(item);
        }
        items.AddRange(sorts);
        ShowMenu(FilterButton, (menu, button) => new(button.Width - menu.Width, button.Height + 4), items);

        static MenuItem Title(string text) => new() { Header = new TextBlock { Text = text, FontSize = 12 }, IsEnabled = false };

        // The menu stays open, since people often set more than one thing.
        MenuItem Choice(string name, bool on, Func<bool, MailFilter> set)
        {
            var item = new MenuItem { Header = new TextBlock { Text = name }, IsCheckable = true, IsChecked = on, StaysOpenOnClick = true };
            AutomationProperties.SetName(item, name);
            item.Click += async (_, _) => await FilterAsync(set(item.IsChecked));
            return item;
        }
    }

    private async void OnClearFilter(object sender, RoutedEventArgs e) => await FilterAsync(MailFilter.None);

    private async Task FilterAsync(MailFilter filter)
    {
        _filter = filter;
        _wanted = PageSize;
        await ReloadAsync();
        if (_rows.Count > 0) Messages.ScrollIntoView(_rows[0]);
        if (IsFetched(_folder) && !_wholeLists.Contains(_folder.Id)) await FetchListAsync(0);
    }

    /// <summary>Says what is set, so that a short list isn't taken for all there is.</summary>
    private void ShowFilter()
    {
        var parts = new List<string>();
        if (_filter.Unread) parts.Add("unread");
        if (_filter.Flagged) parts.Add("flagged");
        if (_filter.Files) parts.Add("with files");
        var text = parts.Count == 0 ? "" : "Only " + string.Join(", ", parts);
        if (_filter.Sort != MailSort.Newest) text += (text == "" ? "" : ". ") + (_filter.Sort == MailSort.Oldest ? "Oldest first" : "Sorted by " + (_filter.Sort == MailSort.Sender ? "sender" : "subject"));
        FilterText.Text = text;
        FilterLine.Visibility = When(text != "");
        FilterIcon.SetResourceReference(ForegroundProperty, text == "" ? "Second" : "Accent");
    }
}
