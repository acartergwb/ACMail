using Velopack;
using Velopack.Sources;

namespace ACMail.App;

/// <summary>What to do once a waiting version is in: nothing, open again, or go back to being hidden by the clock.</summary>
public enum AfterUpdate { StayClosed, Open, OpenHidden }

/// <param name="Version">The newer version that is downloaded and ready, if there is one.</param>
/// <param name="Problem">Why it isn't known whether there is one.</param>
public sealed record UpdateCheck(string? Version, string? Problem = null);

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
    public static void InstallWaiting(AfterUpdate after)
    {
        try
        {
            var manager = Manager();
            if (!manager.IsInstalled || manager.UpdatePendingRestart is not { } waiting) return;
            manager.WaitExitThenApplyUpdates(waiting, silent: after != AfterUpdate.Open, restart: after != AfterUpdate.StayClosed, after == AfterUpdate.OpenHidden ? [Startup.Hidden] : null);
        }
        catch (Exception) { } // It stays downloaded, and is tried again the next time the app closes.
    }

    /// <summary>Looks for a newer version and downloads it.</summary>
    public static async Task<UpdateCheck> DownloadAsync(Action<string> log)
    {
        try
        {
            var manager = Manager();
            if (!manager.IsInstalled) return new(null, "This copy wasn't installed, so it doesn't update."); // Run from a build folder.
            if (manager.UpdatePendingRestart is { } waiting) return new(waiting.Version.ToString());
            if (await manager.CheckForUpdatesAsync() is not { } update) return new(null);
            await manager.DownloadUpdatesAsync(update);
            log($"update {update.TargetFullRelease.Version} downloaded");
            return new(update.TargetFullRelease.Version.ToString());
        }
        catch (Exception e)
        {
            log($"update check failed: {e.GetType().Name}");
            return new(null, "Could not check for updates. Look at your internet connection and try again.");
        }
    }
}
