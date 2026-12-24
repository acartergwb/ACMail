// Checks which Domino REST API mail calls a server supports, and how fast they are.
// The password is typed here, kept in memory and never written or shown. The results file
// holds statuses, timings, counts and field names, not mail content.
// Usage: ApiProbe <https address> [results file] [--unread-and-folders | --writing | --folders-pictures-people | --people]
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ACMail.Core;

if (args.Length < 1 || !Uri.TryCreate(args[0].TrimEnd('/') + "/", UriKind.Absolute, out var server)
    || (server.Scheme != Uri.UriSchemeHttps && !server.IsLoopback))
{
    Console.WriteLine("Usage: ApiProbe <https address> [results file]");
    return 1;
}
var resultsPath = args.Length > 1 ? args[1] : "probe-results.json";
var results = new JsonArray();

using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All })
{
    BaseAddress = server,
    Timeout = TimeSpan.FromSeconds(30)
};

Console.WriteLine($"Signing in to {server.Host}. Nothing you type here is saved.");
Console.Write("Domino user name: ");
var user = Console.ReadLine() ?? "";
Console.Write("Internet password (hidden): ");
var password = ReadHidden();
Console.WriteLine();

var login = await Call("sign in", HttpMethod.Post, "api/v1/auth", new JsonObject { ["username"] = user, ["password"] = password });
var later = args.Contains("--folders-pictures-people") || args.Contains("--people");
if (!args.Contains("--writing") && !later) password = "";
if (login.Json?["bearer"]?.GetValue<string>() is not { } token)
{
    Console.WriteLine("Sign-in failed. Nothing else was tried.");
    return 2;
}
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

const string Pim = "api/pim-v1/";
if (args.Contains("--writing") || later)
{
    try { if (!later) await Writing(); else if (args.Contains("--people")) await People(); else { await People(); await Pictures(); await NewFolder(); } }
    catch (DominoException e) { Note("stopped", e.Message); }
    Save();
    Console.WriteLine($"\nDone. Results: {Path.GetFullPath(resultsPath)}");
    return 0;
}
await Get("mailbox info", "info");

if (args.Contains("--unread-and-folders"))
{
    await UnreadAndFolders();
    Save();
    Console.WriteLine($"\nDone. Results: {Path.GetFullPath(resultsPath)}");
    return 0;
}

// Paging and order
var all = await Get("inbox, everything", "inbox?count=10000");
var allIds = Ids(all);
await Get("inbox, everything again", "inbox?count=10000");
var first = await Get("inbox, first 50", "inbox?count=50");
var second = await Get("inbox, skip 50", "inbox?count=50&skip=50");
Note("skip works", allIds.Count > 100 && Ids(second).SequenceEqual(allIds.Skip(50).Take(50)));
if (allIds.Count > 50)
{
    var tail = await Get("inbox, last 50 by skip", $"inbox?count=50&skip={allIds.Count - 50}");
    Note("last 50 by skip are the newest", Ids(tail).SequenceEqual(allIds.TakeLast(50)));
}
var newest = allIds.TakeLast(50).ToHashSet();
foreach (var q in new[] { "direction=des", "column=$70&direction=des", "column=%2470&direction=des", "column=Date&direction=des" })
{
    var r = await Get($"inbox, {q}", $"inbox?count=50&{q}");
    Note($"newest first with {q}", Ids(r).Count > 0 && Ids(r).All(newest.Contains));
}
await Get("inbox, document fields", "inbox?count=50&documents=true");
await Get("sent, first 50", "sent?count=50");

// Unread
await Get("messages, first 50", "messages?count=50");
var unread = await Get("messages, unread flag asked for", "messages?count=50&unread=true");
Note("unread=true changes the answer", unread.Text != (await Get("messages, first 50 again", "messages?count=50")).Text);
foreach (var r in new[] { first, unread })
    Values(r, k => k.Contains("read", StringComparison.OrdinalIgnoreCase));

