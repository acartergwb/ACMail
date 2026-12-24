using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using MimeKit;

namespace ACMail.Core;

/// <summary>A message's body and people. <see cref="Html"/> is untrusted.</summary>
public sealed record MessageContent(string From, string To, string Cc, string MessageId, string Html, string Text, IReadOnlyList<string> Attachments, bool Flagged = false, string FromAddress = "", string Bcc = "");

/// <summary>
/// Turns what Domino stores into something readable. Notes mail is a document with HTML in
/// Body. Mail with attachments may hold raw multipart MIME in Body instead. Mail from outside
/// is read from its original MIME.
/// </summary>
public static partial class MessageParser
{
    private const int MaxPictures = 5_000_000;

    public static bool HasSender(JsonObject document) => First(document, "INetFrom", "From") != "";

    /// <summary>Notes adds these fields when a message is flagged for follow up.</summary>
    public static bool IsFlagged(JsonObject document) => First(document, "FollowUpStatus", "quickFlagStatus") is not ("" or "0");

    public static MessageContent FromDocument(JsonObject document)
    {
        var body = document["Body"] is JsonObject wrapped ? DominoClient.Text(wrapped["content"]) : DominoClient.Text(document["Body"]);
        string html, text;
        IReadOnlyList<string> attachments;
        if (Boundary(body) is { } boundary)
        {
            var mime = Load(Encoding.UTF8.GetBytes($"MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"{boundary}\"\r\n\r\n{body}"));
            (html, text, attachments) = mime == null ? ("", body, []) : Body(mime);
        }
        else
        {
            var isHtml = Tag().IsMatch(body);
            html = isHtml ? body : "";
            text = isHtml ? ToText(body) : body.Trim();
            attachments = NotesFile().Matches(body).Select(m => Uri.UnescapeDataString(m.Groups[1].Value)).Distinct().ToList();
        }
        return new MessageContent(DisplayName(First(document, "INetFrom", "From")), First(document, "InetSendTo", "SendTo"), First(document, "InetCopyTo", "CopyTo"),
            First(document, "$MessageID"), html, text, attachments, IsFlagged(document),
            // A person inside the company may be stored by Notes name only, which can't be replied to.
            People(First(document, "INetFrom", "From")).FirstOrDefault() ?? "", First(document, "InetBlindCopyTo", "BlindCopyTo"));
    }

    /// <summary>Null when there is nothing to read: Domino answers with no bytes for some mail.</summary>
    public static MessageContent? FromMime(byte[] raw)
    {
        if (raw.Length == 0 || Load(raw) is not { } mime || (mime.From.Count == 0 && mime.Body == null)) return null;
        var (html, text, attachments) = Body(mime);
        return new MessageContent(DisplayName(mime.From.ToString()), mime.To.ToString(), mime.Cc.ToString(), mime.MessageId ?? "", html, text, attachments,
            FromAddress: People((mime.ReplyTo.Count > 0 ? mime.ReplyTo : mime.From).ToString()).FirstOrDefault() ?? "");
    }

    /// <summary>"CN=Dana Ruiz/O=Company" and "Dana Ruiz &lt;dana@company.example&gt;" both become "Dana Ruiz".</summary>
    public static string DisplayName(string name)
    {
        name = name.Trim();
        if (name.Contains('<') && InternetAddressList.TryParse(name, out var list) && list.FirstOrDefault() is { } first)
            return string.IsNullOrWhiteSpace(first.Name) ? (first as MailboxAddress)?.Address ?? name : first.Name;
        if (name.Contains('@') || !name.Contains('/')) return name.Trim('"');
        var common = name.Split('/')[0];
        return (common.StartsWith("CN=", StringComparison.OrdinalIgnoreCase) ? common[3..] : common).Replace('_', ' ').Trim();
    }

    /// <summary>The addresses mail can be sent to in a list such as "Dana Ruiz &lt;dana@company.example&gt;, lee@company.example".</summary>
    public static IReadOnlyList<string> People(string list) =>
        InternetAddressList.TryParse(list, out var people) ? people.Mailboxes.Select(m => OutgoingMail.Address(m.ToString())).OfType<string>().ToList() : [];

