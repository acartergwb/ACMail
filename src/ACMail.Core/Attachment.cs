namespace ACMail.Core;

public enum FileKind { Other, Pdf, Sheet, Picture, Document, Slides, Text, Archive, Sound, Video, Mail, Calendar }

/// <summary>What is known about an attachment. Its name is the sender's claim, so it isn't trusted before anything is opened.</summary>
public static class Attachment
{
    public static FileKind Kind(string name) => Extension(name) switch
    {
        ".pdf" => FileKind.Pdf,
        ".xlsx" or ".xls" or ".csv" or ".xlsm" or ".xlsb" or ".xltx" or ".xltm" or ".ods" or ".tsv" => FileKind.Sheet,
        ".png" or ".jpg" or ".jpeg" or ".jfif" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".webp" or ".heic" or ".svg" => FileKind.Picture,
        ".docx" or ".doc" or ".docm" or ".dotx" or ".odt" or ".rtf" => FileKind.Document,
        ".pptx" or ".ppt" or ".pptm" or ".ppsx" or ".odp" => FileKind.Slides,
        ".txt" or ".log" or ".md" or ".json" or ".xml" => FileKind.Text,
        ".zip" or ".7z" or ".rar" or ".gz" or ".tar" => FileKind.Archive,
        ".mp3" or ".wav" or ".m4a" or ".wma" or ".ogg" or ".flac" => FileKind.Sound,
        ".mp4" or ".mov" or ".avi" or ".wmv" or ".mkv" or ".webm" => FileKind.Video,
        ".eml" or ".msg" => FileKind.Mail,
        ".ics" or ".vcs" => FileKind.Calendar,
        _ => FileKind.Other
    };

    /// <summary>Only these can be opened from a message. Not workbooks that are made to hold macros, or pictures that can hold scripts.</summary>
    public static bool CanOpen(string name) => Extension(name) is ".pdf" or ".xlsx" or ".xls" or ".csv" or ".png" or ".jpg" or ".jpeg" or ".jfif" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".webp";

    /// <summary>True when the file starts the way its kind always does. A program called "invoice.pdf" doesn't.</summary>
    public static bool IsWhatItSays(string name, ReadOnlySpan<byte> file) => Extension(name) switch
    {
        ".pdf" => file[..Math.Min(file.Length, 1024)].IndexOf("%PDF-"u8) >= 0,
        ".xlsx" => file.StartsWith("PK\x03\x04"u8),
        ".xls" => file.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0]),
        // Plain text has no beginning of its own, but it never holds a zero, except in pairs of bytes behind a mark.
        ".csv" => file.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) || file.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) || !file.Contains((byte)0),
        ".png" => file.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]),
        ".jpg" or ".jpeg" or ".jfif" => file.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
        ".gif" => file.StartsWith("GIF8"u8),
        ".bmp" => file.StartsWith("BM"u8),
        ".tif" or ".tiff" => file.StartsWith("II"u8) || file.StartsWith("MM"u8),
        ".webp" => file.Length > 12 && file.StartsWith("RIFF"u8) && file[8..12].SequenceEqual("WEBP"u8),
        _ => false
    };

    /// <summary>From the name the file will really be saved under, so that both always agree.</summary>
    private static string Extension(string name) => Path.GetExtension(SafeFile.Name(name)).ToLowerInvariant();
}