// Folders, drafts, people
var labels = await Get("folders", "labels?includeUnreadCount=true");
await Get("folders, all", "labels/all?includeUnreadCount=true&includeSystemLabels=true");
var folder = Rows(labels).Select(l => l?["FolderId"]?.ToString()).FirstOrDefault(id => !string.IsNullOrEmpty(id));
if (folder != null) await Get("messages in one folder", $"messages/{Uri.EscapeDataString(folder)}?count=50");
await Get("trash", $"messages/{Uri.EscapeDataString("($SoftDeletions)")}?count=50");
await Get("drafts", "drafts?count=50");
await Get("personal address book", "people?count=50");

// Search
foreach (var (type, query) in new[] { ("FT", "meeting"), ("DQL", "Form = 'Memo'") })
    await Call($"search, {type}", HttpMethod.Post, Pim + "search", new JsonObject { ["type"] = type, ["query"] = query, ["count"] = 20, ["skip"] = 0 });

// Opening messages
var recent = allIds.TakeLast(10).Reverse().ToList();
foreach (var id in recent.Take(5)) await Get("open a message", "message/" + id);
var clock = Stopwatch.StartNew();
await Task.WhenAll(recent.Skip(5).Select(id => Get("open a message, 5 at once", "message/" + id)));
Note("5 messages at once, total ms", clock.ElapsedMilliseconds);

await ChangeOneMessage();
Save();
Console.WriteLine($"\nDone. Results: {Path.GetFullPath(resultsPath)}");
return 0;

// How the company directory can be read. Reports names of views and fields, never what is in them.
async Task People()
{
    var signIn = await Call("sign in for the directory", HttpMethod.Post, "api/v1/auth", new JsonObject { ["username"] = user, ["password"] = password, ["scope"] = "directory" });
    if (signIn.Json?["bearer"]?.ToString() is not { } directory) return;
    var mail = http.DefaultRequestHeaders.Authorization;
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", directory);
    const string Query = "api/v1/query?dataSource=directory&action=execute&count=";
    var views = await Call("directory views", HttpMethod.Get, "api/v1/lists?dataSource=directory", null);
    foreach (var view in Rows(views).OfType<JsonObject>().Take(10))
    {
        var title = view["title"]?.ToString() ?? "";
        Note("view", title);
        Kinds(await Call("directory view", HttpMethod.Get, $"api/v1/lists/{Uri.EscapeDataString(title)}?dataSource=directory&count=5&documents=false", null));
        var whole = await Call("directory view, everyone", HttpMethod.Get, $"api/v1/lists/{Uri.EscapeDataString(title)}?dataSource=directory&count=5000&documents=false", null);
        Note("people in it", Rows(whole).Count);
    }
    // Five records first. The rest are only counted when the records are small and hold nothing secret.
    var few = await Call("five people", HttpMethod.Post, Query + "5", new JsonObject { ["query"] = "Form = 'Person'", ["mode"] = "default" });
    Kinds(few);
    var names = Rows(few).OfType<JsonObject>().SelectMany(o => o).Select(p => p.Key).ToList();
    var secret = names.Any(n => Regex.IsMatch(n, "password|certificate|private|publickey", RegexOptions.IgnoreCase));
    Note("holds secrets", secret);
    foreach (var query in new[] { "Form = 'Person' and LastName >= 'S' and LastName < 'T'", "Form = 'Person' and LastName >= 'Sm' and LastName < 'Sn'", "Form = 'Person' and InternetAddress >= 's' and InternetAddress < 't'", "LastName >= 'S' and LastName < 'T'" })
        Note(query, Rows(await Call("directory search", HttpMethod.Post, Query + "20", new JsonObject { ["query"] = query, ["mode"] = "default" })).Count);
    Note("exact match", Rows(await Call("directory exact", HttpMethod.Post, Query + "20", new JsonObject { ["query"] = "Form = 'Person' and FirstName = ?v", ["variables"] = new JsonObject { ["v"] = "John" }, ["mode"] = "default" })).Count);
    if (few.Ok && !secret && Rows(few).Count > 0 && few.Text.Length / Rows(few).Count < 4000)
        Note("everyone", Rows(await Call("everyone", HttpMethod.Post, Query + "5000", new JsonObject { ["query"] = "Form = 'Person'", ["mode"] = "default" })).Count);
    http.DefaultRequestHeaders.Authorization = mail;

    void Kinds(Reply reply)
    {
        foreach (var column in Rows(reply).OfType<JsonObject>().SelectMany(o => o).GroupBy(p => p.Key))
            Note("  " + column.Key, string.Join(" ", column.Select(p => p.Value?.ToString() ?? "").Select(v => v == "" ? "empty" : v.Contains('@') ? "address" : v.StartsWith("CN=") ? "notes name" : v.Contains(", ") ? "last, first" : v.Contains(' ') ? "words" : "word").Distinct()));
    }
}

