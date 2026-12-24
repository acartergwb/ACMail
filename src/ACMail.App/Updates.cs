using Velopack;
using Velopack.Sources;

namespace ACMail.App;

/// <summary>
/// New versions come from GitHub Releases. The repo is public, so no sign-in or token is
/// involved. A problem with updating never gets in the way of reading mail.
/// </summary>
internal static class Updates
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromHours(4);

    private static UpdateManager Manager()
    {
        var source = Program.Setting("UpdateSource");
        return source.StartsWith("https://github.com/", StringComparison.Ordinal) ? new UpdateManager(new GithubSource(source, null, false)) : new UpdateManager(source);
    }

    /// <summary>Installs a version that is already downloaded, once this process has ended.</summary>
    public static void InstallWaiting(bool restart)
    {
        try
        {
            var manager = Manager();
            if (!manager.IsInstalled || manager.UpdatePendingRestart is not { } waiting) return;
            manager.WaitExitThenApplyUpdates(waiting, silent: !restart, restart);
        }
        catch (Exception) { } // It stays downloaded, and is tried again the next time the app closes.
    }

    /// <summary>True once a newer version is downloaded and ready. False when there is none, or it couldn't be fetched this time.</summary>
    public static async Task<bool> DownloadAsync(Action<string> log)
    {
        try
        {
            var manager = Manager();
            if (!manager.IsInstalled) return false; // Run from a build folder.
            if (manager.UpdatePendingRestart != null) return true;
            if (await manager.CheckForUpdatesAsync() is not { } update) return false;
            await manager.DownloadUpdatesAsync(update);
            log($"update {update.TargetFullRelease.Version} downloaded");
            return true;
        }
        catch (Exception e)
        {
            log($"update check failed: {e.GetType().Name}");
            return false;
        }
    }
}
