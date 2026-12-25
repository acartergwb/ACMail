using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ACMail.Core;

/// <summary>Who is signed in and where. After signing out only the server is left. There is no default server.</summary>
public sealed record Account(string Server, string User, string Email);

/// <summary>
/// The files ACMail keeps for one Windows user, outside the install folder so updates never
/// touch them. The password is in Windows Credential Manager, not here.
/// </summary>
public sealed class DataFolder
{
    private readonly string _path;

    public DataFolder(string path)
    {
        _path = path;
        Directory.CreateDirectory(_path);
    }

    private string SettingsFile => Path.Combine(_path, "settings.json");
    private string KeyFile => Path.Combine(_path, "mail.key");
    private string LogFile => Path.Combine(_path, "log.txt");
    /// <summary>Settings for the message view, which runs in private mode and keeps no mail here.</summary>
    public string BrowserFolder => Path.Combine(_path, "browser");
    /// <summary>Added under new messages. It stays after signing out, like the server address.</summary>
    public string Signature
    {
        get => File.Exists(SignatureFile) ? File.ReadAllText(SignatureFile) : "";
        set => File.WriteAllText(SignatureFile, value.Trim());
    }

    private string PreferencesFile => Path.Combine(_path, "preferences.json");

    public Preferences LoadPreferences()
    {
        try { return Preferences.Parse(File.ReadAllText(PreferencesFile)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(); }
    }

    public void SavePreferences(Preferences preferences) => File.WriteAllText(PreferencesFile, preferences.ToJson());

    private string RulesFile => Path.Combine(_path, "rules.json");

    /// <summary>What puts mail in folders, by the id of the folder. It stays after signing out, like the signature.</summary>
    public IReadOnlyDictionary<string, FolderRules> LoadRules()
    {
        try { return FolderRules.Parse(File.ReadAllText(RulesFile)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new Dictionary<string, FolderRules>(); }
    }

    public void SaveRules(IReadOnlyDictionary<string, FolderRules> rules) => File.WriteAllText(RulesFile, FolderRules.Write(rules));

    private string SignatureFile => Path.Combine(_path, "signature.txt");
    public string MailFile => Path.Combine(_path, "mail.db");

    /// <summary>How much room the local mail takes, in bytes.</summary>
    public long MailSize => new[] { MailFile, MailFile + "-wal" }.Select(f => new FileInfo(f)).Where(f => f.Exists).Sum(f => f.Length);

    public Account? LoadAccount()
    {
        try { return JsonSerializer.Deserialize<Account>(File.ReadAllText(SettingsFile)); }
        catch (Exception e) when (e is FileNotFoundException or JsonException) { return null; }
    }

    public void SaveAccount(Account account) => File.WriteAllText(SettingsFile, JsonSerializer.Serialize(account));

    /// <summary>Opens the local mail. If the key or file can't be read, starts an empty copy: Domino has the originals.</summary>
    public MailStore OpenMail()
    {
        try { return new MailStore(MailFile, ReadKey() ?? NewKey()); }
        catch (Exception e) when (e is CryptographicException or Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 26 })
        {
            DeleteMail();
            return new MailStore(MailFile, NewKey());
        }
    }

    private byte[]? ReadKey() => File.Exists(KeyFile) ? ProtectedData.Unprotect(File.ReadAllBytes(KeyFile), null, DataProtectionScope.CurrentUser) : null;

    private byte[] NewKey()
    {
        DeleteMail();
        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(KeyFile, ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
        return key;
    }

    private string OpenedFolder => Path.Combine(_path, "opened");

    /// <summary>Saves a copy of an attachment to be opened, in a folder of its own, and returns where it is.</summary>
    public string SaveToOpen(string name, byte[] content)
    {
        RemoveOpened(TimeSpan.FromDays(1));
        var (safe, folder) = (SafeFile.Name(name), Path.Combine(OpenedFolder, Guid.NewGuid().ToString("N")[..8]));
        Directory.CreateDirectory(folder);
        var end = Path.GetExtension(safe);
        // Some apps can't open a file with a very long path.
        var path = Path.Combine(folder, safe.Length > 100 ? safe[..(100 - end.Length)] + end : safe);
        SafeFile.SaveToOpen(path, content);
        return path;
    }

    /// <summary>Removes copies of attachments that were opened. One that is still open stays until the next time.</summary>
    public void RemoveOpened(TimeSpan olderThan = default)
    {
        if (!Directory.Exists(OpenedFolder)) return;
        foreach (var folder in new DirectoryInfo(OpenedFolder).GetDirectories().Where(f => DateTime.UtcNow - f.CreationTimeUtc >= olderThan))
        {
            try
            {
                foreach (var file in folder.GetFiles()) file.Attributes = FileAttributes.Normal;
                folder.Delete(true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Removes the local mail and its key. Nothing on Domino changes.</summary>
    public void DeleteMail()
    {
        RemoveOpened();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new[] { KeyFile, MailFile, MailFile + "-wal", MailFile + "-shm" }) File.Delete(file);
    }

    /// <summary>Removes the password, the name and the mail. The server address stays, since it rarely changes.</summary>
    public Account SignOut(Account account)
    {
        PasswordStore.Delete(account);
        DeleteMail();
        var server = new Account(account.Server, "", "");
        SaveAccount(server);
        return server;
    }

    /// <summary>For removing the app: nothing private stays behind. Mail on Domino is not affected.</summary>
    public void RemoveAll()
    {
        if (LoadAccount() is { } account) PasswordStore.Delete(account);
        RemoveOpened();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_path, true);
    }

    /// <summary>Counts and timings only. Never mail, names, addresses or the server.</summary>
    public void Log(string line)
    {
        try
        {
            if (new FileInfo(LogFile) is { Exists: true, Length: > 1_000_000 }) File.Delete(LogFile);
            File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch (IOException) { }
    }
}

/// <summary>The Domino password in Windows Credential Manager, encrypted for this Windows user.</summary>
public static class PasswordStore
{
    private const uint Generic = 1, ThisComputer = 2;

    private static string Target(Account account) => $"ACMail:{account.Server.ToLowerInvariant()}";

    public static void Save(Account account, string password)
    {
        var bytes = Encoding.Unicode.GetBytes(password);
        var blob = Marshal.AllocHGlobal(Math.Max(bytes.Length, 1));
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential { Type = Generic, TargetName = Target(account), UserName = account.User, BlobSize = (uint)bytes.Length, Blob = blob, Persist = ThisComputer };
            if (!CredWrite(ref credential, 0)) throw new Win32Exception();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
        }
    }

    public static string? Read(Account account)
    {
        if (!CredRead(Target(account), Generic, 0, out var pointer)) return null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            return credential.UserName == account.User ? Marshal.PtrToStringUni(credential.Blob, (int)credential.BlobSize / 2) : null;
        }
        finally { CredFree(pointer); }
    }

    public static void Delete(Account account) => CredDelete(Target(account), Generic, 0);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredWriteW")]
    private static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredReadW")]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredDeleteW")]
    private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credential);
}