// How pictures inside messages come back. Reports the shape of each address, with letters and digits blanked out.
async Task Pictures()
{
    var shapes = new Dictionary<string, int>();
    var tried = 0;
    foreach (var id in Ids(await Get("inbox, newest 80", "inbox?count=80&column=$70&direction=des")))
    {
        if ((await Quiet("message/" + id)).Json is not JsonObject document) continue;
        var body = document["Body"] is JsonObject wrapped ? wrapped["content"]?.ToString() ?? "" : document["Body"]?.ToString() ?? "";
        var kind = Regex.IsMatch(body, "^--.+\r?\n[A-Za-z-]+:", RegexOptions.Multiline) ? "raw MIME" : Regex.IsMatch(body, "<[a-z!/]", RegexOptions.IgnoreCase) ? "HTML" : "text";
        kind += document["INetFrom"] == null && document["From"] == null ? ", from outside" : ", from Notes";
        var found = Shapes(body).ToList();
        foreach (var shape in found.Append("(any)")) shapes[$"{kind}: {shape}"] = shapes.GetValueOrDefault($"{kind}: {shape}") + 1;
        if (tried >= 10 || !found.Any(s => !s.StartsWith("http")) && !(kind.StartsWith("text") && kind.EndsWith("outside"))) continue;
        tried++;
        var raw = await Quiet($"message/{id}/mime", "text/plain");
        Note("its MIME", $"{kind} -> status {raw.Status}, {raw.Text.Length / 1000} KB, pictures {Regex.Matches(raw.Text, "^Content-Type: *image/", RegexOptions.Multiline | RegexOptions.IgnoreCase).Count}, with ids {Regex.Matches(raw.Text, "^Content-ID:", RegexOptions.Multiline | RegexOptions.IgnoreCase).Count}");
        var parsed = raw.Text == "" ? null : MessageParser.FromMime(Encoding.Latin1.GetBytes(raw.Text));
        Note("  ACMail would show", parsed == null ? "nothing" : string.Join(" ", Shapes(parsed.Html).GroupBy(s => s).Select(g => $"{g.Key} x{g.Count()}")));
        var page = await Quiet($"message/{id}/body", "text/html");
        Note("its body call", $"status {page.Status}, " + string.Join(" ", Shapes(page.Text).GroupBy(s => s).Select(g => $"{g.Key} x{g.Count()}")));
    }
    foreach (var (shape, count) in shapes.OrderBy(s => s.Key)) Note(shape, count);

    static IEnumerable<string> Shapes(string html) => Regex.Matches(html, "<img\\b[^>]*?\\bsrc\\s*=\\s*[\"']?([^\"'\\s>]+)", RegexOptions.IgnoreCase).Select(m => Shape(m.Groups[1].Value));

    static string Shape(string address)
    {
        if (address.StartsWith("data:")) return address.Split(';')[0];
        if (address.StartsWith("http")) return "http";
        var known = new HashSet<string>(["cid", "FILE", "Body", "body", "FieldElemFormat", "OpenElement", "gif", "jpg", "jpeg", "png", "nsf", "api", "v1", "attachments"]);
        return Regex.Replace(address, "[A-Za-z]+|[0-9]+", m => known.Contains(m.Value) ? m.Value : char.IsDigit(m.Value[0]) ? "9" : "a");
    }
}

