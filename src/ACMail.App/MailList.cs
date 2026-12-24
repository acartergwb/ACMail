using System.Collections;
using System.Windows.Controls;

namespace ACMail.App;

/// <summary>A list whose whole selection can be set at once. One by one, thousands of messages would take seconds.</summary>
public sealed class MailList : ListBox
{
    public void Pick(IEnumerable rows) => SetSelectedItems(rows);
}
