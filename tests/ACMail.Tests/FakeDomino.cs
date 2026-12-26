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

    public sealed record Outgoing(JsonObject People, MimeKit.MimeMessage? Mime);
    public Dictionary<string, Outgoing> Drafts = [];
    public List<Outgoing> SentOut = [];
    /// <summary>Runs when a message is written, before Domino answers. Can throw or refuse.</summary>
    public Func<bool, HttpResponseMessage?> OnWrite = _ => null;

    public static readonly Uri Address = new("https://mail.company.example");
    public List<Mail> Inbox = [], Projects = [], Trash = [];
    /// <summary>Runs after a list has been read, before it is sent.</summary>
    public Func<Task> AfterList = () => Task.CompletedTask;
    public List<string> NewFolders = [];
    public bool RefusesFolders, RefusesDirectory;
    public int DirectoryReads;
    /// <summary>Null once the folder is deleted.</summary>
    public string? ProjectsName = "Projects";
    /// <summary>How much mail was still in the folder when it was deleted.</summary>
    public int? LeftBehind;
    /// <summary>How many messages each change was for.</summary>
    public List<int> Changes = [];
    public bool SortsOtherLists = true, RefusesDrafts;
    public string Password = "right";
    public string Token = "token-1";
    public int SignIns, MessageReads, Lists;
    public bool ReadingMarksRead;
    public HashSet<string> Broken = [];

    public sealed class Entry(int number)
    {
        public string Unid = (0xE0000 + number).ToString("X32");
        public string Title = $"Event {number}", Place = "", Notes = "", Kind = "0", Updated = "1", Privacy = "public";
        public DateTimeOffset Start = DateTime.UtcNow.Date.AddDays(1).AddHours(15), End = DateTime.UtcNow.Date.AddDays(1).AddHours(16);
        public JsonObject People = [];
    }

    public List<Entry> Calendar = [];
    /// <summary>How many events were read on their own, and what was asked of the calendar's list.</summary>
    public int EventReads;
    public List<string> CalendarLists = [];
    public List<JsonObject> SavedEvents = [];
    /// <summary>Documents that only a search finds, by their ids.</summary>
    public Dictionary<string, JsonObject> Notices = [];
    public bool RefusesSearch, IgnoresAnswers;
    public int Searches;
    public List<(string Unid, string Answer)> Answers = [];
    /// <summary>A new or changed event isn't in the list yet.</summary>
    public bool ListLags, RefusesCalendar;
    public Func<HttpRequestMessage, HttpResponseMessage?> Before = _ => null;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Before(request) is { } early) return early;
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/v1/auth")
        {
            Interlocked.Increment(ref SignIns);
            var sent = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            if (sent["scope"] != null && RefusesDirectory) return new(HttpStatusCode.Unauthorized);
            return (string?)sent["password"] == Password ? Json(new JsonObject { ["bearer"] = Token }) : new(HttpStatusCode.Unauthorized);
        }
        if (request.Headers.Authorization?.Parameter != Token) return new(HttpStatusCode.Unauthorized);
        if (path == "/api/v1/query")
        {
            if (((string)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["query"]!).Contains("Group"))
                return Json(new JsonArray(
                    new JsonObject { ["ListName"] = "Everyone", ["Members"] = new JsonArray("CN=Dana Ruiz/O=Company", "CN=Pat Moss/O=Sister Co@SISTER", "private@home.example") },
                    new JsonObject { ["ListName"] = "All Branches", ["InternetAddress"] = "branches@company.example ", ["Members"] = new JsonArray("pmoss@sisterco.example", "help@sisterco.example", "dana@company.example", "") },
                    new JsonObject { ["Members"] = "nameless" }));
            DirectoryReads++;
            return Json(new JsonArray(
                new JsonObject { ["FirstName"] = "Dana", ["LastName"] = "Ruiz", ["FullName"] = new JsonArray("CN=Dana Q Ruiz/O=Company", "dr"), ["ShortName"] = new JsonArray("DRUIZ"), ["InternetAddress"] = "Dana@company.example" },
                new JsonObject { ["FullName"] = "CN=Front Desk/O=Company", ["ShortName"] = "KIOSK", ["InternetAddress"] = "desk@company.example" },
                new JsonObject { ["FirstName"] = "No", ["LastName"] = "Address", ["InternetAddress"] = "" }));
        }
        if (path == "/api/v1/userinfo") return Json(new JsonObject { ["email"] = "sam@company.example" });
        if (request.Method == HttpMethod.Post && path == "/api/pim-v1/label")
        {
            if (RefusesFolders) return new(HttpStatusCode.InternalServerError);
            NewFolders.Add((string)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["DisplayName"]!);
            return new(HttpStatusCode.OK);
        }
        if (request.Method == HttpMethod.Post && path == "/api/pim-v1/message")
        {
            var unid = (70000 + Drafts.Count + 100 * SentOut.Count + 1000 * Trash.Count).ToString("X32");
            Drafts[unid] = new(JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject(), null);
            return Json(new JsonObject { ["@unid"] = unid });
        }
        if (path.StartsWith("/api/pim-v1/label/"))
        {
            if (RefusesFolders) return new(HttpStatusCode.InternalServerError);
            if (request.Method == HttpMethod.Put) ProjectsName = (string)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["labelRenameTo"]!;
            else if (request.RequestUri.Query != "?documentdeletion=NONE") return new(HttpStatusCode.BadRequest);
            else { LeftBehind = Projects.Count; ProjectsName = null; }
            return new(HttpStatusCode.OK);
        }
        if (path.StartsWith("/api/pim-v1/calendar/default")) return await CalendarAsync(request, path, ct);
        if (path.StartsWith("/api/pim-v1/calendarresponse/default/"))
        {
            var id = path.Split('/')[^1];
            if (!Notices.TryGetValue(id, out var asked)) return new(HttpStatusCode.NotFound);
            var answer = (string)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["participantAction"]!;
            Answers.Add((id, answer));
            if (IgnoresAnswers) return new(HttpStatusCode.OK);
            (asked["NoticeType"], asked["RespActTaken"]) = (answer == "declined" ? "R" : answer == "tentative" ? "P" : "A", "1");
            // The document of a new time is done with, and the meeting itself has it from then on.
            if ((string?)asked["ApptUNID"] != id) { asked.Remove("CalendarDateTime"); return new(HttpStatusCode.OK); }
            if (answer == "declined") asked.Remove("CalendarDateTime"); else asked["Form"] = "Appointment";
            return new(HttpStatusCode.OK);
        }
        if (path == "/api/pim-v1/search")
        {
            Searches++;
            if (RefusesSearch) return new(HttpStatusCode.Forbidden);
            var asked = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            var form = ((string)asked["query"]!).Contains("'Notice'") ? "Notice" : "Appointment";
            var all = Notices.Where(n => (string?)n.Value["Form"] == form).Select(n => { var one = n.Value.DeepClone().AsObject(); one.Remove("Body"); one["@meta"] = new JsonObject { ["unid"] = n.Key, ["revision"] = "1" }; return (JsonNode)one; });
            return Json(new JsonObject { ["count"] = Notices.Count, ["result"] = new JsonArray(all.Skip((int)asked["skip"]!).Take((int)asked["count"]!).ToArray()) });
        }
        if (path.StartsWith("/api/pim-v1/rawitem/") && Notices.TryGetValue(path.Split('/')[4], out var notice)) return Json(notice.DeepClone());
        lock (Calendar)
        {
            // Mail is read at the same address.
            if (path.StartsWith("/api/pim-v1/rawitem/") && Calendar.FirstOrDefault(e => e.Unid == path.Split('/')[4]) is { } e)
            {
                EventReads++;
                return Broken.Contains(e.Unid) ? new(HttpStatusCode.NotFound) : Json(new JsonObject
                {
                    ["Subject"] = e.Title, ["CALENDARDATETIME"] = e.Start.ToString("yyyy-MM-ddTHH:mm:ssZ"), ["EndDateTime"] = e.End.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    ["AppointmentType"] = e.Kind, ["Location"] = e.Place, ["Body"] = e.Notes
                });
            }
        }
        if (request.Method == HttpMethod.Put)
        {
            var unid = path.Split('/')[4];
            var send = request.RequestUri.Query.Contains("send=true");
            var mime = MimeKit.MimeMessage.Load(new MemoryStream(Convert.FromBase64String(await request.Content!.ReadAsStringAsync(ct))), ct);
            if (OnWrite(send) is { } refused) return refused;
            Drafts[unid] = Drafts[unid] with { Mime = mime };
            if (send) { SentOut.Add(Drafts[unid]); Drafts.Remove(unid); }
            return new(HttpStatusCode.OK);
        }
        var patch = request.Method == HttpMethod.Patch ? JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject().Single() : default;
        HttpResponseMessage? list = null;
        lock (Inbox)
        {
            if (path.EndsWith("/drafts")) return RefusesDrafts ? new(HttpStatusCode.InternalServerError) : Json(new JsonArray(Drafts.Select(d => (JsonNode)new JsonObject { ["@unid"] = d.Key, ["$62"] = "", ["$55"] = "2030-01-01T00:00:00Z", ["$60"] = (string?)d.Value.People["subject"], ["$66"] = "CN=Lee Park/O=Company" }).ToArray()));
            if (path.EndsWith("/labels")) return Json(new JsonArray([Label("IN", "($Inbox)", true), .. ProjectsName is { } name ? [new JsonObject { ["FolderId"] = "F1", ["View"] = name, ["DisplayName"] = name, ["isFolder"] = true, ["UnreadCount"] = Projects.Count(m => m.Unread) }] : Array.Empty<JsonNode>(), Label("V1", "By size", false), .. NewFolders.Select((n, i) => Label("N" + i, n, true))]));
            if (path.EndsWith("/inbox")) { Lists++; list = List(Inbox, request, true); }
            if (list == null)
            {
            if (request.Method == HttpMethod.Get && path.EndsWith("/messages/F1")) return List(Projects, request, SortsOtherLists);
            // Domino's trash and drafts can't be sorted by every column, and name their columns their own way.
            if (request.Method == HttpMethod.Get && path.Contains("SoftDeletions"))
                return request.RequestUri.Query.Contains("column") ? new(HttpStatusCode.BadRequest) : Json(new JsonArray(Trash.Select(m => (JsonNode)new JsonObject { ["@unid"] = m.Unid, ["$74"] = m.Subject, ["$102"] = "CN=Dana Ruiz/O=Company", ["$68"] = m.Date.ToString("O") }).ToArray()));
            if (path.EndsWith("/sent")) return List(Inbox, request, SortsOtherLists);
            if (request.Method == HttpMethod.Patch)
            {
                Changes.Add(patch.Value!.AsArray().Count);
                foreach (var unid in patch.Value.AsArray().Select(v => (string?)v).ToList())
                {
                    if (Drafts.Remove(unid!)) { Trash.Add(new(0) { Unid = unid! }); continue; }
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

    private async Task<HttpResponseMessage> CalendarAsync(HttpRequestMessage request, string path, CancellationToken ct)
    {
        if (RefusesCalendar) return new(HttpStatusCode.Forbidden);
        var body = request.Content == null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct))!.AsObject();
        if (request.Method == HttpMethod.Get && path.Split('/').Length > 5) lock (Calendar) return new(Calendar.Any(e => e.Unid == path.Split('/')[5]) ? HttpStatusCode.OK : HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        lock (Calendar)
        {
            var one = path.Split('/').Length > 5 ? Calendar.FirstOrDefault(e => e.Unid == path.Split('/')[5]) : null;
            if (request.Method == HttpMethod.Get)
            {
                var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
                CalendarLists.Add(request.RequestUri.Query);
                var (from, to) = (DateTimeOffset.Parse(query["startdate"]!), DateTimeOffset.Parse(query["enddate"]!));
                // As some servers do, with the time of the request in place of the time of the event.
                return Json(new JsonArray(ListLags ? [] : Calendar.Where(e => e.Start < to && e.End > from).Select(e => (JsonNode)new JsonObject
                {
                    ["uid"] = e.Unid, ["title"] = e.Title, ["start"] = DateTimeOffset.UtcNow.ToString("O"), ["duration"] = "PT0S", ["updated"] = e.Updated, ["privacy"] = e.Privacy, ["participants"] = e.People.DeepClone()
                }).ToArray()));
            }
            if (request.RequestUri!.Query is not ("?send=false" or "")) return new(HttpStatusCode.BadRequest);
            if (request.Method == HttpMethod.Delete) return new(one != null && Calendar.Remove(one) ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Put && one == null) return new(HttpStatusCode.NotFound);
            if (one == null) Calendar.Add(one = new(500 + Calendar.Count));
            SavedEvents.Add(body!);
            one.Title = ((string)body!["title"]!).Replace(",", "\\,");
            one.Notes = (string)body["description"]!;
            one.Place = body["locations"]!.AsObject().Select(l => (string?)l.Value!["name"]).FirstOrDefault() ?? "";
            one.Privacy = (string)body["privacy"]!;
            one.Start = DateTimeOffset.Parse((string)body["start"]! + "Z");
            one.End = one.Start + System.Xml.XmlConvert.ToTimeSpan((string)body["duration"]!);
            return Json(new JsonObject { ["unid"] = one.Unid });
        }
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