async Task<Reply> Quiet(string path, string accept = "application/json")
{
    using var request = new HttpRequestMessage(HttpMethod.Get, Pim + path);
    request.Headers.Accept.ParseAdd(accept);
    try
    {
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        JsonNode? json = null;
        if (accept == "application/json") try { json = JsonNode.Parse(text); } catch (JsonException) { }
        return new Reply((int)response.StatusCode, 0, text, json);
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return new Reply(0, 0, "", null); }
}

// Makes one empty folder with ACMail's own code, looks at it, and removes it again.
async Task NewFolder()
{
    using var domino = new DominoClient(server, user, password);
    password = "";
    var name = "ACMail test " + Random.Shared.Next(10000, 99999);
    var before = (await domino.FoldersAsync()).Own;
    if (before.Any(f => f.Name == name)) { Note("stopped", "that folder already exists"); return; }
    var timer = Stopwatch.StartNew();
    await domino.CreateFolderAsync(name);
    Note("creating took, ms", timer.ElapsedMilliseconds);
    var after = (await domino.FoldersAsync()).Own;
    var made = after.Where(f => before.All(b => b.Id != f.Id)).ToList();
    Note("new folders in the list", made.Count);
    Note("the name matches", made.Count == 1 && made[0].Name == name);
    if (made.Count != 1 || made[0].Name != name) { Console.WriteLine($"Look for a folder called {name} in Notes. If it is there, delete it."); return; }
    Note("it can be opened, messages", (await domino.ListAsync(made[0], 0, 50)).Count);
    await Call("the same name again", HttpMethod.Post, Pim + "label", new JsonObject { ["DisplayName"] = name });
    var twins = (await domino.FoldersAsync()).Own.Where(f => before.All(b => b.Id != f.Id)).ToList();
    Note("folders after asking twice", twins.Count);
    // Only folders this test made, by id and by name.
    foreach (var f in twins.Where(f => f.Name == name)) await Call("remove the test folder", HttpMethod.Delete, Pim + "label/" + Uri.EscapeDataString(f.Id) + "?documentdeletion=NONE", null);
    var left = (await domino.FoldersAsync()).Own;
    Note("your folders are as they were", left.Select(f => f.Id).Order().SequenceEqual(before.Select(f => f.Id).Order()));
    if (left.Any(f => f.Name == name)) Console.WriteLine($"The folder {name} is still there. It is empty, so delete it in Notes.");
}

