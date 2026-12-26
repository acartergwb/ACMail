using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ACMail.Core;

namespace ACMail.App;

public sealed record SettingsPage(string Name)
{
    public Geometry Icon => (Geometry)Application.Current.FindResource("Icon" + Name);
}

/// <summary>Settings. A choice is put to use and saved as soon as it is made.</summary>
public partial class SettingsWindow : Window
{
    private static readonly KeyValuePair<string, string>[] Keys =
    [
        new("New message", "Ctrl+N"), new("Search mail", "Ctrl+K"), new("Check for mail", "F5"), new("Send", "Ctrl+Enter"), new("Undo", "Ctrl+Z"), new("Reply", "R"),
        new("Reply all", "A"), new("Forward", "F"), new("Flag", "S"), new("Move", "M"), new("Mark read or unread", "U"), new("Delete", "Del"), new("Select more", "Ctrl+click"), new("Select all", "Ctrl+A")
    ];

    private readonly DataFolder _data;
    private readonly Account _account;
    private readonly bool _narrow;

    private static App App => (App)Application.Current;

    public SettingsWindow(Window owner, DataFolder data, Account account)
    {
        InitializeComponent();
        (_data, _account) = (data, account);
        this.Cover(owner);
        _narrow = Width < Card.Width + 32;
        if (_narrow) FillWindow(); else Card.MaxHeight = Height - 32;
        SignatureText.Text = data.Signature;
        SignatureText.LostKeyboardFocus += (_, _) => SaveSignature();
        Closing += (_, _) => SaveSignature();
        Shortcuts.ItemsSource = Keys;
        // An icon file holds several sizes, and an image left to itself takes the smallest.
        Logo.Source = BitmapDecoder.Create(new Uri("pack://application:,,,/ACMail.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames.First(f => f.PixelWidth >= 64);
        Pages.ItemsSource = new[] { "General", "Reading", "Writing", "Calendar", "Notifications", "Account", "About" }.Select(n => new SettingsPage(n)).ToList();
        Pages.SelectedIndex = 0;
        Loaded += (_, _) => (Pages.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
    }

    public string PersonName { get; init; } = "";
    /// <summary>Changes the saved password, and returns what went wrong if it couldn't.</summary>
    public required Func<string, Task<string?>> UpdatePassword { get; init; }
    public required Action FreshCopy { get; init; }
    public bool SignOutWanted { get; private set; }
    public bool UpdateWanted { get; private set; }

    /// <summary>Takes the whole window, with the pages along the top.</summary>
    private void FillWindow()
    {
        (Card.Width, Card.Height, Card.CornerRadius, Card.BorderThickness) = (Width, Height, default, new Thickness(0, 1, 0, 0));
        DockPanel.SetDock(Nav, Dock.Top);
        (Nav.Width, Nav.CornerRadius, Nav.BorderThickness, Nav.Padding) = (double.NaN, default, new Thickness(0, 0, 0, 1), new Thickness(10, 14, 10, 10));
        CloseTop.Visibility = Visibility.Visible;
        (Pages.ItemsPanel, Pages.ItemTemplate) = ((ItemsPanelTemplate)FindResource("PagesInARow"), (DataTemplate)FindResource("PageIcon"));
        HeadingLine.Margin = new Thickness(20, 14, 20, 0);
        CloseButton.Visibility = Visibility.Collapsed;
        PageBody.Margin = new Thickness(20, 0, 20, 20);
    }

    private void SaveSignature() { if (SignatureText.Text.Trim() != _data.Signature) _data.Signature = SignatureText.Text; }

    private void OnPage(object sender, SelectionChangedEventArgs e)
    {
        var page = ((SettingsPage)Pages.SelectedItem).Name;
        Heading.Text = page;
        Options.Children.Clear();
        SignaturePart.Visibility = When(page == "Writing");
        AccountPart.Visibility = When(page == "Account");
        AboutPart.Visibility = When(page == "About");
        Scroller.ScrollToTop();
        var now = App.Preferences;
        switch (page)
        {
            case "General":
                Choice("Theme", "", now.Theme, (p, v) => p with { Theme = v }, ("Match Windows", Theme.Windows), ("Light", Theme.Light), ("Dark", Theme.Dark));
                Choice("Message text size", "", now.TextSize, (p, v) => p with { TextSize = v }, ("Small", TextSize.Small), ("Normal", TextSize.Normal), ("Large", TextSize.Large));
                Choice("Mail list", "Compact hides the preview line, so more messages fit.", now.CompactList, (p, v) => p with { CompactList = v }, ("Comfortable", false), ("Compact", true));
                Switch("Keep running when I close the window", "ACMail runs in the background, in the system tray, so it can tell you about new mail.", now.KeepRunning, (p, v) => p with { KeepRunning = v });
                AddSwitch("Start when I sign in to Windows", "", Startup.IsOn, on => Startup.IsOn = on);
                break;
            case "Reading":
                Choice("Mark a message as read", "", now.ReadWhen, (p, v) => p with { ReadWhen = v }, ("At once", ReadWhen.AtOnce), ("After 1 second", ReadWhen.AfterASecond), ("When I choose", ReadWhen.WhenIChoose));
                Choice("After I delete or move a message", "", now.OpenNext, (p, v) => p with { OpenNext = v }, ("Open the next one", true), ("Open nothing", false));
                Choice("Pictures from the internet", "Showing them can tell the sender you opened the message. Logos sent inside a message always show.", now.AlwaysShowPictures, (p, v) => p with { AlwaysShowPictures = v }, ("Ask each time", false), ("Always show", true));
                break;
            case "Writing":
                Choice("Add my signature to", "", now.SignReplies, (p, v) => p with { SignReplies = v }, ("Every message", true), ("New messages only", false));
                Choice("Time to undo a send", "Quitting ACMail sends right away.", now.UndoSeconds, (p, v) => p with { UndoSeconds = v }, [.. Preferences.UndoChoices.Select(s => (s == 0 ? "None" : $"{s} seconds", s))]);
                Switch("Ask before sending outside the company", "", now.AskOutside, (p, v) => p with { AskOutside = v });
                Switch("Check spelling as I type", "", now.CheckSpelling, (p, v) => p with { CheckSpelling = v });
                break;
            case "Calendar":
                Choice("Remind me before an event", "A Windows notification while ACMail is running. Not for all-day events, or invitations you haven't answered.", now.ReminderMinutes, (p, v) => p with { ReminderMinutes = v }, [.. Preferences.ReminderChoices.Select(m => (m == 0 ? "Off" : $"{m} min", m))]);
                Choice("Open the calendar on", "", now.CalendarOpensOn, (p, v) => p with { CalendarOpensOn = v }, [.. Enum.GetValues<CalendarLook>().Select(l => (l.ToString(), l))]);
                Choice("Week starts on", "", now.WeekStartsSunday, (p, v) => p with { WeekStartsSunday = v }, ("Sunday", true), ("Monday", false));
                Choice("Weekends in the week view", "", now.AlwaysWeekends, (p, v) => p with { AlwaysWeekends = v }, ("When something is on them", false), ("Always", true));
                Choice("Day and week start at", "Earlier hours are there when you scroll up.", now.DayStartsAt, (p, v) => p with { DayStartsAt = v }, [.. Preferences.DayStartChoices.Select(h => (EventWords.Clock(DateTime.Today.AddHours(h)), h))]);
                Switch("Show invitations I haven't answered", "With a dashed outline until you do.", now.ShowUnanswered, (p, v) => p with { ShowUnanswered = v });
                break;
            case "Notifications":
                Switch("Tell me about new mail", "A Windows notification. Quiet while ACMail is the window you are using.", now.Alerts, (p, v) => p with { Alerts = v });
                Switch("Show details in notifications", "The sender and subject, or the name and place of an event. Turn this off if other people can see your screen.", now.AlertDetails, (p, v) => p with { AlertDetails = v });
                Switch("Play a sound", "", now.AlertSound, (p, v) => p with { AlertSound = v });
                Switch("Show a count on the taskbar icon", "Unread mail that came in since you last looked.", now.CountOnTaskbar, (p, v) => p with { CountOnTaskbar = v });
                Choice("Check for new mail every", "", now.CheckSeconds, (p, v) => p with { CheckSeconds = v }, [.. Preferences.CheckChoices.Select(s => (s < 60 ? $"{s} seconds" : s == 60 ? "1 minute" : $"{s / 60} minutes", s))]);
                break;
            case "Account":
                (WhoName.Text, WhoAddress.Text) = (PersonName, _account.Email);
                ServerName.Text = Uri.TryCreate(_account.Server, UriKind.Absolute, out var server) ? server.Host : _account.Server;
                MailNote.Text = $"An encrypted copy, {Math.Max(1, _data.MailSize / 1_000_000).ToString("N0", CultureInfo.CurrentCulture)} MB. Get a fresh one if something looks wrong.";
                break;
            case "About":
                VersionNote.Text = $"Version {Program.Version}.";
                if (App.UpdateReady is { } ready) ShowReady(ready);
                break;
        }
        if (Options.Children.Count > 0) ((Border)Options.Children[^1]).BorderThickness = new Thickness(0);
    }

    private static Visibility When(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private void Choice<T>(string label, string help, T now, Func<Preferences, T, Preferences> set, params (string Name, T Value)[] choices)
    {
        Panel line = _narrow ? new UniformGrid { Rows = 1 } : new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (name, value) in choices)
        {
            var one = new RadioButton { Content = name, GroupName = label, IsChecked = Equals(value, now), Style = (Style)FindResource("Segment"), Margin = new Thickness(line.Children.Count == 0 ? 0 : 2, 0, 0, 0) };
            one.Checked += (_, _) => App.Change(set(App.Preferences, value));
            line.Children.Add(one);
        }
        var box = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(3), Child = line };
        box.SetResourceReference(Border.BackgroundProperty, "Back");
        box.SetResourceReference(Border.BorderBrushProperty, "Line");
        Row(label, help, box, below: _narrow);
    }

    private void Switch(string label, string help, bool now, Func<Preferences, bool, Preferences> set) => AddSwitch(label, help, now, on => App.Change(set(App.Preferences, on)));

    private void AddSwitch(string label, string help, bool now, Action<bool> changed)
    {
        var one = new CheckBox { IsChecked = now, Style = (Style)FindResource("Switch") };
        AutomationProperties.SetName(one, label);
        // Not Click: screen readers switch it without one.
        one.Checked += (_, _) => changed(true);
        one.Unchecked += (_, _) => changed(false);
        Row(label, help, one);
    }

    private void Row(string label, string help, FrameworkElement control, bool below = false)
    {
        control.Margin = below ? new Thickness(0, 8, 0, 0) : new Thickness(24, 0, 0, 0);
        control.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(control, below ? Dock.Bottom : Dock.Right);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap } } };
        if (help != "") words.Children.Add(new TextBlock { Text = help, Style = (Style)FindResource("Help") });
        Options.Children.Add(new Border { Style = (Style)FindResource("Section"), MinHeight = 69, Padding = new Thickness(0, 12, 0, 12), Child = new DockPanel { Children = { control, words } } });
    }

    // ---- account

    private void OnPassword(object sender, RoutedEventArgs e)
    {
        PasswordPart.Visibility = When(PasswordPart.Visibility != Visibility.Visible);
        NewPassword.Clear();
        if (PasswordPart.Visibility == Visibility.Visible) NewPassword.Focus();
    }

    private void OnPasswordKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; OnSavePassword(sender, e); } }

    private async void OnSavePassword(object sender, RoutedEventArgs e)
    {
        if (NewPassword.Password == "" || !SavePassword.IsEnabled) return;
        SavePassword.IsEnabled = NewPassword.IsEnabled = false;
        Say("Checking it with Domino.", "Second");
        var problem = await UpdatePassword(NewPassword.Password);
        SavePassword.IsEnabled = NewPassword.IsEnabled = true;
        NewPassword.Clear();
        Say(problem ?? "Your new password is saved.", problem == null ? "Accent" : "Bad");
        if (problem == null) PasswordPart.Visibility = Visibility.Collapsed; else NewPassword.Focus();

        void Say(string text, string color)
        {
            PasswordNote.Text = text;
            PasswordNote.SetResourceReference(ForegroundProperty, color);
        }
    }

    private void OnFreshCopy(object sender, RoutedEventArgs e)
    {
        FreshButton.IsEnabled = false;
        FreshCopy();
        MailNote.Text = "Getting a fresh copy. Drafts you haven't sent are kept.";
    }

    private void OnSignOut(object sender, RoutedEventArgs e)
    {
        SignOutWanted = true;
        Close();
    }

    // ---- about

    private void ShowReady(string version)
    {
        VersionNote.Text = $"Version {Program.Version}. Version {version} is ready.";
        UpdateCheckButton.Content = "Restart to update";
    }

    private async void OnCheckUpdates(object sender, RoutedEventArgs e)
    {
        if (App.UpdateReady != null) { UpdateWanted = true; Close(); return; }
        UpdateCheckButton.IsEnabled = false;
        VersionNote.Text = $"Version {Program.Version}. Checking.";
        var check = await App.CheckForUpdateAsync();
        VersionNote.Text = $"Version {Program.Version}. {check.Problem ?? "You have the newest version."}";
        if (check.Version is { } ready) ShowReady(ready);
        UpdateCheckButton.IsEnabled = true;
    }
}
