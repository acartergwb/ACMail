using System.Globalization;
using System.Windows.Data;
using ACMail.Core;

namespace ACMail.App;

/// <summary>
/// A message as the list shows it. The first one of each group carries the group's heading.
/// WPF's own grouping draws every row up front, which made the first paint take over a second.
/// </summary>
public sealed record MailRow(StoredMessage Message, string? Heading)
{
    /// <summary>New means it arrived after <paramref name="lastLook"/>, not that it is unread: many people leave a lot of mail unread.</summary>
    public static List<MailRow> Group(IReadOnlyList<StoredMessage> messages, DateTimeOffset lastLook, DateTime today)
    {
        var rows = new List<MailRow>(messages.Count);
        string? last = null;
        foreach (var message in messages)
        {
            var heading = message.Date > lastLook ? "New" : When(message.Date.LocalDateTime.Date, today);
            rows.Add(new(message, heading == last ? null : heading));
            last = heading;
        }
        return rows;
    }

    private static string When(DateTime date, DateTime today) =>
        date >= today ? "Today"
        : date == today.AddDays(-1) ? "Yesterday"
        : date > today.AddDays(-7) ? "Past week"
        : date.Year == today.Year ? date.ToString("MMMM", CultureInfo.CurrentCulture)
        : date.Year.ToString(CultureInfo.CurrentCulture);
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