// Uses ACMail's own sending code. Sends one email, to the person running this, after asking.
async Task Writing()
{
    using var domino = new DominoClient(server, user, password);
    password = "";
    var me = await domino.SignInAsync();
    Note("has a mail address", me.Contains('@'));

    // Which column of the drafts list holds what. Only column names are reported.
    var drafts = await Get("drafts", "drafts?count=50");
    var known = new Dictionary<string, HashSet<string>>();
    foreach (var row in Rows(drafts).OfType<JsonObject>().Take(4))
    {
        var draft = await Get("open a draft", "message/" + Id(row)) is { Json: JsonObject d } ? d : [];
        foreach (var (column, value) in row)
        {
            var text = value?.ToString() ?? "";
            var kind = text == "" ? "empty" : text == draft["Subject"]?.ToString() ? "SUBJECT" : text == draft["SendTo"]?.ToString() ? "SENDTO" : text == draft["$Abstract"]?.ToString() ? "ABSTRACT"
                : DateTimeOffset.TryParse(text, out _) && text.Length > 9 ? "date" : value is JsonArray ? "list" : value!.GetValueKind().ToString();
            (known.TryGetValue(column, out var kinds) ? kinds : known[column] = []).Add(kind);
        }
    }
    foreach (var (column, kinds) in known) Note("drafts column " + column, string.Join(" ", kinds));
    await Get("drafts, newest first by $62", "drafts?count=50&column=$62&direction=des");

    // Accents and curly quotes, a file, and writing over a draft.
    var mark = "ACMail test " + Random.Shared.Next(10000, 99999);
    var subject = mark + " caf\u00e9 \u2013 \u201cquotes\u201d";
    var body = "Accents: \u00e9 \u00fc \u00f1. Dash \u2013 and quotes \u201clike this\u201d.\nSecond line.";
    var file = new OutgoingFile("r\u00e9sum\u00e9 test.txt", Encoding.UTF8.GetBytes("file content \u00e9"));
    var mail = new OutgoingMail([me], [], [], mark + " first try", "First version.");
    var unid = await domino.CreateDraftAsync(me, mail);
    await domino.WriteDraftAsync(unid, me, mail, send: false);
    mail = mail with { Subject = subject, Body = body, Files = [file] };
    await domino.WriteDraftAsync(unid, me, mail, send: false);
    var listed = await Get("drafts with the test in it", "drafts?count=200");
    Note("draft is in the drafts list", Ids(listed).Contains(unid));
    var item = (await Get("the draft as stored", "rawitem/" + unid)).Json as JsonObject;
    Note("stored subject matches after writing over it", item?["Subject"]?.ToString() == subject);
    Note("stored subject", (item?["Subject"]?.ToString() ?? "").Replace(mark, "").Trim());
    Check("draft", await domino.MessageAsync(unid));
    var other = new JsonObject { ["SendTo"] = new JsonArray(me, "nobody@company.example"), ["Subject"] = mark + " changed" };
    await Call("change the people on a draft", HttpMethod.Put, Pim + "message/" + unid, other);
    item = (await Get("the draft after that", "rawitem/" + unid)).Json as JsonObject;
    Note("people can be changed", (item?["SendTo"]?.ToString() ?? "").Contains("nobody@company.example"));

    // The changed draft names an address that doesn't exist, so it is deleted and never sent. That also shows where Trash is.
    await domino.SetDeletedAsync([unid], true);
    Note("deleted draft left the drafts list", !Ids(await Get("drafts after delete", "drafts?count=200")).Contains(unid));
    var labels = Rows(await Get("folders with Domino's own", "labels?includeSystemLabels=true")).OfType<JsonObject>().ToList();
    var system = labels.Where(l => (l["View"]?.ToString() ?? "").StartsWith('(')).ToList();
    foreach (var l in system) Note("Domino view", $"{l["View"]} type {l["Type"]} folder {l["isFolder"]}");
    var places = system.Where(l => Regex.IsMatch(l["View"]!.ToString(), "delet|trash", RegexOptions.IgnoreCase)).Select(l => l["FolderId"]!.ToString())
        .Concat(["($SoftDeletions)", "$SoftDeletions", "($Trash)", "trash"]).Distinct();
    foreach (var place in places)
    {
        var trash = await Get("trash as " + (place.Contains('$') || place == "trash" ? place : "its folder id"), $"messages/{Uri.EscapeDataString(place)}?count=200");
        Note("holds the deleted draft", Ids(trash).Contains(unid));
    }

    Console.WriteLine($"\nNext, one real email goes out. It is sent to you and nobody else: {me}");
    Console.WriteLine($"Subject: {mark} (some accents). It has one small text file.");
    Console.Write("Type yes to send it, or just Enter to stop here: ");
    if (!string.Equals(Console.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase)) { Note("sent", false); return; }

    mail = mail.WithoutRepeats();
    var sentUnid = await domino.CreateDraftAsync(me, mail);
    var timer = Stopwatch.StartNew();
    await domino.WriteDraftAsync(sentUnid, me, mail, send: true);
    Note("sending took, ms", timer.ElapsedMilliseconds);
    Note("still in drafts after sending", Ids(await Get("drafts after sending", "drafts?count=200")).Contains(sentUnid));
    var sent = (await domino.ListAsync(Folder.Sent, 0, 20)).FirstOrDefault(m => m.Subject.Contains(mark));
    Note("in the sent list", sent != null);
    if (sent != null) { Note("sent list shows the person", sent.Sender.Length > 3); Note("sent subject matches", sent.Subject == subject); }
    MailEntry? arrived = null;
    while (arrived == null && timer.Elapsed.TotalSeconds < 60)
    {
        await Task.Delay(3000);
        arrived = (await domino.ListAsync(Folder.Inbox, 0, 20)).FirstOrDefault(m => m.Subject.Contains(mark));
    }
    Note("arrived after, ms", arrived == null ? -1 : timer.ElapsedMilliseconds);
    if (arrived != null)
    {
        Note("arrived subject matches", arrived.Subject == subject);
        var got = await domino.MessageAsync(arrived.Unid);
        Check("arrived", got);
        if (got.Attachments.Count > 0) Note("file arrives unchanged", (await domino.AttachmentAsync(arrived.Unid, got.Attachments[0])).SequenceEqual(file.Content));
        await domino.SetDeletedAsync([arrived.Unid], true);
    }
    if (sent != null && sent.Unid != arrived?.Unid) await domino.SetDeletedAsync([sent.Unid], true);
    Console.WriteLine("The test messages are now in your Trash.");

    void Check(string which, MessageContent content)
    {
        Note($"{which}: accents and quotes intact", content.Text.Contains(body.Split('\n')[0]));
        Note($"{which}: line break kept", content.Text.Contains("this\u201d.\nSecond line."));
        Note($"{which}: file name", content.Attachments.Count == 0 ? "none" : content.Attachments[0]);
    }
}

