using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ACMail.App;

/// <summary>Keeps one ACMail running for each data folder. Starting it again brings the running one forward.</summary>
internal sealed class OnlyCopy : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;

    public OnlyCopy(string dataFolder)
    {
        var name = @"Local\ACMail-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dataFolder.ToLowerInvariant())))[..16];
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-show");
        _mutex = new Mutex(false, name);
        try { IsFirst = _mutex.WaitOne(0); }
        catch (AbandonedMutexException) { IsFirst = true; } // The last one was ended without closing.
    }

    public bool IsFirst { get; }

    /// <summary>Asks the running copy to come forward.</summary>
    public void ShowOther()
    {
        AllowSetForegroundWindow(-1); // Windows only lets the program just started by hand pass the front on.
        _show.Set();
    }

    public void WhenAsked(Action show) => ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => show(), null, Timeout.Infinite, false);

    public void Dispose()
    {
        if (IsFirst) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int process);
}
