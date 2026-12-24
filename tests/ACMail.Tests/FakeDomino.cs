using System.Net;
using System.Text.Json.Nodes;
using System.Web;

namespace ACMail.Tests;

/// <summary>A Domino server in memory, holding invented mail.</summary>
internal sealed class FakeDomino : HttpMessageHandler
{
    public sealed class Mail(int number)
    {
        public string Unid = number.ToString("X32");
        public string Subject = $"Subject {number}";
        public DateTimeOffset Date = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(number);
        public bool Unread;
        public string Body = $"<div>Body of message {number}</div>";
        public string? Mime;
    }

    public static readonly Uri Address = new("https://mail.company.example");
    public List<Mail> Inbox = [];
    public string Password = "right";
    public string Token = "token-1";
    public int SignIns, MessageReads, Lists;
    public bool ReadingMarksRead;
    public HashSet<string> Broken = [];
    public Func<HttpRequestMessage, HttpResponseMessage?> Before = _ => null;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Before(request) is { } early) return early;
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/v1/auth")
        {
            Interlocked.Increment(ref SignIns);
            var sent = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            return (string?)sent["password"] == Password ? Json(new JsonObject { ["bearer"] = Token }) : new(HttpStatusCode.Unauthorized);
        }
        if (request.Headers.Authorization?.Parameter != Token) return new(HttpStatusCode.Unauthorized);
        if (path == "/api/v1/userinfo") return Json(new JsonObject { ["email"] = "sam@company.example" });
        lock (Inbox)
        {
            if (path.EndsWith("/inbox"))
            {
                Lists++;
                var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
                return Json(new JsonArray(Inbox.OrderByDescending(m => m.Date).Skip(int.Parse(query["skip"]!)).Take(int.Parse(query["count"]!)).Select(m => (JsonNode)new JsonObject
                {
                    ["@unid"] = m.Unid, ["@unread"] = m.Unread, ["$73"] = m.Subject, ["$93"] = "CN=Dana Ruiz/O=Company", ["$70"] = m.Date.ToString("O"), ["$Abstract"] = "Preview"
                }).ToArray()));
            }
            var parts = path.Split('/');
            var mail = Inbox.FirstOrDefault(m => m.Unid == parts[4]);
            if (mail == null || Broken.Contains(mail.Unid)) return new(HttpStatusCode.InternalServerError);
            if (path.EndsWith("/mime")) return new(HttpStatusCode.OK) { Content = new StringContent(mail.Mime ?? "") };
            MessageReads++;
            if (ReadingMarksRead) mail.Unread = false;
            var document = new JsonObject { ["Subject"] = mail.Subject, ["Body"] = mail.Body };
            if (mail.Mime == null) { document["INetFrom"] = "Dana Ruiz <dana@company.example>"; document["InetSendTo"] = new JsonArray("sam@company.example", "lee@company.example"); }
            return Json(document);
        }
    }

    private static HttpResponseMessage Json(JsonNode body) => new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString()) };
}