    public static DateTimeOffset Date(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date.ToUniversalTime() : DateTimeOffset.UnixEpoch;

    public static string ToText(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var text = new StringBuilder();
        Append(document.DocumentNode, text);
        return BlankLines().Replace(string.Join('\n', text.ToString().Split('\n').Select(l => l.Trim())), "\n\n").Trim();
    }

    private static void Append(HtmlNode node, StringBuilder text)
    {
        // A loop with a stack, not recursion: a hostile message can nest tags deeply enough to crash.
        var stack = new Stack<(HtmlNode Node, bool Closing)>();
        stack.Push((node, false));
        while (stack.TryPop(out var item))
        {
            var current = item.Node;
            var block = current.Name is "p" or "div" or "tr" or "li" or "table" or "blockquote" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6";
            if (item.Closing) { if (block && text.Length > 0 && text[^1] != '\n') text.Append('\n'); if (current.Name == "td") text.Append(' '); continue; }
            if (current.Name is "script" or "style" or "head" or "title" || current.NodeType == HtmlNodeType.Comment) continue;
            if (current.NodeType == HtmlNodeType.Text) { text.Append(Spaces().Replace(HtmlEntity.DeEntitize(current.InnerText), " ")); continue; }
            // The label of a Notes attachment. Files are listed on their own.
            if (current.Name == "a" && NotesFile().IsMatch(current.GetAttributeValue("href", ""))) continue;
            if (current.Name == "br") { text.Append('\n'); continue; }
            if (block && text.Length > 0 && text[^1] != '\n') text.Append('\n');
            stack.Push((current, true));
            for (var child = current.LastChild; child != null; child = child.PreviousSibling) stack.Push((child, false));
        }
    }

    private static MimeMessage? Load(byte[] raw)
    {
        try { return MimeMessage.Load(new MemoryStream(raw)); }
        catch (FormatException) { return null; }
    }

    private static (string Html, string Text, IReadOnlyList<string> Attachments) Body(MimeMessage mime)
    {
        var html = mime.HtmlBody ?? "";
        var text = mime.TextBody?.Trim() ?? "";
        if (text == "") text = ToText(html);
        var room = MaxPictures;
        var files = new List<string>();
        var loose = new StringBuilder();
        foreach (var part in mime.BodyParts)
        {
            var name = part.ContentDisposition?.FileName ?? part.ContentType.Name ?? "";
            if (part is TextPart && !part.IsAttachment && name == "") continue; // The message itself.
            if (part is MimePart { ContentId: { Length: > 0 } id } inside && Address(html, id) is { } address)
            {
                // Has a place in the text, such as a logo in a signature.
                if (Picture(inside, ref room) is { } picture) html = html.Replace(address, picture, StringComparison.OrdinalIgnoreCase);
                else if (name != "") files.Add(name);
                continue;
            }
            // Some mail apps mark files "inline" without saying where they go, so every named part is listed.
            if (name != "") files.Add(name);
            if (part is MimePart { IsAttachment: false } shown && Picture(shown, ref room) is { } below) loose.Append($"<p><img src=\"{below}\"></p>");
        }
        if (loose.Length > 0) html = (html != "" ? html : $"<div style=\"white-space:pre-wrap\">{WebUtility.HtmlEncode(text)}</div>") + loose;
        return (html, text, files.Distinct().ToList());

        static string? Address(string html, string id) =>
            new[] { "cid:" + id, "cid:" + Uri.EscapeDataString(id) }.FirstOrDefault(a => html.Contains(a, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A picture as an address that holds the picture itself. Null for anything a page can't show, or once a message has too many.</summary>
    private static string? Picture(MimePart part, ref int room)
    {
        var type = part.ContentType.MimeType.ToLowerInvariant();
        // Sent without a proper type by some mail apps.
        if (type is "application/octet-stream" && part.FileName is { } name) type = MimeTypes.GetMimeType(name);
        type = type switch { "image/jpg" or "image/pjpeg" => "image/jpeg", "image/x-png" => "image/png", "image/x-ms-bmp" => "image/bmp", _ => type };
        if (part.Content == null || type is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp")) return null;
        using var picture = new MemoryStream();
        part.Content.DecodeTo(picture);
        if (picture.Length > room) return null;
        room -= (int)picture.Length;
        return $"data:{type};base64,{Convert.ToBase64String(picture.GetBuffer(), 0, (int)picture.Length)}";
    }

    /// <summary>Notes mail points at pictures on Domino's own website, which can't be reached from here. The same message as MIME holds them.</summary>
    public static bool LacksPictures(MessageContent content) => DominoPicture().IsMatch(content.Html);

    /// <summary>
    /// Fills in the pictures of Notes mail from the same message as MIME. Both list the pictures in the
    /// same order. If they don't agree, the MIME version of the text is used as it is.
    /// </summary>
    public static MessageContent WithPictures(MessageContent content, byte[] raw)
    {
        if (FromMime(raw) is not { Html: not "" } mime) return content;
        var pictures = AnyPicture().Matches(mime.Html).Select(m => m.Groups[2].Value).ToList();
        var places = AnyPicture().Matches(content.Html);
        if (pictures.Count != places.Count) return content with { Html = DominoPicture().IsMatch(mime.Html) ? content.Html : mime.Html };
        var next = 0;
        return content with { Html = AnyPicture().Replace(content.Html, m => m.Groups[1].Value + pictures[next++]) };
    }

    private static string? Boundary(string body)
    {
        var match = MimePart().Match(body);
        return match.Success && !Tag().IsMatch(body[..match.Index]) ? match.Groups[1].Value : null;
    }

    private static string First(JsonObject document, params string[] fields) =>
        fields.Select(f => DominoClient.Text(document[f])).FirstOrDefault(v => v != "") ?? "";

    // The internal name comes first in a file's address, and is the one Domino answers to.
    // The first "--boundary" line that is followed by a part header.
    [GeneratedRegex(@"^--([^\r\n""]+?)[ \t]*\r?\n(?=[A-Za-z0-9-]+:)", RegexOptions.Multiline, 1000)] private static partial Regex MimePart();
    [GeneratedRegex(@"<[a-z!/]", RegexOptions.IgnoreCase, 1000)] private static partial Regex Tag();
    [GeneratedRegex(@"/\$FILE/([^""'?#<>/]+)", RegexOptions.IgnoreCase, 1000)] private static partial Regex NotesFile();
    [GeneratedRegex(@"(<img\b[^>]*?\bsrc\s*=\s*[""']?)([^""'\s>]+)", RegexOptions.IgnoreCase, 1000)] private static partial Regex AnyPicture();
    [GeneratedRegex(@"<img\b[^>]*?\bsrc\s*=\s*[""']?/[^""'\s>]+[?&]OpenElement", RegexOptions.IgnoreCase, 1000)] private static partial Regex DominoPicture();
    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)] private static partial Regex Spaces();
    [GeneratedRegex(@"\n{3,}", RegexOptions.None, 1000)] private static partial Regex BlankLines();
}