async Task UnreadAndFolders()
{
    const string Newest = "messages?count=50&unread=true&column=$68&direction=des";
    var inbox = await Get("inbox, newest 50", "inbox?count=50&column=$70&direction=des");
    var inboxIds = Ids(inbox);
    var mail = await Get("all mail, newest 50 with unread", Newest);
    Note("newest inbox messages found in all mail", Ids(mail).Count(inboxIds.Contains));
    Values(mail, k => k == "@unread");
    Values(await Get("inbox, newest 50 with unread", "inbox?count=50&unread=true&column=$70&direction=des"), k => k == "@unread");

    var labels = Rows(await Get("folders", "labels?includeUnreadCount=true")).OfType<JsonObject>().ToList();
    string Text(JsonObject label, string field) => label[field]?.ToString() ?? "";
    var inboxLabel = labels.FirstOrDefault(l => Text(l, "View").Contains("$Inbox"));
    var folders = labels.Where(l => Text(l, "isFolder") == "true" && Text(l, "View") is { Length: > 0 } v && v[0] != '(').ToList();
    Note("inbox is in the folder list", inboxLabel != null);
    Note("own folders", folders.Count);
    foreach (var f in folders.Take(3))
    {
        var listed = await Get("messages in one own folder", $"messages/{Uri.EscapeDataString(Text(f, "FolderId"))}?count=1000");
        Note("folder says / list has", $"{Text(f, "DocumentCount")} / {Rows(listed).Count}");
    }

    Console.WriteLine("\nThe next part changes one inbox message: unread and read, then moves it to one of your folders and back.");
    Console.WriteLine("Pick one you would not mind having to file again. These are your newest:");
    var choices = inboxIds.Where(Ids(mail).Contains).Take(10).ToList();
    for (var i = 0; i < choices.Count; i++)
        Console.WriteLine($"  {i + 1}. {Rows(inbox).First(r => Id(r) == choices[i])?["$73"]}");
    Console.Write("Number, or just Enter to skip: ");
    if (!int.TryParse(Console.ReadLine(), out var n) || n < 1 || n > choices.Count) { Note("changes tested", false); return; }
    var id = choices[n - 1];

    async Task<string?> Unread() => Rows(await Get("read back unread", Newest)).FirstOrDefault(r => Id(r) == id)?["@unread"]?.ToString();
    Task<Reply> Mark(bool unread) => Call(unread ? "mark unread" : "mark read", HttpMethod.Patch, Pim + "messages", new JsonObject { [unread ? "unreadOn" : "unreadOff"] = new JsonArray(id) });
    var wasUnread = await Unread() == "true";
    await Mark(true);
    Note("marked unread, reads back as unread", await Unread() == "true");
    await Mark(false);
    Note("marked read, reads back as read", await Unread() == "false");
    if (wasUnread) await Mark(true);

    if (inboxLabel == null || folders.Count == 0) { Note("move tested", false); return; }
    var target = Text(folders[0], "FolderId");
    Task<Reply> Move(string label) => Call("move", HttpMethod.Patch, Pim + "messages/" + Uri.EscapeDataString(label), new JsonObject { ["move"] = new JsonArray(id) });
    async Task<bool> In(string path) => Ids(await Get("look for the message", path + "?count=10000")).Contains(id);
    var moved = await Move(target);
    Note("moved message is in the folder", await In("messages/" + Uri.EscapeDataString(target)));
    Note("moved message left the inbox", !await In("inbox"));
    if (!moved.Ok) return;
    await Move(Text(inboxLabel, "FolderId"));
    var back = await In("inbox");
    Note("moved back to the inbox", back);
    Note("gone from the folder again", !await In("messages/" + Uri.EscapeDataString(target)));
    if (!back) Console.WriteLine($"The message did not come back to the inbox. Look for it in the folder {Text(folders[0], "DisplayName")}.");
}

