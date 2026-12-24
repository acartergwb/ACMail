using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ACMail.Core;

public sealed record StoredMessage(string Unid, string Subject, string Sender, DateTimeOffset Date, string Preview, bool Unread, bool Flagged);

/// <summary>The local copy of the mail: one encrypted SQLite file with a full-text index. Safe to use from several threads.</summary>
public sealed class MailStore
{
    /// <summary>How often a message that fails to download is tried before it is left alone until the next full check.</summary>
    private const int MaxFailures = 3;

    /// <summary>Raise this when the tables or the way messages are read change. An older copy is emptied and filled again from Domino.</summary>
    private const int Version = 3;

    /// <summary>Mail deleted here, kept until the next start so a delete can be undone.</summary>
    private static readonly Folder Deleted = new("deleted", "Deleted");
    /// <summary>Not a list on Domino: every message known to be flagged.</summary>
    public static readonly Folder Flagged = new("flagged", "Flagged");

    private readonly string _connection;
    private readonly Lock _writing = new();

    public MailStore(string file, byte[] key)
    {
        // "raw:" gives the cipher the key as it is, which skips the slow step meant for typed passwords.
        _connection = new SqliteConnectionStringBuilder { DataSource = file, Password = "raw:" + Convert.ToHexString(key) }.ToString();
        using var c = Open();
        if (Convert.ToInt32(Command(c, "PRAGMA user_version").ExecuteScalar()) != Version)
            Run(c, "DROP TABLE IF EXISTS message; DROP TABLE IF EXISTS message_words; DROP TABLE IF EXISTS place; DROP TABLE IF EXISTS fact;");
        Run(c, $"""
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS message (
                id INTEGER PRIMARY KEY,
                unid TEXT NOT NULL UNIQUE,
                subject TEXT NOT NULL, sender TEXT NOT NULL, date INTEGER NOT NULL, preview TEXT NOT NULL, unread INTEGER NOT NULL, flagged INTEGER NOT NULL DEFAULT 0,
                has_body INTEGER NOT NULL DEFAULT 0, failures INTEGER NOT NULL DEFAULT 0,
                sent_to TEXT, cc TEXT, message_id TEXT, html TEXT, text TEXT, attachments TEXT);
            CREATE INDEX IF NOT EXISTS message_date ON message (date DESC, id DESC);
            -- Which lists a message is in. One message can be in several.
            CREATE TABLE IF NOT EXISTS place (folder TEXT NOT NULL, id INTEGER NOT NULL, PRIMARY KEY (folder, id)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS place_id ON place (id);
            CREATE VIRTUAL TABLE IF NOT EXISTS message_words USING fts5(subject, people, body);
            CREATE TABLE IF NOT EXISTS fact (name TEXT PRIMARY KEY, value TEXT NOT NULL);
            PRAGMA user_version = {Version};
            DELETE FROM place WHERE folder = '{Deleted.Id}';
            """);
        DropLost(c);
    }

    public IReadOnlyList<StoredMessage> List(Folder folder, int skip, int count) => Read(c => Rows(c, """
        SELECT unid, subject, sender, date, preview, unread, flagged FROM message
        WHERE id IN (SELECT id FROM place WHERE folder = $folder) OR ($folder = 'flagged' AND flagged = 1 AND id NOT IN (SELECT id FROM place WHERE folder = 'deleted'))
        ORDER BY date DESC, id DESC LIMIT $count OFFSET $skip
        """, ("$folder", folder.Id), ("$count", count), ("$skip", skip)));

