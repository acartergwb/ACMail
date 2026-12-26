using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ACMail.Core;

public sealed record StoredMessage(string Unid, string Subject, string Sender, DateTimeOffset Date, string Preview, bool Unread, bool Flagged, bool HasFiles = false);

/// <param name="FullName">The name on a person's Notes mail, which can differ from the usual one, such as by a middle initial.</param>
public sealed record Person(string Name, string Address, string ShortName = "", string FullName = "");

public enum MailSort { Newest, Oldest, Sender, Subject }

/// <summary>Which messages of a list to show, and in what order. Messages must pass everything that is set.</summary>
public sealed record MailFilter(bool Unread = false, bool Flagged = false, bool Files = false, MailSort Sort = MailSort.Newest)
{
    public static readonly MailFilter None = new();
    public bool HidesSome => Unread || Flagged || Files;
}

/// <summary>A message being written. <see cref="Unid"/> is set once a copy is on Domino.</summary>
public sealed record Draft(long Id, string? Unid, OutgoingMail Mail, DateTimeOffset Changed);

/// <summary>The local copy of the mail: one encrypted SQLite file with a full-text index. Safe to use from several threads.</summary>
public sealed class MailStore
{
    /// <summary>How often a message that fails to download is tried before it is left alone until the next full check.</summary>
    private const int MaxFailures = 3;

    /// <summary>Raise this when the tables or the way messages are read change. An older copy is emptied and filled again from Domino.</summary>
    private const int Version = 7;

    /// <summary>Not a list on Domino: every message known to be flagged.</summary>
    public static readonly Folder Flagged = new("flagged", "Flagged");

    /// <summary>A name in place of an address, when one is known.</summary>
    private const string ShownSender = "CASE WHEN sender LIKE '%@%' THEN coalesce((SELECT name FROM colleague WHERE address = lower(sender)), (SELECT name FROM person WHERE address = lower(sender) AND name NOT LIKE '%@%'), sender) ELSE sender END";

    /// <summary>What was downloaded is sure. Until then, the list says whether there are files.</summary>
    private const string HasFiles = "(CASE WHEN has_body = 1 THEN attachments <> '[]' ELSE coalesce(has_files, 0) END)";

    private readonly string _connection;
    private readonly Lock _writing = new();

    public MailStore(string file, byte[] key)
    {
        // "raw:" gives the cipher the key as it is, which skips the slow step meant for typed passwords.
        _connection = new SqliteConnectionStringBuilder { DataSource = file, Password = "raw:" + Convert.ToHexString(key) }.ToString();
        using var c = Open();
        if (Convert.ToInt32(Command(c, "PRAGMA user_version").ExecuteScalar()) != Version)
            Run(c, "DROP TABLE IF EXISTS message; DROP TABLE IF EXISTS message_words; DROP TABLE IF EXISTS place; DROP TABLE IF EXISTS fact; DROP TABLE IF EXISTS person; DROP TABLE IF EXISTS colleague; DROP TABLE IF EXISTS event;");
        Run(c, $"""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS message (
                id INTEGER PRIMARY KEY,
                unid TEXT NOT NULL UNIQUE,
                subject TEXT NOT NULL, sender TEXT NOT NULL, date INTEGER NOT NULL, preview TEXT NOT NULL, unread INTEGER NOT NULL, flagged INTEGER NOT NULL DEFAULT 0,
                has_body INTEGER NOT NULL DEFAULT 0, failures INTEGER NOT NULL DEFAULT 0,
                sent_to TEXT, cc TEXT, message_id TEXT, html TEXT, text TEXT, attachments TEXT, from_address TEXT, bcc TEXT, has_files INTEGER);
            CREATE INDEX IF NOT EXISTS message_date ON message (date DESC, id DESC);
            -- Which lists a message is in. One message can be in several.
            CREATE TABLE IF NOT EXISTS place (folder TEXT NOT NULL, id INTEGER NOT NULL, PRIMARY KEY (folder, id)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS place_id ON place (id);
            CREATE VIRTUAL TABLE IF NOT EXISTS message_words USING fts5(subject, people, body);
            CREATE TABLE IF NOT EXISTS person (address TEXT PRIMARY KEY, name TEXT NOT NULL, seen INTEGER NOT NULL);
            -- The company directory. "person" holds people from mail on this computer, and how often each is on it.
            CREATE TABLE IF NOT EXISTS colleague (address TEXT PRIMARY KEY, name TEXT NOT NULL, short TEXT NOT NULL, full TEXT NOT NULL);
            -- Unsent work, not a copy of anything on Domino. Never dropped when Version changes.
            CREATE TABLE IF NOT EXISTS draft (id INTEGER PRIMARY KEY AUTOINCREMENT, unid TEXT, mail TEXT NOT NULL, changed INTEGER NOT NULL);
            -- Inbox mail that rules have had their one look at, or that the person put there. Never dropped either: mail must not be sorted twice.
            CREATE TABLE IF NOT EXISTS sorted (unid TEXT PRIMARY KEY) WITHOUT ROWID;
            -- Inbox mail on its way to a folder. Kept, so that a big move goes on after a restart.
            CREATE TABLE IF NOT EXISTS to_move (unid TEXT PRIMARY KEY, folder TEXT NOT NULL, mark_read INTEGER NOT NULL) WITHOUT ROWID;
            -- How much is unread in the person's own folders, which are never listed here in full.
            CREATE TABLE IF NOT EXISTS unread_in (folder TEXT PRIMARY KEY, count INTEGER NOT NULL);
            -- The calendar. "starts" is the first time of an event that repeats.
            CREATE TABLE IF NOT EXISTS event (unid TEXT PRIMARY KEY, stamp TEXT NOT NULL, starts INTEGER NOT NULL, event TEXT NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS fact (name TEXT PRIMARY KEY, value TEXT NOT NULL);
            PRAGMA user_version = {Version};
            DELETE FROM place WHERE folder = '{Folder.Trash.Id}';
            """);
        DropLost(c);
    }

