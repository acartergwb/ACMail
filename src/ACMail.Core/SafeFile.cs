namespace ACMail.Core;

/// <summary>Saving files that came from someone else.</summary>
public static class SafeFile
{
    /// <summary>A name with no folder in it, whatever the sender called the file.</summary>
    public static string Name(string sent)
    {
        var name = string.Concat(sent.Replace('\\', '/').Split('/')[^1].Select(c => Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c) ? '_' : c)).Trim(' ', '.');
        return name == "" ? "attachment" : name;
    }

    /// <summary>Writes the file marked as coming from the internet, so Windows and Office treat it with care.</summary>
    public static void Save(string path, byte[] content)
    {
        File.WriteAllBytes(path, content);
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (IOException) { } // Not every drive can hold the mark.
    }
}
