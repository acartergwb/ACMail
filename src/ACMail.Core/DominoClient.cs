using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ACMail.Core;

public enum DominoProblem { Unreachable, NotTrusted, NotDomino, WrongPassword, Refused }

public sealed class DominoException(DominoProblem problem, string message) : Exception(message)
{
    public DominoProblem Problem { get; } = problem;
    /// <summary>The request may have reached Domino, so what it asked for may be done.</summary>
    public bool MayBeDone { get; init; }
    /// <summary>What was asked for isn't on Domino, or not any more.</summary>
    public bool IsGone { get; init; }
}

/// <summary>A place mail is kept. <see cref="Id"/> is Domino's own id for a person's folder.</summary>
public sealed record Folder(string Id, string Name)
{
    public static readonly Folder Inbox = new("inbox", "Inbox"), Sent = new("sent", "Sent"), Drafts = new("drafts", "Drafts"), Trash = new("trash", "Trash");
}

/// <summary>One row of a mail list.</summary>
public sealed record MailEntry(string Unid, string Subject, string Sender, DateTimeOffset Date, string Preview, bool Unread, bool? HasFiles = null);

/// <summary>
/// The calls ACMail makes to the Domino REST API. The token lives in this object only.
/// After Domino rejects the password once, nothing more is sent with it: repeated failures
/// could lock the account.
/// </summary>
public sealed class DominoClient : IDisposable
{
    private const string Pim = "api/pim-v1/";
    private const string Directory = "directory";
    private const int MaxPeople = 5000;
    /// <summary>The number of the paper clip among the pictures Notes shows in a list.</summary>
    private const string ClipPicture = "5";
    private const string TrashView = "($SoftDeletions)";
    private static readonly TimeSpan Usual = TimeSpan.FromSeconds(30), ForFiles = TimeSpan.FromMinutes(5), ForMany = TimeSpan.FromMinutes(1);

    private readonly HttpClient _http;
    private readonly string _user;
    private volatile string _password;
    private readonly SemaphoreSlim _signingIn = new(1, 1);
    private volatile string? _token;
    private volatile bool _passwordRejected;