    /// <param name="keep">A message to list even if the filter would hide it, such as the one being read, which is no longer unread.</param>
    public IReadOnlyList<StoredMessage> List(Folder folder, int skip, int count, MailFilter? filter = null, string? keep = null) => Read(c => Rows(c, $$"""
        SELECT unid, subject, {{ShownSender}}, date, preview, unread, flagged, {{HasFiles}} FROM message
        WHERE (id IN (SELECT id FROM place WHERE folder = $folder) OR ($folder = 'flagged' AND flagged = 1 AND id NOT IN (SELECT id FROM place WHERE folder = 'trash')))
        {{Only(filter)}} ORDER BY {{Order(filter)}} LIMIT $count OFFSET $skip
        """, ("$folder", folder.Id), ("$count", count), ("$skip", skip), ("$keep", keep ?? "")));

    private static string Only(MailFilter? filter)
    {
        var all = new[] { filter is { Unread: true } ? "unread = 1" : "", filter is { Flagged: true } ? "flagged = 1" : "", filter is { Files: true } ? HasFiles : "" }.Where(p => p != "").ToList();
        return all.Count == 0 ? "AND $keep = $keep" : $"AND (({string.Join(" AND ", all)}) OR unid = $keep)";
    }

    private static string Order(MailFilter? filter) => filter?.Sort switch
    {
        MailSort.Oldest => "date, id",
        MailSort.Sender => ShownSender + " COLLATE NOCASE, date DESC, id DESC",
        // Answers stay with what they answer.
        MailSort.Subject => "trim(CASE WHEN subject LIKE 're:%' OR subject LIKE 'fw:%' THEN substr(subject, 4) WHEN subject LIKE 'fwd:%' THEN substr(subject, 5) ELSE subject END) COLLATE NOCASE, date DESC, id DESC",
        _ => "date DESC, id DESC"
    };

