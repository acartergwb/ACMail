using System.Globalization;

namespace ACMail.Core;

/// <summary>Saving files that came from someone else.</summary>
public static class SafeFile
{
    /// <summary>A name with no folder in it, whatever the sender called the file. Characters that turn text around, which can hide how a name ends, go too.</summary>
    public static string Name(string sent)
    {
        var name = string.Concat(sent.Replace('\\', '/').Split('/')[^1].Select(c => Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? '_' : c)).Trim(' ', '.');
        return name == "" ? "attachment" : name;
    }

    /// <summary>Writes the file marked as coming from the internet, so Windows and Office treat it with care.</summary>
    public static void Save(string path, byte[] content)
    {
        File.WriteAllBytes(path, content);
        try { Mark(path); }
        catch (IOException) { } // Not every drive can hold the mark.
    }

    /// <summary>The same for a file that is opened right away, which is never done without the mark. Read-only, so changes are saved somewhere that lasts.</summary>
    public static void SaveToOpen(string path, byte[] content)
    {
        File.WriteAllBytes(path, content);
        Mark(path);
        File.SetAttributes(path, FileAttributes.ReadOnly);
    }

    private static void Mark(string path) => File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
}