async Task ChangeOneMessage()
{
    Console.WriteLine("\nThe next part changes one message: flag, unread and delete, each put back right after.");
    Console.WriteLine("Pick one you would not mind losing. These are your newest:");
    for (var i = 0; i < recent.Count; i++)
    {
        var row = Rows(all).First(r => Id(r) == recent[i]);
        Console.WriteLine($"  {i + 1}. {row?["$73"]}");
    }
    Console.Write("Number, or just Enter to skip: ");
    if (!int.TryParse(Console.ReadLine(), out var n) || n < 1 || n > recent.Count) { Note("changes tested", false); return; }
    var id = recent[n - 1];

    async Task<Reply> Set(string flag) => await Call($"set {flag}", HttpMethod.Patch, Pim + "messages", new JsonObject { [flag] = new JsonArray(id) });
    async Task<string> State(string when)
    {
        var raw = await Get($"raw item {when}", "rawitem/" + id);
        return raw.Text;
    }
    async Task<bool> InInbox(string when) => Ids(await Get($"inbox {when}", "inbox?count=10000")).Contains(id);

    var before = await State("before");
    var flagged = await Set("quickFlagOn");
    Note("flag shows on the message", flagged.Ok && await State("flagged") != before);
    await Set("quickFlagOff");
    // The read state itself has no reliable read-back yet, so only the calls are checked.
    await Set("unreadOn");
    await Set("unreadOff");
    var deleted = await Set("softDeleteOn");
    if (!deleted.Ok) return;
    Note("deleted message left the inbox", !await InInbox("after delete"));
    await Set("softDeleteOff");
    var back = await InInbox("after undo");
    Note("undo delete put it back in the inbox", back);
    if (!back) Console.WriteLine("The message did not come back to the inbox. Look for it in Trash.");
}

