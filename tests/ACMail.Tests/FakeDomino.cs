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
        public bool Unread, Flagged;
        public string Body = $"<div>Body of message {number}</div>";
        public string? Mime;
    }

    public static readonly Uri Address = new("https://mail.company.example");
    public List<Mail> Inbox = [], Projects = [], Trash = [];
    /// <summary>Runs after a list has been read, before it is sent.</summary>
    public Func<Task> AfterList = () => Task.CompletedTask;
    public bool SortsOtherLists = true;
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
        var patch = request.Method == HttpMethod.Patch ? JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject().Single() : default;
        HttpResponseMessage? list = null;
        lock (Inbox)
        {
            if (path.EndsWith("/labels")) return Json(new JsonArray(Label("IN", "($Inbox)", true), Label("F1", "Projects", true), Label("V1", "By size", false)));
            if (path.EndsWith("/inbox")) { Lists++; list = List(Inbox, request, true); }
            if (list == null)
            {
            if (request.Method == HttpMethod.Get && path.EndsWith("/messages/F1")) return List(Projects, request, SortsOtherLists);
            if (path.EndsWith("/sent")) return List(Inbox, request, SortsOtherLists);
            if (request.Method == HttpMethod.Patch)
            {
                var unid = (string?)patch.Value!.AsArray().Single();
                var from = new[] { Inbox, Projects, Trash }.First(l => l.Any(m => m.Unid == unid));
                var one = from.Single(m => m.Unid == unid);
                if (Broken.Contains(one.Unid)) return new(HttpStatusCode.InternalServerError);
                if (patch.Key is "unreadOn" or "unreadOff") one.Unread = patch.Key == "unreadOn";
                else if (patch.Key is "quickFlagOn" or "quickFlagOff") one.Flagged = patch.Key == "quickFlagOn";
                else
                {
                    from.Remove(one);
                    (patch.Key == "softDeleteOn" ? Trash : patch.Key == "softDeleteOff" || path.EndsWith("/IN") ? Inbox : Projects).Add(one);
                }
                return new(HttpStatusCode.OK);
            }
            if (path.Contains("/attachments/")) return new(HttpStatusCode.OK) { Content = new StringContent("file: " + Uri.UnescapeDataString(path.Split('/')[^1])) };
            var parts = path.Split('/');
            var mail = Inbox.Concat(Projects).FirstOrDefault(m => m.Unid == parts[4]);
            if (mail == null || Broken.Contains(mail.Unid)) return new(HttpStatusCode.InternalServerError);
            if (path.EndsWith("/mime")) return new(HttpStatusCode.OK) { Content = new StringContent(mail.Mime ?? "") };
            MessageReads++;
            if (ReadingMarksRead) mail.Unread = false;
            var document = new JsonObject { ["Subject"] = mail.Subject, ["Body"] = mail.Body };
            if (mail.Mime == null) { document["INetFrom"] = "Dana Ruiz <dana@company.example>"; document["InetSendTo"] = new JsonArray("sam@company.example", "lee@company.example"); }
            if (mail.Flagged) document["FollowUpStatus"] = "1";
            return Json(document);
            }
        }
        await AfterList();
        return list;
    }

    private static JsonObject Label(string id, string view, bool isFolder) => new() { ["FolderId"] = id, ["View"] = view, ["DisplayName"] = view, ["isFolder"] = isFolder };

    /// <summary>Like Domino, oldest first unless a sort column is given.</summary>
    private static HttpResponseMessage List(List<Mail> mail, HttpRequestMessage request, bool sortable)
    {
        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        if (query["column"] != null && !sortable) return new(HttpStatusCode.BadRequest);
        var rows = query["column"] == null ? mail.OrderBy(m => m.Date) : mail.OrderByDescending(m => m.Date);
        return Json(new JsonArray(rows.Skip(int.Parse(query["skip"] ?? "0")).Take(int.Parse(query["count"]!)).Select(m => (JsonNode)new JsonObject
        {
            ["@unid"] = m.Unid, ["@unread"] = m.Unread, ["$73"] = m.Subject, ["$93"] = "CN=Dana Ruiz/O=Company", ["$70"] = m.Date.ToString("O"), ["$Abstract"] = "Preview",
            ["$65"] = m.Subject, ["$62"] = m.Date.ToString("O"), ["$82"] = new JsonArray("CN=Lee Park/O=Company", "CN=Tom Weller/O=Company")
        }).ToArray()));
    }

    private static HttpResponseMessage Json(JsonNode body) => new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString()) };
}
