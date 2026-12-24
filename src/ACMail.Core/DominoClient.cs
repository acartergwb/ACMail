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
}

/// <summary>One row of the inbox list.</summary>
public sealed record InboxEntry(string Unid, string Subject, string Sender, DateTimeOffset Date, string Preview, bool Unread);

/// <summary>
/// The calls ACMail makes to the Domino REST API. The token lives in this object only.
/// After Domino rejects the password once, nothing more is sent with it: repeated failures
/// could lock the account.
/// </summary>
public sealed class DominoClient : IDisposable
{
    private const string Pim = "api/pim-v1/";
    // Column names in the inbox view.
    private const string DateColumn = "$70", SubjectColumn = "$73", SenderColumn = "$93", PreviewColumn = "$Abstract";

    private readonly HttpClient _http;
    private readonly string _user, _password;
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
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    /// <summary>https anywhere, or http on this computer for testing.</summary>
    public static bool IsAllowed(Uri server) =>
        server.IsAbsoluteUri && (server.Scheme == Uri.UriSchemeHttps || (server.Scheme == Uri.UriSchemeHttp && server.IsLoopback));

    /// <summary>Signs in and returns the person's mail address.</summary>
    public async Task<string> SignInAsync(CancellationToken ct = default)
    {
        await TokenAsync(null, ct);
        var info = await JsonAsync("api/v1/userinfo", ct);
        return Text(info?["email"]);
    }

    public async Task<IReadOnlyList<InboxEntry>> InboxAsync(int skip, int count, CancellationToken ct = default)
    {
        var json = await JsonAsync($"{Pim}inbox?count={count}&skip={skip}&unread=true&column={DateColumn}&direction=des", ct);
        if (json is not JsonArray rows) throw new DominoException(DominoProblem.NotDomino, "Domino sent an inbox list ACMail can't read.");
        return rows.OfType<JsonObject>().Where(r => IsUnid(Text(r["@unid"]))).Select(r => new InboxEntry(
            Text(r["@unid"]).ToUpperInvariant(), Text(r[SubjectColumn]), MessageParser.DisplayName(Text(r[SenderColumn])),
            MessageParser.Date(Text(r[DateColumn])), Text(r[PreviewColumn]), Text(r["@unread"]) == "true")).ToList();
    }

    public async Task<MessageContent> MessageAsync(string unid, CancellationToken ct = default)
    {
        if (!IsUnid(unid)) throw new ArgumentException("Not a message id.", nameof(unid));
        var document = await JsonAsync($"{Pim}message/{unid}", ct) as JsonObject
            ?? throw new DominoException(DominoProblem.NotDomino, "Domino sent a message ACMail can't read.");
        if (MessageParser.HasSender(document)) return MessageParser.FromDocument(document);
        // Mail from outside keeps its headers in the original MIME, not in the document.
        var mime = await SendAsync(HttpMethod.Get, $"{Pim}message/{unid}/mime", "text/plain", ct);
        return MessageParser.FromMime(mime) ?? MessageParser.FromDocument(document);
    }

    private async Task<JsonNode?> JsonAsync(string path, CancellationToken ct) =>
        Parse(await SendAsync(HttpMethod.Get, path, "application/json", ct));

    private async Task<byte[]> SendAsync(HttpMethod method, string path, string accept, CancellationToken ct)
    {
        var token = await TokenAsync(null, ct);
        for (var again = false; ; again = true)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd(accept);
            var (status, body) = await ExchangeAsync(request, ct);
            if (status == HttpStatusCode.Unauthorized && !again) { token = await TokenAsync(token, ct); continue; }
            if ((int)status is >= 200 and < 300) return body;
            throw new DominoException(DominoProblem.Refused, $"Domino refused the request ({(int)status}).");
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
                Content = new StringContent(new JsonObject { ["username"] = _user, ["password"] = _password }.ToJsonString(), Encoding.UTF8, "application/json")
            };
            var (status, body) = await ExchangeAsync(request, ct);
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

    private async Task<(HttpStatusCode Status, byte[] Body)> ExchangeAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await _http.SendAsync(request, ct);
            return (response.StatusCode, await response.Content.ReadAsByteArrayAsync(ct));
        }
        catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            throw new DominoException(DominoProblem.NotTrusted, "The server's security certificate isn't trusted, so nothing was sent.");
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new DominoException(DominoProblem.Unreachable, "Can't reach Domino. Check the address and your network connection.");
        }
    }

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