    /// <summary>Messages holding every word typed. Each word also matches longer words that start with it.</summary>
    public IReadOnlyList<StoredMessage> Search(string typed, int skip, int count)
    {
        var words = typed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(w => w.Any(char.IsLetterOrDigit)).Select(w => $"\"{w.Replace("\"", "\"\"")}\"*").ToList();
        return words.Count == 0 ? [] : Read(c => Rows(c, """
            SELECT m.unid, m.subject, m.sender, m.date, m.preview, m.unread, m.flagged FROM message_words w JOIN message m ON m.id = w.rowid
            WHERE message_words MATCH $words AND m.id NOT IN (SELECT id FROM place WHERE folder = 'deleted') ORDER BY m.date DESC, m.id DESC LIMIT $count OFFSET $skip
            """, ("$words", string.Join(' ', words)), ("$count", count), ("$skip", skip)));
    }

    public MessageContent? Content(string unid) => Read(c =>
    {
        using var command = Command(c, "SELECT sender, sent_to, cc, message_id, html, text, attachments, flagged FROM message WHERE unid = $unid AND has_body = 1", ("$unid", unid));
        using var r = command.ExecuteReader();
        return r.Read() ? new MessageContent(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), JsonSerializer.Deserialize<List<string>>(r.GetString(6))!, r.GetInt32(7) != 0) : null;
    });

    public int Count(Folder folder) => Read(c => Convert.ToInt32(Command(c, "SELECT count(*) FROM place WHERE folder = $folder", ("$folder", folder.Id)).ExecuteScalar()));

    public int UnreadCount(Folder folder) => Read(c => Convert.ToInt32(Command(c,
        "SELECT count(*) FROM message WHERE unread = 1 AND id IN (SELECT id FROM place WHERE folder = $folder)", ("$folder", folder.Id)).ExecuteScalar()));

    public void SetUnread(string unid, bool unread) => Write(c => Run(c, "UPDATE message SET unread = $unread WHERE unid = $unid", ("$unid", unid), ("$unread", unread ? 1 : 0)));

    public void SetFlagged(string unid, bool flagged) => Write(c => Run(c, "UPDATE message SET flagged = $flagged WHERE unid = $unid", ("$unid", unid), ("$flagged", flagged ? 1 : 0)));

    public IReadOnlyList<string> FoldersOf(string unid) => Read(c =>
    {
        using var command = Command(c, "SELECT folder FROM place WHERE id = (SELECT id FROM message WHERE unid = $unid)", ("$unid", unid));
        using var r = command.ExecuteReader();
        var found = new List<string>();
        while (r.Read()) found.Add(r.GetString(0));
        return found;
    });

    public void Move(string unid, Folder from, Folder to) => Write(c =>
    {
        Run(c, "INSERT OR IGNORE INTO place SELECT $to, id FROM message WHERE unid = $unid", ("$to", to.Id), ("$unid", unid));
        return Run(c, "DELETE FROM place WHERE folder = $from AND id = (SELECT id FROM message WHERE unid = $unid)", ("$from", from.Id), ("$unid", unid));
    });

    public void Delete(string unid, Folder from) => Move(unid, from, Deleted);
    public void Restore(string unid, Folder to) => Move(unid, Deleted, to);

    /// <summary>Makes a local list match the whole of Domino's, dropping mail that is no longer in it. True when anything changed.</summary>
    public bool Replace(Folder folder, IReadOnlyCollection<MailEntry> all) => Write(c =>
    {
        Run(c, "UPDATE message SET failures = 0 WHERE failures > 0");
        return Match(c, folder, all, long.MinValue);
    });

    /// <summary>The same for the newest part of a list. Mail older than the oldest entry is left alone.</summary>
    public bool ReplaceNewest(Folder folder, IReadOnlyCollection<MailEntry> newest) =>
        newest.Count > 0 && Write(c => Match(c, folder, newest, newest.Min(e => e.Date).ToUnixTimeMilliseconds()));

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
            INSERT INTO message (unid, subject, sender, date, preview, unread) VALUES ($unid, $subject, $sender, $date, $preview, $unread)
            ON CONFLICT (unid) DO UPDATE SET subject = $subject, sender = $sender, date = $date, preview = $preview, unread = $unread
            WHERE subject <> $subject OR sender <> $sender OR date <> $date OR preview <> $preview OR unread <> $unread
            """, ("$unid", ""), ("$subject", ""), ("$sender", ""), ("$date", 0L), ("$preview", ""), ("$unread", 0));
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
        Run(c, "UPDATE message SET has_body = 1, sent_to = $to, cc = $cc, message_id = $id, html = $html, text = $text, attachments = $files, flagged = $flagged WHERE unid = $unid",
            ("$unid", unid), ("$to", content.To), ("$cc", content.Cc), ("$id", content.MessageId), ("$html", content.Html), ("$text", content.Text), ("$files", JsonSerializer.Serialize(content.Attachments)), ("$flagged", content.Flagged ? 1 : 0));
        return Run(c, """
            INSERT OR REPLACE INTO message_words (rowid, subject, people, body)
            SELECT id, subject, sender || ' ' || $from || ' ' || sent_to || ' ' || cc, text || ' ' || attachments FROM message WHERE unid = $unid
            """, ("$unid", unid), ("$from", content.From));
    });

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
        while (r.Read()) rows.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3)), r.GetString(4), r.GetInt32(5) != 0, r.GetInt32(6) != 0));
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
