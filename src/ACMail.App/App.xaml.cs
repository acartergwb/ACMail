using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
        ["Warn"] = ("#6B4C00", "#EBC765"), ["WarnBack"] = ("#FBF0D0", "#3B3218"), ["AccentBack"] = ("#DAF0E5", "#1E3C30"), ["Bad"] = ("#B3261E", "#FF7272"),
        ["Blue"] = ("#1F5FBF", "#7FB2FF"), ["Purple"] = ("#7A3FB0", "#C79BFF"), ["Orange"] = ("#A84E0A", "#F5A35C"),
        ["Flag"] = ("#CC2F2F", "#F4645F"), ["Danger"] = ("#B3261E", "#CF3636"), ["OnDanger"] = ("#FFFFFF", "#FFFFFF"), ["Shade"] = ("#6B1B1C21", "#9E08080A")
    };

    private DataFolder _data = null!;

    private static readonly TimeSpan HiddenBeforeUpdate = TimeSpan.FromMinutes(5);
    private static readonly Dictionary<TextSize, double> Zoom = new() { [TextSize.Small] = .9, [TextSize.Normal] = 1, [TextSize.Large] = 1.2 };
    private const double TextPoints = 15;

    private Tray? _tray;
    private DateTime? _hiddenAt;
    private readonly SemaphoreSlim _checking = new(1, 1);

    /// <summary>Set by Windows starting ACMail at sign-in, or by an update that went in while it was hidden.</summary>
    public bool StartHidden { get; init; }

    /// <summary>Set to come back after closing, in the newer version.</summary>
    public AfterUpdate AfterUpdate { get; set; }

    /// <summary>True once ACMail is meant to end, not hide.</summary>
    public bool Quitting { get; set; }

    /// <summary>Set directly only while a border is being dragged. Anything else goes through Change, which saves it.</summary>
    public Preferences Preferences { get; set; } = new();
    private Preferences _saved = new();
    public event Action? PreferencesChanged;

    /// <summary>An update started now would be cut off halfway.</summary>
    public bool WindowsIsClosing { get; private set; }
    // Not Application.MainWindow: WPF sets and clears that one on its own.
    private Window? _current;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        SessionEnding += (_, _) => WindowsIsClosing = true;
        _data = Program.OpenData();
        Preferences = _saved = _data.LoadPreferences();
        ApplyLook();
        Wheel.Start();
        SystemEvents.UserPreferenceChanged += (_, change) => { if (change.Category == UserPreferenceCategory.General) Dispatcher.Invoke(ApplyLook); };
        _data.Log($"started {Program.Version}");

        var account = _data.LoadAccount();
        if (account is { User: not "" } && Uri.TryCreate(account.Server, UriKind.Absolute, out var server) && DominoClient.IsAllowed(server) && PasswordStore.Read(account) is { } password)
            ShowMail(account, new DominoClient(server, account.User, password));
        else if (StartHidden) { Shutdown(); return; } // Nobody is signed in, and nobody asked for a window.
        else ShowSetup(account, null);
        // Once the window has been painted.
        Dispatcher.InvokeAsync(WatchForUpdatesAsync, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    public string? UpdateReady { get; private set; }
    public event Action? UpdateIsReady;

    /// <summary>
    /// Looks for a new version now and every few hours, since a mail app stays open for days. It runs
    /// whichever window is open, so a version that can't sign in can still be replaced.
    /// </summary>
    private async Task WatchForUpdatesAsync()
    {
        while (UpdateReady == null) { await CheckForUpdateAsync(); if (UpdateReady == null) await Task.Delay(Updates.CheckEvery); }
        while (true) { UpdateIfHidden(UpdateReady); await Task.Delay(TimeSpan.FromMinutes(1)); }
    }

    public async Task<UpdateCheck> CheckForUpdateAsync()
    {
        await _checking.WaitAsync();
        try
        {
            var check = UpdateReady != null ? new(UpdateReady) : await Updates.DownloadAsync(_data.Log);
            if (check.Version != null && UpdateReady == null) { UpdateReady = check.Version; UpdateIsReady?.Invoke(); }
            return check;
        }
        finally { _checking.Release(); }
    }

    /// <summary>An app that hides instead of closing would never get its updates, so they go in while nobody is using it.</summary>
    private void UpdateIfHidden(string version)
    {
        if (_current is not MainWindow { IsBusy: false, IsVisible: false } window || DateTime.UtcNow - _hiddenAt < HiddenBeforeUpdate || Preferences.TriedUpdate == version) return;
        _data.Log($"update {version} goes in while hidden");
        Change(Preferences with { TriedUpdate = version });
        (AfterUpdate, Quitting) = (AfterUpdate.OpenHidden, true);
        window.Close();
    }

    // ---- in the system tray

    /// <summary>Saves a choice and puts it to use everywhere.</summary>
    public void Change(Preferences next)
    {
        if (next == _saved) return;
        _saved = next;
        var look = (next.Theme, next.TextSize, next.CompactList) != (Preferences.Theme, Preferences.TextSize, Preferences.CompactList);
        Preferences = next;
        try { _data.SavePreferences(next); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _data.Log($"settings not saved: {e.GetType().Name}"); }
        if (look) ApplyLook();
        ShowTray();
        PreferencesChanged?.Invoke();
    }

    /// <summary>The icon is there while ACMail can be hidden behind it, or has notifications to show.</summary>
    private void ShowTray()
    {
        var wanted = _current is MainWindow && (Preferences.KeepRunning || Preferences.Alerts || Preferences.ReminderMinutes > 0);
        if (wanted && _tray == null)
        {
            _tray = new Tray();
            _tray.Clicked += ShowCurrent;
            _tray.MenuAsked += ShowTrayMenu;
            _tray.NotificationOpened += () => { ShowCurrent(); (_current as MainWindow)?.OpenAlerted(); };
        }
        if (_tray != null) _tray.Visible = wanted;
    }

    private void ShowTrayMenu()
    {
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint, FontSize = 14 };
        menu.SetResourceReference(Control.BackgroundProperty, "Raised");
        menu.SetResourceReference(Control.BorderBrushProperty, "Line");
        Add("Open ACMail", ShowCurrent);
        Add("New message", () => { ShowCurrent(); (_current as MainWindow)?.NewMessage(); });
        menu.Items.Add(new Separator());
        Add("Quit", () => { Quitting = true; _current?.Close(); });
        // Without this the menu stays open when the person clicks somewhere else.
        SetForegroundWindow(_tray!.Handle);
        menu.IsOpen = true;

        void Add(string text, Action chosen)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => chosen();
            menu.Items.Add(item);
        }
    }

    public string TrayTip { set { if (_tray != null) _tray.Tip = value; } }
    public void Notify(string title, string text) => _tray?.Notify(title, text, Preferences.AlertSound);

    /// <summary>Whether the person is in ACMail right now, in any of its windows.</summary>
    /// <remarks>Asked of Windows, because a window that was minimized can still call itself active.</remarks>
    public bool InUse
    {
        get
        {
            var front = GetForegroundWindow();
            _ = GetWindowThreadProcessId(front, out var process);
            return process == Environment.ProcessId && !IsIconic(front);
        }
    }

    public void ShowCurrent()
    {
        if (_current is not { } window) return;
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        _hiddenAt = null;
    }

    public void HideCurrent()
    {
        _current?.Hide();
        _hiddenAt = DateTime.UtcNow;
        if (Preferences.ToldAboutRunning) return;
        Notify("ACMail is still running", "Its icon is in the system tray. Right-click it to quit.");
        Change(Preferences with { ToldAboutRunning = true });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        base.OnExit(e);
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    // ---- windows

    public void ShowSetup(Account? account, string? problem) => Swap(new SetupWindow(_data, account, problem));

    public void ShowMail(Account account, DominoClient domino)
    {
        var window = new MainWindow(_data, account, domino);
        // Only the first window can start hidden: one after signing in was asked for.
        Swap(window, StartHidden && _current == null);
        _ = window.BeginAsync();
    }

    /// <summary>Opens a window, closes the one before it, and ends the app when the last one is closed by hand.</summary>
    private void Swap(Window next, bool hidden = false)
    {
        var last = _current;
        _current = next;
        next.Closed += (_, _) => { if (_current == next) Shutdown(); };
        TitleBar.Match(next);
        if (hidden) _hiddenAt = DateTime.UtcNow; else next.Show();
        last?.Close();
        ShowTray();
    }

    /// <summary>Raised after the colors or the text size change.</summary>
    public event Action? ColorsChanged;

    public PageColors PageColors => new(Css("Back"), Css("Text"), Css("Accent"), Css("Line"), BarColor, Zoom.GetValueOrDefault(Preferences.TextSize, 1));

    /// <summary>What Windows' own look gives the scroll bars of the lists.</summary>
    private string BarColor => TryFindResource("ControlStrongFillColorDefaultBrush") is SolidColorBrush { Color: var c } ? $"#{c.R:X2}{c.G:X2}{c.B:X2}{c.A:X2}" : Css("Second");

    private string Css(string name) => ((SolidColorBrush)Resources[name]).Color is var c ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : "";

    private void ApplyLook()
    {
        ThemeMode = Preferences.Theme switch { Theme.Light => ThemeMode.Light, Theme.Dark => ThemeMode.Dark, _ => ThemeMode.System };
        Resources["MessageSize"] = TextPoints * Zoom.GetValueOrDefault(Preferences.TextSize, 1);
        Resources["PreviewLine"] = Preferences.CompactList ? Visibility.Collapsed : Visibility.Visible;
        var light = Preferences.Theme == Theme.Light || Preferences.Theme != Theme.Dark && Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is not 0;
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