    public DominoClient(Uri server, string user, string password, HttpMessageHandler? handler = null)
    {
        if (!IsAllowed(server)) throw new ArgumentException("The server address must start with https.", nameof(server));
        _user = user;
        _password = password;
        // Redirects are never followed, so the password cannot be sent on to another host.
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All })
        {
            BaseAddress = new Uri(server.GetLeftPart(UriPartial.Authority) + "/"),
            Timeout = Timeout.InfiniteTimeSpan // Each request sets its own.
        };
    }

    /// <summary>https anywhere, or http on this computer for testing.</summary>
    public static bool IsAllowed(Uri server) =>
        server.IsAbsoluteUri && (server.Scheme == Uri.UriSchemeHttps || (server.Scheme == Uri.UriSchemeHttp && server.IsLoopback));

    /// <summary>Goes on with a password that has just been checked, after it was changed on Domino.</summary>
    public void UsePassword(string password)
    {
        _password = password;
        _passwordRejected = false;
    }

    /// <summary>Signs in and returns the person's mail address.</summary>
    public async Task<string> SignInAsync(CancellationToken ct = default)
    {
        await TokenAsync(null, ct);
        var info = await JsonAsync("api/v1/userinfo", ct);
        return Text(info?["email"]);
    }

    /// <summary>
    /// Part of a mail list, newest first. A server that can't sort this list is asked for all of
    /// it instead, so the answer can hold more rows than <paramref name="count"/>.
    /// </summary>
    public async Task<IReadOnlyList<MailEntry>> ListAsync(Folder folder, int skip, int count, CancellationToken ct = default)
    {
        // Each view names its columns differently.
        var mine = folder == Folder.Sent || folder == Folder.Drafts;
        var (date, subject, person) = folder == Folder.Sent ? ("$62", "$65", "$82") : folder == Folder.Drafts ? ("$55", "$60", "$66")
            : folder == Folder.Trash ? ("$68", "$74", "$102") : ("$70", "$73", "$93");
        var path = Pim + (folder == Folder.Sent ? "sent?" : folder == Folder.Drafts ? "drafts?" : folder == Folder.Inbox ? "inbox?unread=true&"
            : $"messages/{Uri.EscapeDataString(folder == Folder.Trash ? TrashView : folder.Id)}?unread=true&");
        JsonNode? json;
        try { json = await JsonAsync($"{path}count={count}&skip={skip}&column={date}&direction=des", ct); }
        catch (DominoException e) when (e.Problem == DominoProblem.Refused && folder != Folder.Inbox)
        {
            if (skip > 0) return [];
            json = await JsonAsync($"{path}count=10000", ct);
        }
        if (json is not JsonArray rows) throw new DominoException(DominoProblem.NotDomino, "Domino sent a mail list ACMail can't read.");
        return rows.OfType<JsonObject>().Where(r => IsUnid(Text(r["@unid"]))).Select(r => new MailEntry(
            Text(r["@unid"]).ToUpperInvariant(), Text(r[subject]), mine ? "To " + Names(r[person] ?? r["AltWho"]) : Names(r[person]),
            MessageParser.Date(Text(r[date])), Text(r["$Abstract"]), Text(r["@unread"]) == "true",
            // Sent mail and drafts don't say.
            r["$97"] is { } picture ? Text(picture) == ClipPicture : null)).ToList();
    }

    /// <summary>The person's own folders with how much in each is unread, and the id to use for moving mail to the inbox. This is a slow call for Domino, so ask rarely.</summary>
    public async Task<(string InboxId, IReadOnlyList<Folder> Own, IReadOnlyDictionary<string, int> Unread)> FoldersAsync(CancellationToken ct = default)
    {
        var folders = (await JsonAsync($"{Pim}labels?includeUnreadCount=true", ct) as JsonArray ?? []).OfType<JsonObject>()
            .Where(l => Text(l["isFolder"]) == "true" && Text(l["FolderId"]) != "" && Text(l["View"]) != "").ToList();
        return (Text(folders.FirstOrDefault(l => Text(l["View"]).Contains("($Inbox)"))?["FolderId"]),
            // Names in parentheses are Domino's own views.
            folders.Where(l => Text(l["View"])[0] != '(').Select(l => new Folder(Text(l["FolderId"]), Text(l["DisplayName"]) is { Length: > 0 } name ? name : Text(l["View"]))).ToList(),
            folders.Where(l => int.TryParse(Text(l["UnreadCount"]), out _)).DistinctBy(l => Text(l["FolderId"])).ToDictionary(l => Text(l["FolderId"]), l => int.Parse(Text(l["UnreadCount"]))));
    }

    /// <summary>
    /// The people and groups in the company directory, or null when this server or person may not read it.
    /// The directory needs a sign-in of its own. A refusal there says nothing about the password.
    /// </summary>
    public async Task<AddressBook?> PeopleAsync(CancellationToken ct = default)
    {
        await TokenAsync(null, ct); // Never tried with a password that hasn't just worked.
        var (status, body) = await PostAsync("api/v1/auth", null, new JsonObject { ["username"] = _user, ["password"] = _password, ["scope"] = Directory });
        if ((int)status is < 200 or >= 300 || Text((Parse(body) as JsonObject)?["bearer"]) is not { Length: > 0 } token) return null;
        if (await RowsAsync("Person") is not { } rows) return null;
        return AddressBook.From(rows, await RowsAsync("Group") ?? []);

        async Task<List<JsonObject>?> RowsAsync(string form)
        {
            var (status, body) = await PostAsync($"api/v1/query?dataSource={Directory}&action=execute&count={MaxPeople}", token, new JsonObject { ["query"] = $"Form = '{form}'", ["mode"] = "default" });
            return (int)status is >= 200 and < 300 && Parse(body) is JsonArray rows ? rows.OfType<JsonObject>().ToList() : null;
        }

        async Task<(HttpStatusCode, byte[])> PostAsync(string path, string? token, JsonObject json)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonBody(json) };
            if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await ExchangeAsync(request, Usual, ct);
        }
    }

    public Task CreateFolderAsync(string name, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, Pim + "label", "application/json", ct, () => JsonBody(new JsonObject { ["DisplayName"] = name }));

    public Task RenameFolderAsync(Folder folder, string name, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, LabelPath(folder), "application/json", ct, () => JsonBody(new JsonObject { ["labelRenameTo"] = name }));

    /// <summary>Deletes only the folder. Mail still in it stays in the mailbox but is in no folder, so empty it first.</summary>
    public Task DeleteFolderAsync(Folder folder, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, LabelPath(folder) + "?documentdeletion=NONE", "application/json", ct);

    private static string LabelPath(Folder folder) => $"{Pim}label/{Uri.EscapeDataString(folder.Id)}";

    public async Task<bool> HasFoldersInsideAsync(Folder folder, CancellationToken ct = default)
    {
        var labels = (await JsonAsync($"{Pim}labels", ct) as JsonArray ?? []).OfType<JsonObject>().ToList();
        return labels.FirstOrDefault(l => Text(l["FolderId"]) == folder.Id) is { } one && labels.Any(l => Text(l["View"]).StartsWith(Text(one["View"]) + "\\", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>How many messages one request may change.</summary>
    public const int MostAtOnce = 100;

    public Task SetUnreadAsync(IReadOnlyList<string> unids, bool on, CancellationToken ct = default) => ChangeAsync("messages", on ? "unreadOn" : "unreadOff", unids, ct);
    public Task SetFlaggedAsync(IReadOnlyList<string> unids, bool on, CancellationToken ct = default) => ChangeAsync("messages", on ? "quickFlagOn" : "quickFlagOff", unids, ct);
    /// <summary>Moves messages to Domino's trash, or back out of it.</summary>
    public Task SetDeletedAsync(IReadOnlyList<string> unids, bool on, CancellationToken ct = default) => ChangeAsync("messages", on ? "softDeleteOn" : "softDeleteOff", unids, ct);
    public Task MoveAsync(IReadOnlyList<string> unids, string folderId, CancellationToken ct = default) => ChangeAsync($"messages/{Uri.EscapeDataString(folderId)}", "move", unids, ct);

    private async Task ChangeAsync(string path, string change, IReadOnlyList<string> unids, CancellationToken ct)
    {
        if (unids.Count is 0 or > MostAtOnce || !unids.All(IsUnid)) throw new ArgumentException("Not a list of message ids.", nameof(unids));
        await SendAsync(HttpMethod.Patch, Pim + path, "application/json", ct, () => JsonBody(new JsonObject { [change] = new JsonArray(unids.Select(u => (JsonNode)u).ToArray()) }), unids.Count > 1 ? ForMany : null);
    }

    /// <summary>
    /// Creates an empty draft on Domino and returns its id. The people go in as lists here,
    /// because Domino builds what outside recipients see from these, not from the MIME.
    /// </summary>
    public async Task<string> CreateDraftAsync(string from, OutgoingMail mail, CancellationToken ct = default)
    {
        var reply = Parse(await SendAsync(HttpMethod.Post, Pim + "message", "application/json", ct, () => JsonBody(People(from, mail))));
        var unid = Text(reply?["@unid"]) is { Length: > 0 } id ? id : Text(reply?["unid"]) is { Length: > 0 } plain ? plain : Text((reply?["@meta"] as JsonObject)?["unid"]);
        return IsUnid(unid) ? unid.ToUpperInvariant() : throw new DominoException(DominoProblem.NotDomino, "Domino did not save the draft.");
    }

    /// <summary>Puts the message into a draft, and sends it when asked to. A send is never repeated here: the person decides that.</summary>
    public async Task WriteDraftAsync(string unid, string from, OutgoingMail mail, bool send, CancellationToken ct = default)
    {
        if (!IsUnid(unid)) throw new ArgumentException("Not a message id.", nameof(unid));
        var mime = Convert.ToBase64String(mail.Mime(from));
        await SendAsync(HttpMethod.Put, $"{Pim}message/{unid}/mime{(send ? "?send=true" : "")}", "application/json", ct,
            () => new StringContent(mime, Encoding.ASCII, "text/base64"), ForFiles);
    }

    private static JsonObject People(string from, OutgoingMail mail)
    {
        static JsonArray List(IEnumerable<string> people) => new(people.Select(p => (JsonNode)p).ToArray());
        var draft = new JsonObject
        {
            ["from"] = from, ["to"] = List(mail.To), ["subject"] = mail.Subject,
            ["body"] = new JsonObject { ["content-type"] = "text/html; charset=utf-8", ["encoding"] = "Base64", ["message"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(MessagePage.WithoutPictures(mail.Html()))) }
        };
        if (mail.Cc.Count > 0) draft["copyto"] = List(mail.Cc);
        if (mail.Bcc.Count > 0) draft["bccto"] = List(mail.Bcc);
        return draft;
    }

    // ---- the calendar

    private const string Calendar = Pim + "calendar/default";

    /// <summary>What is on the person's calendar between two moments, without the times.</summary>
    public async Task<IReadOnlyList<ListedEvent>> CalendarAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        if (Parse(await SendAsync(HttpMethod.Get, $"{Calendar}?startdate={Moment(from)}&enddate={Moment(to)}", "application/json", ct, limit: ForMany)) is not JsonArray entries)
            throw new DominoException(DominoProblem.NotDomino, "Domino sent a calendar ACMail can't read.");
        return entries.OfType<JsonObject>().Select(EventParser.Listed).OfType<ListedEvent>().DistinctBy(e => e.Unid).ToList();
    }

    /// <summary>
    /// The documents behind the calendar that have a time from a moment on, without their text: events, invitations,
    /// and notes that a meeting was moved or called off. Domino's list of events has only some of these.
    /// </summary>
    public async Task<IReadOnlyList<JsonObject>> CalendarDocumentsAsync(DateTimeOffset from, CancellationToken ct = default)
    {
        const int atOnce = 100, most = 2000;
        var since = $"@dt('{Moment(from)}')";
        var found = new List<JsonObject>();
        foreach (var query in new[] { $"Form = 'Notice' and (CalendarDateTime >= {since} or StartDateTime >= {since})", $"Form = 'Appointment' and CalendarDateTime >= {since}" })
            for (var skip = 0; skip < most; skip += atOnce)
            {
                var body = new JsonObject { ["type"] = "DQL", ["query"] = query, ["count"] = atOnce, ["skip"] = skip };
                if (Parse(await SendAsync(HttpMethod.Post, Pim + "search", "application/json", ct, () => JsonBody(body), ForMany))?["result"] is not JsonArray part)
                    throw new DominoException(DominoProblem.NotDomino, "Domino sent search results ACMail can't read.");
                found.AddRange(part.OfType<JsonObject>());
                if (part.Count < atOnce) break;
            }
        return found;
    }

    private static string Moment(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    /// <summary>One event with its times. Null when it has none.</summary>
    public async Task<CalendarEvent?> EventAsync(ListedEvent listed, CancellationToken ct = default) =>
        await JsonAsync($"{Pim}rawitem/{listed.Unid}", ct) is JsonObject document ? EventParser.FromDocument(listed with { Unanswered = listed.Unanswered && EventParser.IsWaiting(document) }, document)
        : throw new DominoException(DominoProblem.NotDomino, "Domino sent an event ACMail can't read.");

    /// <summary>Makes an event on the person's own calendar, or changes one. Nobody is told. Returns its id.</summary>
    public async Task<string> SaveEventAsync(string? unid, EventDraft draft, CancellationToken ct = default)
    {
        if (unid != null && !IsUnid(unid)) throw new ArgumentException("Not an event id.", nameof(unid));
        var json = new JsonObject
        {
            ["title"] = draft.Title, ["description"] = draft.Notes,
            // Always in UTC. Some versions of the REST API read other time zones wrong, without an error.
            ["start"] = draft.Start.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), ["timeZone"] = "UTC",
            ["duration"] = $"PT{(int)(draft.End - draft.Start).TotalMinutes}M", ["privacy"] = draft.Private ? "private" : "public",
            ["locations"] = draft.Place == "" ? new JsonObject() : new JsonObject { [Guid.NewGuid().ToString()] = new JsonObject { ["name"] = draft.Place } }
        };
        var reply = Parse(await SendAsync(unid == null ? HttpMethod.Post : HttpMethod.Put, unid == null ? $"{Calendar}?send=false" : $"{Calendar}/{unid}?send=false", "application/json", ct, () => JsonBody(json)));
        if (unid != null) return unid;
        var made = Text(reply?["unid"]);
        return IsUnid(made) ? made.ToUpperInvariant() : throw new DominoException(DominoProblem.NotDomino, "Domino did not say whether the event was saved. Check your calendar before you try again.");
    }

    /// <summary>Whether an event is still on the calendar. A deleted one can still be read as a document for a while.</summary>
    public async Task<bool> HasEventAsync(string unid, CancellationToken ct = default)
    {
        if (!IsUnid(unid)) throw new ArgumentException("Not an event id.", nameof(unid));
        try { await SendAsync(HttpMethod.Get, $"{Calendar}/{unid}", "application/json", ct); return true; }
        catch (DominoException e) when (e.IsGone) { return false; }
    }

    /// <summary>Answers an invitation. Domino tells the organizer.</summary>
    /// <param name="answer">"accepted", "tentative" or "declined".</param>
    public Task AnswerAsync(string unid, string answer, CancellationToken ct = default) =>
        !IsUnid(unid) || answer is not ("accepted" or "tentative" or "declined") ? throw new ArgumentException("Not an answer to an invitation.")
        : SendAsync(HttpMethod.Post, $"{Pim}calendarresponse/default/{unid}", "application/json", ct, () => JsonBody(new JsonObject { ["participantAction"] = answer }));

    /// <summary>What has become of an invitation: whether it has an answer, and the event if it is on the calendar. Null when it is gone.</summary>
    public async Task<(bool Answered, string Code, CalendarEvent? Event)?> InvitationAsync(CalendarEvent invitation, CancellationToken ct = default)
    {
        try
        {
            if (await JsonAsync($"{Pim}rawitem/{invitation.Unid}", ct) is not JsonObject document) throw new DominoException(DominoProblem.NotDomino, "Domino sent an event ACMail can't read.");
            var waits = EventParser.IsWaiting(document);
            return (!waits, Text(document["NoticeType"]), EventParser.IsDeclined(document) ? null : EventParser.FromDocument(new(invitation.Unid, "", invitation.Private, invitation.Guests, waits), document));
        }
        catch (DominoException e) when (e.Problem == DominoProblem.Refused) { return null; }
    }

    public Task DeleteEventAsync(string unid, CancellationToken ct = default) =>
        IsUnid(unid) ? SendAsync(HttpMethod.Delete, $"{Calendar}/{unid}", "application/json", ct) : throw new ArgumentException("Not an event id.", nameof(unid));

    public async Task<byte[]> AttachmentAsync(string unid, string name, CancellationToken ct = default)
    {
        if (!IsUnid(unid) || name is "." or "..") throw new ArgumentException("Not an attachment.");
        var file = await SendAsync(HttpMethod.Get, $"{Pim}attachments/{unid}/{Uri.EscapeDataString(name)}", "*/*", ct, limit: ForFiles);
        return file.Length > 0 ? file : throw new DominoException(DominoProblem.Refused, "Domino sent an empty file.");
    }

    private static string Names(JsonNode? value) =>
        value is JsonArray many ? string.Join(", ", many.Select(n => MessageParser.DisplayName(Text(n))).Where(n => n != "")) : MessageParser.DisplayName(Text(value));

    public async Task<MessageContent> MessageAsync(string unid, CancellationToken ct = default)
    {
        if (!IsUnid(unid)) throw new ArgumentException("Not a message id.", nameof(unid));
        // Not "message/", which has an address in place of every name, and "." for a group without one.
        var document = await JsonAsync($"{Pim}rawitem/{unid}", ct) as JsonObject
            ?? throw new DominoException(DominoProblem.NotDomino, "Domino sent a message ACMail can't read.");
        if (MessageParser.HasSender(document)) return MessageParser.FromDocument(document);
        // Mail from outside keeps its headers in the original MIME, not in the document.
        var mime = await SendAsync(HttpMethod.Get, $"{Pim}message/{unid}/mime", "text/plain", ct);
        return MessageParser.FromMime(mime) is { } content ? content with { Flagged = MessageParser.IsFlagged(document) } : MessageParser.FromDocument(document);
    }

    /// <summary>The same message with its pictures filled in.</summary>
    public async Task<MessageContent> PicturesAsync(string unid, MessageContent content, CancellationToken ct = default)
    {
        if (!IsUnid(unid)) throw new ArgumentException("Not a message id.", nameof(unid));
        return MessageParser.WithPictures(content, await SendAsync(HttpMethod.Get, $"{Pim}message/{unid}/mime", "text/plain", ct));
    }

    private async Task<JsonNode?> JsonAsync(string path, CancellationToken ct) =>
        Parse(await SendAsync(HttpMethod.Get, path, "application/json", ct));

    private async Task<byte[]> SendAsync(HttpMethod method, string path, string accept, CancellationToken ct, Func<HttpContent>? content = null, TimeSpan? limit = null)
    {
        var token = await TokenAsync(null, ct);
        for (var again = false; ; again = true)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd(accept);
            request.Content = content?.Invoke(); // Made afresh for a second try, since sending uses it up.
            var (status, body) = await ExchangeAsync(request, limit ?? Usual, ct);
            if (status == HttpStatusCode.Unauthorized && !again) { token = await TokenAsync(token, ct); continue; }
            if ((int)status is >= 200 and < 300) return body;
            throw new DominoException(DominoProblem.Refused, $"Domino refused the request ({(int)status}).") { IsGone = status == HttpStatusCode.NotFound };
        }
    }

    /// <summary>The current token, or a new one when there is none or <paramref name="expired"/> is the current one.</summary>
    private async Task<string> TokenAsync(string? expired, CancellationToken ct)
    {
        if (_token is { } current && current != expired) return current;
        await _signingIn.WaitAsync(ct);
        try
        {
            if (_token is { } other && other != expired) return other;
            if (_passwordRejected) throw WrongPassword();
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/v1/auth")
            {
                Content = JsonBody(new JsonObject { ["username"] = _user, ["password"] = _password })
            };
            var (status, body) = await ExchangeAsync(request, Usual, ct);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _passwordRejected = true;
                throw WrongPassword();
            }
            if ((int)status >= 500) throw new DominoException(DominoProblem.Unreachable, "Domino is having trouble. Try again in a few minutes.");
            var token = (int)status is >= 200 and < 300 ? Text((Parse(body) as JsonObject)?["bearer"]) : "";
            if (token == "") throw new DominoException(DominoProblem.NotDomino, "That address answered, but it isn't a Domino REST API. Check it with whoever runs your Domino server.");
            return _token = token;
        }
        finally { _signingIn.Release(); }
    }

    private async Task<(HttpStatusCode Status, byte[] Body)> ExchangeAsync(HttpRequestMessage request, TimeSpan limit, CancellationToken ct)
    {
        using var timed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timed.CancelAfter(limit);
        try
        {
            using var response = await _http.SendAsync(request, timed.Token);
            return (response.StatusCode, await response.Content.ReadAsByteArrayAsync(timed.Token));
        }
        catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            throw new DominoException(DominoProblem.NotTrusted, "The server's security certificate isn't trusted, so nothing was sent.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new DominoException(DominoProblem.Unreachable, "Can't reach Domino. Check the address and your network connection.")
                { MayBeDone = e is not HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError } };
        }
    }

    private static StringContent JsonBody(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static DominoException WrongPassword() => new(DominoProblem.WrongPassword,
        "Domino did not accept that password. This is your Domino internet password, which can differ from your Notes ID password.");

    private static JsonNode? Parse(byte[] body)
    {
        try { return JsonNode.Parse(body); }
        catch (JsonException) { return null; }
    }

    private static bool IsUnid(string value) => value.Length == 32 && value.All(char.IsAsciiHexDigit);

    internal static string Text(JsonNode? value) => value switch
    {
        null => "",
        JsonArray list => string.Join(", ", list.Select(Text).Where(t => t != "")),
        JsonObject => "",
        _ => value.ToString()
    };

    public void Dispose() => _http.Dispose();
}
