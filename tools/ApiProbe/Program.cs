// Checks which Domino REST API mail calls a server supports, and how fast they are.
// The password is typed here, kept in memory and never written or shown. The results file
// holds statuses, timings, counts and field names, not mail content.
// Usage: ApiProbe <https address> [results file] [--unread-and-folders]
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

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
password = "";
if (login.Json?["bearer"]?.GetValue<string>() is not { } token)
{
    Console.WriteLine("Sign-in failed. Nothing else was tried.");
    return 2;
}
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

const string Pim = "api/pim-v1/";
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
