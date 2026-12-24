using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Utils;

namespace ACMail.Core;

public sealed record OutgoingFile(string Name, byte[] Content);

/// <summary>A message being written. <see cref="Quoted"/> is the cleaned HTML of the message it answers or forwards.</summary>
public sealed partial record OutgoingMail(IReadOnlyList<string> To, IReadOnlyList<string> Cc, IReadOnlyList<string> Bcc, string Subject, string Body,
    string Quoted = "", string InReplyTo = "", IReadOnlyList<OutgoingFile>? Files = null)
{
    /// <summary>The mail server's limit for one message, files included.</summary>
    public const long MaxFiles = 20_000_000;

    /// <summary>"Dana Ruiz &lt;dana@company.example&gt;" or a bare address. Null when it isn't one address that mail can be sent to.</summary>
    public static string? Address(string typed) =>
        !typed.Any(char.IsControl) && MailboxAddress.TryParse(typed.Trim(), out var address) && address.Address.Split('@') is [{ Length: > 0 }, var domain] && domain.Trim('.').Contains('.')
            ? address.ToString() : null;

    /// <summary>Sits between what was typed and what is quoted, so a draft can be taken apart again.</summary>
    private const string QuoteMark = "<br><!--quoted-->";

    /// <summary>An answer to a message. Everyone else on it is copied when <paramref name="all"/> is set.</summary>
    public static OutgoingMail Reply(StoredMessage message, MessageContent content, bool all, string me, string signature)
    {
        var mine = BareAddress(me);
        bool NotMe(string person) => BareAddress(person) != mine;
        IReadOnlyList<string> from = content.FromAddress == "" ? [] : [content.FromAddress];
        // Answering your own message goes to the people you wrote to.
        var to = from.Any(NotMe) ? from : from.Count > 0 ? MessageParser.People(content.To) : from;
        var cc = all ? MessageParser.People(content.To).Concat(MessageParser.People(content.Cc)).Where(NotMe).ToList() : [];
        return new OutgoingMail(to, cc, [], Prefix("RE: ", message.Subject), Start(signature), Quote(message, content), content.MessageId).WithoutRepeats();
    }

    /// <summary>Files on the original come along once they have been fetched.</summary>
    public static OutgoingMail Forward(StoredMessage message, MessageContent content, string signature) =>
        new([], [], [], Prefix("FW: ", message.Subject), Start(signature), Quote(message, content));

    public static OutgoingMail New(string signature) => new([], [], [], "", Start(signature));

    /// <summary>A draft read back from Domino. One made elsewhere keeps its words but not its formatting.</summary>
    public static OutgoingMail FromDraft(string subject, MessageContent content, IReadOnlyList<OutgoingFile> files)
    {
        var at = content.Html.IndexOf(QuoteMark, StringComparison.Ordinal);
        var typed = at < 0 ? content.Text : MessageParser.ToText(content.Html[..at]);
        return new(MessageParser.People(content.To), MessageParser.People(content.Cc), MessageParser.People(content.Bcc), subject, typed,
            at < 0 ? "" : MessagePage.ForQuoting(content.Html[(at + QuoteMark.Length)..], ""), Files: files);
    }

    private static string Start(string signature) => signature == "" ? "" : "\n\n" + signature;

    private static string Prefix(string prefix, string subject) => subject.TrimStart().StartsWith(prefix.Trim(), StringComparison.OrdinalIgnoreCase) ? subject : prefix + subject;

    private static string Quote(StoredMessage message, MessageContent content)
    {
        var from = content.FromAddress == "" ? message.Sender : content.FromAddress;
        return $"<div style=\"border-left:2px solid #ccc;padding-left:12px\"><div>{WebUtility.HtmlEncode($"On {message.Date.LocalDateTime.ToString("f", CultureInfo.CurrentCulture)}, {from} wrote:")}</div><br>{MessagePage.ForQuoting(content.Html, content.Text)}</div>";
    }

    public static string BareAddress(string address) => MailboxAddress.TryParse(address, out var parsed) ? parsed.Address.ToLowerInvariant() : address.Trim().ToLowerInvariant();

    /// <summary>Keeps each person once, in the first place they appear. Domino sends a second copy to anyone listed twice.</summary>
    public OutgoingMail WithoutRepeats()
    {
        var seen = new HashSet<string>();
        List<string> Once(IEnumerable<string> people) => people.Where(p => seen.Add(BareAddress(p))).ToList();
        return this with { To = Once(To), Cc = Once(Cc), Bcc = Once(Bcc) };
    }

    public string Html()
    {
        static string Lines(string text) => WebUtility.HtmlEncode(text).Replace("\r\n", "\n").Replace("\n", "<br>\r\n");
        var html = new StringBuilder("<div style=\"font-family:'Segoe UI',Arial,sans-serif;font-size:11pt\">").Append(Lines(Body)).Append("</div>");
        if (Quoted != "") html.Append(QuoteMark).Append(Quoted);
        return html.ToString();
    }

    /// <summary>The whole message as it goes out. Bcc is left out on purpose: Domino has it from the draft, and nobody else should see it.</summary>
    public byte[] Mime(string from)
    {
        var message = new MimeMessage { Subject = Subject, Date = DateTimeOffset.Now, MessageId = MimeUtils.GenerateMessageId(MailboxAddress.Parse(from).Domain) };
        message.From.Add(MailboxAddress.Parse(from));
        message.To.AddRange(To.Select(MailboxAddress.Parse));
        message.Cc.AddRange(Cc.Select(MailboxAddress.Parse));
        if (InReplyTo != "")
        {
            message.InReplyTo = InReplyTo.Trim('<', '>');
            message.References.Add(InReplyTo.Trim('<', '>'));
        }
        var pictures = new List<MimePart>();
        // Pictures from the message being answered travel beside the text, since many mail apps don't show ones written into it.
        var html = DataPicture().Replace(Html(), m =>
        {
            var data = new byte[m.Groups[2].Length];
            if (!Convert.TryFromBase64String(m.Groups[2].Value, data, out var size)) return ""; // Damaged where it came from.
            var type = ContentType.Parse(m.Groups[1].Value);
            var id = MimeUtils.GenerateMessageId("acmail");
            pictures.Add(new MimePart(type)
            {
                Content = new MimeContent(new MemoryStream(data, 0, size)), ContentTransferEncoding = ContentEncoding.Base64, ContentId = id,
                ContentDisposition = new ContentDisposition(ContentDisposition.Inline), FileName = $"picture{pictures.Count + 1}.{type.MediaSubtype}"
            });
            return "cid:" + id;
        });
        MimeEntity text = new TextPart("html") { Text = html, ContentTransferEncoding = ContentEncoding.Base64 };
        if (pictures.Count > 0)
        {
            var related = new MultipartRelated { Root = text };
            foreach (var picture in pictures) related.Add(picture);
            text = related;
        }
        var body = new Multipart("mixed") { text };
        foreach (var file in Files ?? [])
            body.Add(new MimePart(MimeTypes.GetMimeType(file.Name))
            {
                Content = new MimeContent(new MemoryStream(file.Content)), ContentTransferEncoding = ContentEncoding.Base64,
                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment), FileName = file.Name
            });
        message.Body = body;
        using var raw = new MemoryStream();
        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        message.WriteTo(format, raw);
        return raw.ToArray();
    }

    [GeneratedRegex(@"data:(image/[a-z]+);base64,([A-Za-z0-9+/]+=*)", RegexOptions.None, 1000)] private static partial Regex DataPicture();
}
