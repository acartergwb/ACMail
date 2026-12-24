using Microsoft.Win32;

namespace ACMail.App;

/// <summary>Starting with Windows. Windows' own list is the only record of it, since people can also change it there.</summary>
internal static class Startup
{
    public const string Hidden = "--hidden";
    private const string List = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsOn
    {
        get { using var key = Registry.CurrentUser.OpenSubKey(List); return key?.GetValue(Program.Setting("AppId")) != null; }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(List);
            if (value) key.SetValue(Program.Setting("AppId"), $"\"{Environment.ProcessPath}\" {Hidden}");
            else key.DeleteValue(Program.Setting("AppId"), false);
        }
    }
}
