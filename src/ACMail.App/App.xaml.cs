using System.Windows;
using System.Windows.Media;
using ACMail.Core;
using Microsoft.Win32;

namespace ACMail.App;

public partial class App : Application
{
    private static readonly Dictionary<string, (string Light, string Dark)> Palette = new()
    {
        ["Back"] = ("#F1F2F5", "#18181C"), ["Surface"] = ("#FFFFFF", "#202126"), ["Line"] = ("#D9DCE2", "#34363C"), ["Raised"] = ("#E8EAEE", "#2F3036"),
        ["Text"] = ("#1B1C21", "#DCDEE4"), ["Second"] = ("#555963", "#A3A6AF"), ["Selected"] = ("#E3E6EB", "#33353D"), ["Hover"] = ("#ECEEF2", "#292A30"),
        ["Accent"] = ("#14724A", "#48C78E"), ["OnAccent"] = ("#FFFFFF", "#0C1C14"),
        ["Warn"] = ("#6B4C00", "#EBC765"), ["WarnBack"] = ("#FBF0D0", "#3B3218"), ["AccentBack"] = ("#DAF0E5", "#1E3C30"), ["Bad"] = ("#A32020", "#F08A8A"),
        ["Flag"] = ("#CC2F2F", "#F4645F"), ["Shade"] = ("#6B1B1C21", "#9E08080A")
    };

    private DataFolder _data = null!;

    /// <summary>Set when the person asked to restart into a new version.</summary>
    public bool UpdateOnExit { get; set; }

    /// <summary>An update started now would be cut off halfway.</summary>
    public bool WindowsIsClosing { get; private set; }
    // Not Application.MainWindow: WPF sets and clears that one on its own.
    private Window? _current;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        SessionEnding += (_, _) => WindowsIsClosing = true;
        ApplyColors();
        SystemEvents.UserPreferenceChanged += (_, change) => { if (change.Category == UserPreferenceCategory.General) Dispatcher.Invoke(ApplyColors); };
        _data = Program.OpenData();
        _data.Log($"started {Program.Version}");

        var account = _data.LoadAccount();
        if (account is { User: not "" } && Uri.TryCreate(account.Server, UriKind.Absolute, out var server) && DominoClient.IsAllowed(server) && PasswordStore.Read(account) is { } password)
            ShowMail(account, new DominoClient(server, account.User, password));
        else ShowSetup(account, null);
        // Once the window has been painted.
        Dispatcher.InvokeAsync(WatchForUpdatesAsync, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    public bool UpdateReady { get; private set; }
    public event Action? UpdateIsReady;

    /// <summary>
    /// Looks for a new version now and every few hours, since a mail app stays open for days. It runs
    /// whichever window is open, so a version that can't sign in can still be replaced.
    /// </summary>
    private async Task WatchForUpdatesAsync()
    {
        while (!await Updates.DownloadAsync(_data.Log)) await Task.Delay(Updates.CheckEvery);
        UpdateReady = true;
        UpdateIsReady?.Invoke();
    }

    public void ShowSetup(Account? account, string? problem) => Swap(new SetupWindow(_data, account, problem));

    public void ShowMail(Account account, DominoClient domino) => Swap(new MainWindow(_data, account, domino));

    /// <summary>Opens a window, closes the one before it, and ends the app when the last one is closed by hand.</summary>
    private void Swap(Window next)
    {
        var last = _current;
        _current = next;
        next.Closed += (_, _) => { if (_current == next) Shutdown(); };
        TitleBar.Match(next);
        next.Show();
        last?.Close();
    }

    /// <summary>Raised after Windows switches between light and dark.</summary>
    public event Action? ColorsChanged;

    public PageColors PageColors => new(Css("Back"), Css("Text"), Css("Accent"));

    private string Css(string name) => ((SolidColorBrush)Resources[name]).Color is var c ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : "";

    private void ApplyColors()
    {
        var light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is not 0;
        foreach (var (name, (lightColor, darkColor)) in Palette)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(light ? lightColor : darkColor));
            brush.Freeze();
            Resources[name] = brush;
            // The focus line under text boxes follows the app's accent, not the Windows one, which can be red.
            if (name == "Accent") Resources["TextControlFocusedBorderBrush"] = Resources["TextControlElevationBorderFocusedBrush"] = Resources["TextControlBorderBrushFocused"] = brush;
        }
        ColorsChanged?.Invoke();
    }
}