Task<Reply> Get(string name, string path) => Call(name, HttpMethod.Get, Pim + path, null);

async Task<Reply> Call(string name, HttpMethod method, string path, JsonNode? body)
{
    using var request = new HttpRequestMessage(method, path);
    if (body != null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
    var timer = Stopwatch.StartNew();
    Reply reply;
    string? caching = null;
    try
    {
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        JsonNode? json = null;
        try { json = JsonNode.Parse(text); } catch (JsonException) { }
        reply = new Reply((int)response.StatusCode, timer.ElapsedMilliseconds, text, json);
        caching = $"etag={response.Headers.ETag != null} modified={response.Content.Headers.LastModified != null}";
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
    {
        reply = new Reply(0, timer.ElapsedMilliseconds, "", null) { Error = e.Message };
    }
    var rows = Rows(reply);
    var fields = (rows.Count > 0 ? rows.OfType<JsonObject>().Take(20).SelectMany(o => o.Select(p => p.Key)) : (reply.Json as JsonObject)?.Select(p => p.Key) ?? []).Distinct().Take(80);
    var entry = new JsonObject
    {
        ["call"] = name, ["status"] = reply.Status, ["ms"] = reply.Ms, ["bytes"] = Encoding.UTF8.GetByteCount(reply.Text), ["rows"] = rows.Count,
        ["fields"] = new JsonArray(fields.Select(f => (JsonNode)f).ToArray()), ["caching"] = caching
    };
    if (!reply.Ok) entry["error"] = reply.Error ?? (reply.Json?["message"]?.ToString() is { } m ? m[..Math.Min(m.Length, 200)] : null);
    lock (results) results.Add(entry);
    Console.WriteLine($"  {(reply.Ok ? "ok  " : "FAIL")} {reply.Status,3} {reply.Ms,6} ms {rows.Count,6} rows  {name}");
    return reply;
}

void Note(string what, object value)
{
    lock (results) results.Add(new JsonObject { ["finding"] = what, ["value"] = JsonSerializer.SerializeToNode(value) });
    Console.WriteLine($"       {what}: {value}");
}

// Counts the values of matching fields, for flags such as unread. Never used on mail text.
void Values(Reply reply, Func<string, bool> match)
{
    foreach (var g in Rows(reply).OfType<JsonObject>().SelectMany(o => o).Where(p => match(p.Key) && p.Value is JsonValue v && v.ToString().Length <= 5).GroupBy(p => $"{p.Key}={p.Value}"))
        Note("field " + g.Key, g.Count());
}

void Save() => File.WriteAllText(resultsPath, results.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

static List<JsonNode?> Rows(Reply r) => r.Json switch
{
    JsonArray a => [.. a],
    JsonObject o when o["result"] is JsonArray a => [.. a],
    JsonObject o when o["items"] is JsonArray a => [.. a],
    _ => []
};

static string? Id(JsonNode? row) => (row as JsonObject)?["@unid"]?.ToString() ?? (row as JsonObject)?["unid"]?.ToString();

static List<string> Ids(Reply r) => Rows(r).Select(Id).Where(id => id != null && Regex.IsMatch(id, "^[0-9A-Fa-f]{32}$")).Select(id => id!).ToList();

static string ReadHidden()
{
    if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
    var typed = new StringBuilder();
    for (var key = Console.ReadKey(true); key.Key != ConsoleKey.Enter; key = Console.ReadKey(true))
    {
        if (key.Key == ConsoleKey.Backspace) { if (typed.Length > 0) typed.Length--; }
        else if (key.KeyChar != '\0') typed.Append(key.KeyChar);
    }
    return typed.ToString();
}

record Reply(int Status, long Ms, string Text, JsonNode? Json)
{
    public string? Error { get; init; }
    public bool Ok => Status is >= 200 and < 300;
}
