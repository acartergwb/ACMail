using System.IO;
using System.Reflection;
using ACMail.Core;
using Velopack;

namespace ACMail.App;

public static class Program
{
    public static string Version { get; } = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";

    internal static string Setting(string name) =>
        Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == name).Value!;

    /// <summary>Tests point ACMAIL_DATA at a scratch folder. It sits beside the install folder, so updates never touch it.</summary>
    internal static DataFolder OpenData() => new(DataPath);

    private static string DataPath => Environment.GetEnvironmentVariable("ACMAIL_DATA") ?? InstalledData;

    private static string InstalledData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Setting("AppId") + ".Data");

    [STAThread]
    public static void Main(string[] args)
    {
        // Must come first: the installer runs the app with special arguments, and this answers them and exits.
        // Updates go in when the app closes, never at launch, where they would mean a long wait with nothing on screen.
        VelopackApp.Build().SetAutoApplyOnStartup(false).OnBeforeUninstallFastCallback(_ =>
        {
            // Failing to tidy up must not stop the app from being removed.
            try { Startup.IsOn = false; new DataFolder(InstalledData).RemoveAll(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }).Run();

        var hidden = args.Contains(Startup.Hidden);
        using var only = new OnlyCopy(DataPath);
        if (!only.IsFirst) { if (!hidden) only.ShowOther(); return; }

        var data = OpenData();
        data.RemoveOpened();
        var app = new App { StartHidden = hidden };
        only.WhenAsked(() => app.Dispatcher.InvokeAsync(app.ShowCurrent));
        app.InitializeComponent();
        app.Run();
        data.RemoveOpened();
        if (!app.WindowsIsClosing) Updates.InstallWaiting(app.AfterUpdate);
    }
}