    /// <summary>Messages holding every word typed. Each word also matches longer words that start with it.</summary>
    public IReadOnlyList<StoredMessage> Search(string typed, int skip, int count, MailFilter? filter = null, string? keep = null)
    {
        var words = typed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(w => w.Any(char.IsLetterOrDigit)).Select(w => $"\"{w.Replace("\"", "\"\"")}\"*").ToList();
        return words.Count == 0 ? [] : Read(c => Rows(c, $$"""
            SELECT unid, subject, {{ShownSender}}, date, preview, unread, flagged, {{HasFiles}} FROM message
            WHERE id IN (SELECT rowid FROM message_words WHERE message_words MATCH $words) AND id NOT IN (SELECT id FROM place WHERE folder = 'trash')
            {{Only(filter)}} ORDER BY {{Order(filter)}} LIMIT $count OFFSET $skip
            """, ("$words", string.Join(' ', words)), ("$count", count), ("$skip", skip), ("$keep", keep ?? "")));
    }

    public MessageContent? Content(string unid) => Read(c =>
    {
        using var command = Command(c, "SELECT sender, sent_to, cc, message_id, html, text, attachments, flagged, from_address, bcc FROM message WHERE unid = $unid AND has_body = 1", ("$unid", unid));
        using var r = command.ExecuteReader();
        return r.Read() ? new MessageContent(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), JsonSerializer.Deserialize<List<string>>(r.GetString(6))!, r.GetInt32(7) != 0, r.GetString(8), r.GetString(9)) : null;
    });

    public int Count(Folder folder) => Read(c => Convert.ToInt32(Command(c, "SELECT count(*) FROM place WHERE folder = $folder", ("$folder", folder.Id)).ExecuteScalar()));

    public int FlaggedCount() => Read(c => Convert.ToInt32(Command(c, "SELECT count(*) FROM message WHERE flagged = 1 AND id NOT IN (SELECT id FROM place WHERE folder = 'trash')").ExecuteScalar()));

    public int UnreadCount(Folder folder) => Read(c => Convert.ToInt32(Command(c,
        "SELECT count(*) FROM message WHERE unread = 1 AND id IN (SELECT id FROM place WHERE folder = $folder)", ("$folder", folder.Id)).ExecuteScalar()));

    /// <summary>Unread mail that arrived after a moment, such as when the person last looked.</summary>
    public int UnreadSince(Folder folder, DateTimeOffset moment) => Read(c => Convert.ToInt32(Command(c,
        "SELECT count(*) FROM message WHERE unread = 1 AND date > $moment AND id IN (SELECT id FROM place WHERE folder = $folder)", ("$folder", folder.Id), ("$moment", moment.ToUnixTimeMilliseconds())).ExecuteScalar()));

    /// <summary>Which of these are new and unread. None when the list here is empty, since then everything would be.</summary>
    public IReadOnlyList<MailEntry> Arrivals(Folder folder, IReadOnlyList<MailEntry> newest) => Read(c =>
    {
        // Older mail that turns up, such as a message moved back to the inbox, hasn't just arrived.
        if (Command(c, "SELECT max(date) FROM message WHERE id IN (SELECT id FROM place WHERE folder = $folder)", ("$folder", folder.Id)).ExecuteScalar() is not long last) return (IReadOnlyList<MailEntry>)[];
        using var known = Command(c, "SELECT 1 FROM message WHERE unid = $unid", ("$unid", ""));
        return newest.Where(m =>
        {
            if (!m.Unread || m.Date.ToUnixTimeMilliseconds() < last) return false;
            known.Parameters[0].Value = m.Unid;
            return known.ExecuteScalar() == null;
        }).ToList();
    });

    /// <summary>Drops the copy of what is on Domino, to be filled again. Unsent work stays.</summary>
    public void StartOver() => Write(c => Run(c, "DELETE FROM message; DELETE FROM message_words; DELETE FROM place; DELETE FROM event; DELETE FROM fact WHERE name = $asked", ("$asked", SyncEngine.DirectoryAsked)));

    public void SetUnread(IReadOnlyList<string> unids, bool unread) => Each(unids, """
        UPDATE unread_in SET count = max(0, count + CASE $on WHEN 1 THEN 1 ELSE -1 END) WHERE folder IN (SELECT folder FROM place WHERE id = (SELECT id FROM message WHERE unid = $unid AND unread <> $on));
        UPDATE message SET unread = $on WHERE unid = $unid;
        """, ("$on", unread ? 1 : 0));

    public void SetFlagged(IReadOnlyList<string> unids, bool flagged) => Each(unids, "UPDATE message SET flagged = $on WHERE unid = $unid", ("$on", flagged ? 1 : 0));

    private void Each(IReadOnlyList<string> unids, string sql, params (string, object)[] values) => Write(c =>
    {
        using var command = Command(c, sql, [("$unid", ""), .. values]);
        foreach (var unid in unids) { command.Parameters[0].Value = unid; command.ExecuteNonQuery(); }
        return true;
    });

    public IReadOnlyList<string> FoldersOf(string unid) => Read(c =>
    {
        using var command = Command(c, "SELECT folder FROM place WHERE id = (SELECT id FROM message WHERE unid = $unid)", ("$unid", unid));
        using var r = command.ExecuteReader();
        var found = new List<string>();
        while (r.Read()) found.Add(r.GetString(0));
        return found;
    });

    public void Move(IReadOnlyList<string> unids, Folder from, Folder to) => Each(unids, """
        UPDATE unread_in SET count = count + 1 WHERE folder = $to AND EXISTS (SELECT 1 FROM message WHERE unid = $unid AND unread = 1 AND id NOT IN (SELECT id FROM place WHERE folder = $to));
        UPDATE unread_in SET count = max(0, count - 1) WHERE folder = $from AND EXISTS (SELECT 1 FROM message WHERE unid = $unid AND unread = 1 AND id IN (SELECT id FROM place WHERE folder = $from));
        INSERT OR IGNORE INTO place SELECT $to, id FROM message WHERE unid = $unid;
        DELETE FROM place WHERE folder = $from AND id = (SELECT id FROM message WHERE unid = $unid);
        """, ("$to", to.Id), ("$from", from.Id));

    public void Delete(IReadOnlyList<string> unids, Folder from) => Move(unids, from, Folder.Trash);
    public void Restore(IReadOnlyList<string> unids, Folder to) => Move(unids, Folder.Trash, to);

    /// <summary>Makes a local list match the whole of Domino's, dropping mail that is no longer in it. True when anything changed.</summary>
    public bool Replace(Folder folder, IReadOnlyCollection<MailEntry> all) => Write(c =>
    {
        Run(c, "UPDATE message SET failures = 0 WHERE failures > 0");
        return Match(c, folder, all, long.MinValue);
    });

    /// <summary>The same for the newest part of a list. Mail older than the oldest entry is left alone.</summary>
    public bool ReplaceNewest(Folder folder, IReadOnlyCollection<MailEntry> newest) =>
        newest.Count > 0 && Write(c => Match(c, folder, newest, newest.Min(e => e.Date).ToUnixTimeMilliseconds()));

    public void SaveUnreadIn(IReadOnlyDictionary<string, int> folders) => Write(c =>
    {
        Run(c, "DELETE FROM unread_in");
        foreach (var (folder, count) in folders) Run(c, "INSERT INTO unread_in VALUES ($folder, $count)", ("$folder", folder), ("$count", count));
        return true;
    });

    /// <summary>For a folder that has just been listed here in full.</summary>
    public void CountUnreadIn(Folder folder) => Write(c => Run(c,
        "UPDATE unread_in SET count = (SELECT count(*) FROM message WHERE unread = 1 AND id IN (SELECT id FROM place WHERE folder = $folder)) WHERE folder = $folder", ("$folder", folder.Id)));

    public IReadOnlyDictionary<string, int> UnreadIn() => Read(c =>
    {
        using var command = Command(c, "SELECT folder, count FROM unread_in");
        using var r = command.ExecuteReader();
        var found = new Dictionary<string, int>();
        while (r.Read()) found[r.GetString(0)] = r.GetInt32(1);
        return found;
    });

    /// <summary>Inbox mail that rules haven't looked at. Older mail that turns up isn't new, so it is left alone.</summary>
    public IReadOnlyList<string> Unsorted(DateTimeOffset since) => Read(c =>
    {
        using var command = Command(c, "SELECT unid FROM message WHERE date > $since AND id IN (SELECT id FROM place WHERE folder = 'inbox') AND unid NOT IN (SELECT unid FROM sorted)", ("$since", since.ToUnixTimeMilliseconds()));
        using var r = command.ExecuteReader();
        var found = new List<string>();
        while (r.Read()) found.Add(r.GetString(0));
        return found;
    });

    public void SetSorted(IReadOnlyList<string> unids) => Each(unids, "INSERT OR IGNORE INTO sorted VALUES ($unid)");

    public void SetToMove(IReadOnlyList<string> unids, Folder to, bool markRead) =>
        Each(unids, "INSERT OR REPLACE INTO to_move VALUES ($unid, $folder, $read)", ("$folder", to.Id), ("$read", markRead ? 1 : 0));

    public void ForgetToMove(IReadOnlyList<string> unids) => Each(unids, "DELETE FROM to_move WHERE unid = $unid");
    public void ForgetToMove(Folder to) => Write(c => Run(c, "DELETE FROM to_move WHERE folder = $folder", ("$folder", to.Id)));
    public void RedirectToMove(Folder from, Folder to) => Write(c => Run(c, "UPDATE to_move SET folder = $to WHERE folder = $from", ("$from", from.Id), ("$to", to.Id)));

    /// <summary>What is still to be moved, leaving out what has left the inbox some other way.</summary>
    public IReadOnlyList<(string Unid, string Folder, bool MarkRead, bool Unread)> ToMove() => Write(c =>
    {
        Run(c, "DELETE FROM to_move WHERE unid NOT IN (SELECT unid FROM message WHERE id IN (SELECT id FROM place WHERE folder = 'inbox'))");
        using var command = Command(c, "SELECT m.unid, t.folder, t.mark_read, m.unread FROM to_move t JOIN message m ON m.unid = t.unid ORDER BY t.folder, m.date DESC");
        using var r = command.ExecuteReader();
        var found = new List<(string, string, bool, bool)>();
        while (r.Read()) found.Add((r.GetString(0), r.GetString(1), r.GetInt32(2) != 0, r.GetInt32(3) != 0));
        return found;
    });

    /// <summary>The inbox as rules see it, newest first, or only some of it.</summary>
    public IReadOnlyList<InboxMail> ForRules(IReadOnlyCollection<string>? only = null) => Read(c =>
    {
        // Until a message is downloaded its sender may be known by name only. A name two people share says nothing.
        var known = new Dictionary<string, string?>(StringComparer.CurrentCultureIgnoreCase);
        using (var people = Command(c, "SELECT name, full, address FROM colleague UNION ALL SELECT name, '', address FROM person WHERE name NOT LIKE '%@%'"))
        using (var r = people.ExecuteReader())
            while (r.Read())
                foreach (var name in new[] { r.GetString(0), r.GetString(1) }.Distinct().Where(n => n != ""))
                    known[name] = known.TryGetValue(name, out var other) && other != r.GetString(2) ? null : r.GetString(2);
        using var command = Command(c, $"SELECT unid, {ShownSender}, sender, subject, has_body, from_address, sent_to, cc, text, attachments, has_files, unread FROM message WHERE id IN (SELECT id FROM place WHERE folder = 'inbox') ORDER BY date DESC, id DESC");
        using var row = command.ExecuteReader();
        var found = new List<InboxMail>();
        while (row.Read())
        {
            if (only?.Contains(row.GetString(0)) == false) continue;
            var (whole, sender) = (row.GetInt32(4) != 0, row.GetString(2));
            var address = whole && row.GetString(5) != "" ? OutgoingMail.BareAddress(row.GetString(5)) : sender.Contains('@') ? OutgoingMail.BareAddress(sender) : known.GetValueOrDefault(sender);
            found.Add(new(row.GetString(0), row.GetString(1), address, whole ? [.. MessageParser.Names(row.GetString(6)), .. MessageParser.Names(row.GetString(7))] : null,
                row.GetString(3), whole ? row.GetString(8) : null, whole ? row.GetString(9) != "[]" : row.IsDBNull(10) ? null : row.GetInt32(10) != 0, row.GetInt32(11) != 0, whole));
        }
        return found;
    });

    /// <summary>Adds older rows to a list and drops nothing.</summary>
    public bool Add(Folder folder, IReadOnlyCollection<MailEntry> older) => Write(c => SaveIn(c, folder, older));

    private static bool Match(SqliteConnection c, Folder folder, IReadOnlyCollection<MailEntry> entries, long after)
    {
        var changed = SaveIn(c, folder, entries);
        Run(c, "CREATE TEMP TABLE IF NOT EXISTS keep (unid TEXT PRIMARY KEY); DELETE FROM keep;");
        using (var keep = Command(c, "INSERT OR IGNORE INTO keep VALUES ($unid)", ("$unid", "")))
            foreach (var entry in entries) { keep.Parameters[0].Value = entry.Unid; keep.ExecuteNonQuery(); }
        var gone = Run(c, "DELETE FROM place WHERE folder = $folder AND id IN (SELECT id FROM message WHERE date > $after AND unid NOT IN (SELECT unid FROM keep))", ("$folder", folder.Id), ("$after", after));
        if (gone == 0) return changed;
        DropLost(c);
        return true;
    }

    /// <summary>Drops messages that are no longer in any list.</summary>
    private static void DropLost(SqliteConnection c) =>
        Run(c, "DELETE FROM message_words WHERE rowid IN (SELECT id FROM message WHERE id NOT IN (SELECT id FROM place)); DELETE FROM message WHERE id NOT IN (SELECT id FROM place);");

    private static bool SaveIn(SqliteConnection c, Folder folder, IEnumerable<MailEntry> entries)
    {
        var changed = 0;
        using var save = Command(c, """
            INSERT INTO message (unid, subject, sender, date, preview, unread, has_files) VALUES ($unid, $subject, $sender, $date, $preview, $unread, $files)
            ON CONFLICT (unid) DO UPDATE SET subject = $subject, sender = $sender, date = $date, preview = $preview, unread = $unread, has_files = coalesce($files, has_files)
            WHERE subject <> $subject OR sender <> $sender OR date <> $date OR preview <> $preview OR unread <> $unread OR coalesce($files, has_files) IS NOT has_files
            """, ("$unid", ""), ("$subject", ""), ("$sender", ""), ("$date", 0L), ("$preview", ""), ("$unread", 0), ("$files", DBNull.Value));
        // Searchable by subject and sender at once, before the body arrives.
        using var index = Command(c, """
            INSERT INTO message_words (rowid, subject, people, body)
            SELECT id, subject, sender, preview FROM message WHERE unid = $unid AND NOT EXISTS (SELECT 1 FROM message_words WHERE rowid = message.id)
            """, ("$unid", ""));
        using var put = Command(c, "INSERT OR IGNORE INTO place SELECT $folder, id FROM message WHERE unid = $unid", ("$folder", folder.Id), ("$unid", ""));
        foreach (var e in entries)
        {
            save.Parameters["$unid"].Value = e.Unid;
            save.Parameters["$subject"].Value = e.Subject;
            save.Parameters["$sender"].Value = e.Sender;
            save.Parameters["$date"].Value = e.Date.ToUnixTimeMilliseconds();
            save.Parameters["$preview"].Value = e.Preview;
            save.Parameters["$unread"].Value = e.Unread ? 1 : 0;
            save.Parameters["$files"].Value = e.HasFiles is { } files ? files ? 1 : 0 : DBNull.Value;
            var saved = save.ExecuteNonQuery();
            put.Parameters["$unid"].Value = e.Unid;
            changed += put.ExecuteNonQuery() + saved;
            if (saved == 0) continue;
            index.Parameters["$unid"].Value = e.Unid;
            index.ExecuteNonQuery();
        }
        return changed > 0;
    }

    /// <summary>Inbox messages without a body here yet, looking only at the <paramref name="newest"/> ones.</summary>
    public IReadOnlyList<string> WithoutBody(int newest, int count, bool includeUnread) => Read(c =>
    {
        using var command = Command(c, "SELECT unid FROM (SELECT * FROM message WHERE id IN (SELECT id FROM place WHERE folder = 'inbox') ORDER BY date DESC, id DESC LIMIT $newest) WHERE has_body = 0 AND failures < $max AND (unread = 0 OR $all) LIMIT $count",
            ("$newest", newest), ("$max", MaxFailures), ("$all", includeUnread ? 1 : 0), ("$count", count));
        using var r = command.ExecuteReader();
        var found = new List<string>();
        while (r.Read()) found.Add(r.GetString(0));
        return found;
    });

    public void SaveContent(string unid, MessageContent content) => Write(c =>
    {
        // The sender shown in the list stays as Domino's list has it.
        Run(c, "UPDATE message SET has_body = 1, sent_to = $to, cc = $cc, message_id = $id, html = $html, text = $text, attachments = $files, flagged = $flagged, from_address = $address, bcc = $bcc WHERE unid = $unid",
            ("$address", content.FromAddress), ("$bcc", content.Bcc), ("$unid", unid), ("$to", content.To), ("$cc", content.Cc), ("$id", content.MessageId), ("$html", content.Html), ("$text", content.Text), ("$files", JsonSerializer.Serialize(content.Attachments)), ("$flagged", content.Flagged ? 1 : 0));
        foreach (var one in MessageParser.People(content.FromAddress).Concat(MessageParser.People(content.To)).Concat(MessageParser.People(content.Cc)))
        {
            var name = MessageParser.DisplayName(one);
            Run(c, "INSERT INTO person VALUES ($address, $name, 1) ON CONFLICT (address) DO UPDATE SET seen = seen + 1, name = CASE WHEN $name LIKE '%@%' THEN name ELSE $name END",
                ("$address", OutgoingMail.BareAddress(one)), ("$name", name));
        }
        return Run(c, """
            INSERT OR REPLACE INTO message_words (rowid, subject, people, body)
            SELECT id, subject, sender || ' ' || $from || ' ' || sent_to || ' ' || cc, text || ' ' || attachments FROM message WHERE unid = $unid
            """, ("$unid", unid), ("$from", content.From));
    });

    public void SaveDirectory(AddressBook book) => Write(c =>
    {
        var changed = Run(c, "DELETE FROM colleague");
        using var add = Command(c, "INSERT OR IGNORE INTO colleague VALUES ($address, $name, $short, $full)", ("$address", ""), ("$name", ""), ("$short", ""), ("$full", ""));
        foreach (var p in book.Listed)
        {
            (add.Parameters[0].Value, add.Parameters[1].Value, add.Parameters[2].Value, add.Parameters[3].Value) = (p.Address, p.Name, p.ShortName, p.FullName);
            changed += add.ExecuteNonQuery();
        }
        // A name from real mail is better than one worked out from an address.
        foreach (var p in book.FromGroups)
            changed += Run(c, "INSERT INTO person VALUES ($address, $name, 0) ON CONFLICT (address) DO UPDATE SET name = $name WHERE name LIKE '%@%' AND $name NOT LIKE '%@%'", ("$address", p.Address), ("$name", p.Name));
        return changed;
    });

    /// <summary>The address of a person or group known by name. Null when it isn't known, or more than one has that name.</summary>
    public string? AddressOf(string name) => Read(c =>
    {
        using var command = Command(c, "SELECT address FROM colleague WHERE name = $name COLLATE NOCASE OR full = $name COLLATE NOCASE LIMIT 2", ("$name", name));
        using var r = command.ExecuteReader();
        return r.Read() && r.GetString(0) is var address && !r.Read() ? address : null;
    });

    /// <summary>A message with addresses for everyone it has by name only, so that they can be answered.</summary>
    public MessageContent WithAddresses(MessageContent content) => content with
    {
        To = MessageParser.WithAddresses(content.To, AddressOf), Cc = MessageParser.WithAddresses(content.Cc, AddressOf), Bcc = MessageParser.WithAddresses(content.Bcc, AddressOf)
    };

    /// <summary>
    /// People whose name, address or short name has a word starting with what was typed. The company
    /// directory comes first, then people from mail on this computer, each with the most mailed first.
    /// </summary>
    public IReadOnlyList<Person> People(string typed, int count) => Read(c =>
    {
        var like = typed.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        if (like == "%") return (IReadOnlyList<Person>)[];
        using var command = Command(c, """
            SELECT name, address FROM (
                SELECT c.name, c.address, c.short, 1 AS listed, coalesce(p.seen, 0) AS seen FROM colleague c LEFT JOIN person p ON p.address = c.address
                UNION ALL SELECT name, address, '', 0, seen FROM person WHERE address NOT IN (SELECT address FROM colleague))
            WHERE name LIKE $like ESCAPE '\' OR name LIKE '% ' || $like ESCAPE '\' OR address LIKE $like ESCAPE '\' OR short LIKE $like ESCAPE '\' OR short LIKE '% ' || $like ESCAPE '\'
            ORDER BY listed DESC, seen DESC, name LIMIT $count
            """, ("$like", like), ("$count", count));
        using var r = command.ExecuteReader();
        var found = new List<Person>();
        while (r.Read()) found.Add(new(r.GetString(0), r.GetString(1)));
        return found;
    });

    /// <summary>The names of people known by address, from the directory or from mail.</summary>
    public IReadOnlyDictionary<string, string> NamesOf(IEnumerable<string> addresses) => Read(c =>
    {
        var found = new Dictionary<string, string>();
        using var command = Command(c, "SELECT coalesce((SELECT name FROM colleague WHERE address = $a), (SELECT name FROM person WHERE address = $a AND name NOT LIKE '%@%'))", ("$a", ""));
        foreach (var address in addresses.Distinct())
        {
            command.Parameters[0].Value = address;
            if (command.ExecuteScalar() is string name) found[address] = name;
        }
        return found;
    });

    /// <summary>Keeps a draft on this computer. An id of 0 makes a new one. Returns the id.</summary>
    public long SaveDraft(Draft draft) => Write(c => Convert.ToInt64(Command(c, "INSERT OR REPLACE INTO draft (id, unid, mail, changed) VALUES (nullif($id, 0), $unid, $mail, $changed) RETURNING id",
        ("$id", draft.Id), ("$unid", (object?)draft.Unid ?? DBNull.Value), ("$mail", JsonSerializer.Serialize(draft.Mail)), ("$changed", draft.Changed.ToUnixTimeMilliseconds())).ExecuteScalar()));

    /// <summary>Drafts that aren't safely on Domino yet, newest first.</summary>
    public IReadOnlyList<Draft> Drafts() => Read(c =>
    {
        using var command = Command(c, "SELECT id, unid, mail, changed FROM draft ORDER BY changed DESC");
        using var r = command.ExecuteReader();
        var found = new List<Draft>();
        while (r.Read()) found.Add(new(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1), JsonSerializer.Deserialize<OutgoingMail>(r.GetString(2))!, DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3))));
        return found;
    });

    public void RemoveDraft(long id) => Write(c => Run(c, "DELETE FROM draft WHERE id = $id", ("$id", id)));

    // ---- the calendar

    public IReadOnlyList<CalendarEvent> Events() => Read(c =>
    {
        using var command = Command(c, "SELECT event FROM event");
        using var r = command.ExecuteReader();
        var found = new List<CalendarEvent>();
        while (r.Read()) found.Add(JsonSerializer.Deserialize<CalendarEvent>(r.GetString(0))!);
        return found;
    });

    /// <summary>What is known of each event here: how it looked in Domino's list, and when it starts.</summary>
    public IReadOnlyDictionary<string, (string Stamp, DateTimeOffset Starts)> EventStamps() => Read(c =>
    {
        using var command = Command(c, "SELECT unid, stamp, starts FROM event");
        using var r = command.ExecuteReader();
        var found = new Dictionary<string, (string, DateTimeOffset)>();
        while (r.Read()) found[r.GetString(0)] = (r.GetString(1), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(2)));
        return found;
    });

    public void SaveEvent(CalendarEvent e, string stamp) => Write(c => Run(c, "INSERT OR REPLACE INTO event VALUES ($unid, $stamp, $starts, $event)",
        ("$unid", e.Unid), ("$stamp", stamp), ("$starts", e.Times[0].Start.ToUnixTimeMilliseconds()), ("$event", JsonSerializer.Serialize(e))));

    public void RemoveEvents(IReadOnlyList<string> unids) => Each(unids, "DELETE FROM event WHERE unid = $unid");

    public void BodyFailed(string unid) => Write(c => Run(c, "UPDATE message SET failures = failures + 1 WHERE unid = $unid", ("$unid", unid)));

    public string? Fact(string name) => Read(c => Command(c, "SELECT value FROM fact WHERE name = $name", ("$name", name)).ExecuteScalar() as string);
    public void SetFact(string name, string value) => Write(c => Run(c, "INSERT OR REPLACE INTO fact VALUES ($name, $value)", ("$name", name), ("$value", value)));

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connection);
        c.Open();
        // Sorting and temporary tables stay in memory, so no mail is written to disk unencrypted.
        Run(c, "PRAGMA temp_store = MEMORY; PRAGMA synchronous = NORMAL;");
        return c;
    }

    private T Read<T>(Func<SqliteConnection, T> work)
    {
        using var c = Open();
        return work(c);
    }

    private T Write<T>(Func<SqliteConnection, T> work)
    {
        lock (_writing)
        {
            using var c = Open();
            Run(c, "BEGIN IMMEDIATE");
            try
            {
                var result = work(c);
                Run(c, "COMMIT");
                return result;
            }
            catch { Run(c, "ROLLBACK"); throw; }
        }
    }

    private static IReadOnlyList<StoredMessage> Rows(SqliteConnection c, string sql, params (string, object)[] values)
    {
        using var command = Command(c, sql, values);
        using var r = command.ExecuteReader();
        var rows = new List<StoredMessage>();
        while (r.Read()) rows.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3)), r.GetString(4), r.GetInt32(5) != 0, r.GetInt32(6) != 0, r.GetInt32(7) != 0));
        return rows;
    }

    private static int Run(SqliteConnection c, string sql, params (string, object)[] values)
    {
        using var command = Command(c, sql, values);
        return command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection c, string sql, params (string Name, object Value)[] values)
    {
        var command = c.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
