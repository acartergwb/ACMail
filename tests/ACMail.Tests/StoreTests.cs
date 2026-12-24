using System.Security.Cryptography;
using System.Text;
using ACMail.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ACMail.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("acmail-test-").FullName;
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private string File_ => Path.Combine(_folder, "mail.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    private static MailEntry Entry(int n, string subject = "Hello", bool unread = false) =>
        new(n.ToString("X32"), subject, "Dana Ruiz", DateTimeOffset.UnixEpoch.AddDays(n), "Preview", unread);
    private static MessageContent Content(string text) => new("Dana Ruiz", "sam@company.example", "", "<1@company.example>", "", text, ["report.pdf"]);

    [Fact]
    public void Nothing_readable_reaches_the_disk()
    {
        var store = new MailStore(File_, _key);
        store.Replace(Folder.Inbox, [Entry(1, "Zebra crossing")]);
        store.SaveContent(Entry(1).Unid, Content("Walrus sighting"));
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(_folder))
        {
            var raw = Encoding.UTF8.GetString(File.ReadAllBytes(file));
            Assert.DoesNotContain("SQLite format", raw);
            Assert.DoesNotContain("Zebra", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("walrus", raw, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Throws<SqliteException>(() => new MailStore(File_, RandomNumberGenerator.GetBytes(32)));
        SqliteConnection.ClearAllPools();
        Assert.Equal("Walrus sighting", new MailStore(File_, _key).Content(Entry(1).Unid)!.Text);
    }

    [Fact]
    public void Lists_newest_first_in_pages()
    {
        var store = new MailStore(File_, _key);
        store.Replace(Folder.Inbox, Enumerable.Range(1, 30).Select(n => Entry(n)).ToList());
        Assert.Equal([Entry(20).Unid, Entry(19).Unid], store.List(Folder.Inbox, 10, 2).Select(m => m.Unid));
    }

    [Fact]
    public void Reports_only_real_changes()
    {
        var store = new MailStore(File_, _key);
        Assert.True(store.Replace(Folder.Inbox, [Entry(1, unread: true)]));
        Assert.False(store.Replace(Folder.Inbox, [Entry(1, unread: true)]));
        Assert.True(store.Replace(Folder.Inbox, [Entry(1)]));
        Assert.False(store.List(Folder.Inbox, 0, 10)[0].Unread);
    }

    [Fact]
    public void Replace_drops_what_left_the_inbox_and_keeps_bodies()
    {
        var store = new MailStore(File_, _key);
        store.Replace(Folder.Inbox, [Entry(1, "Apple"), Entry(2, "Banana")]);
        store.SaveContent(Entry(2).Unid, Content("kept"));
        Assert.True(store.Replace(Folder.Inbox, [Entry(2, "Banana"), Entry(3, "Cherry")]));
        Assert.Equal([Entry(3).Unid, Entry(2).Unid], store.List(Folder.Inbox, 0, 10).Select(m => m.Unid));
        Assert.Equal("kept", store.Content(Entry(2).Unid)!.Text);
        Assert.Empty(store.Search("apple", 0, 10));
    }

    [Fact]
    public void Replacing_the_newest_leaves_older_mail_alone()
    {
        var store = new MailStore(File_, _key);
        store.Replace(Folder.Inbox, Enumerable.Range(1, 6).Select(n => Entry(n)).ToList());
        Assert.True(store.ReplaceNewest(Folder.Inbox, [Entry(7), Entry(6), Entry(4)]));
        Assert.Equal(new[] { 7, 6, 4, 3, 2, 1 }.Select(n => Entry(n).Unid), store.List(Folder.Inbox, 0, 10).Select(m => m.Unid));
        Assert.False(store.ReplaceNewest(Folder.Inbox, []));
        Assert.Equal(6, store.Count(Folder.Inbox));
    }

    [Fact]
    public void One_message_can_be_in_two_lists()
    {
        var store = new MailStore(File_, _key);
        var projects = new Folder("F1", "Projects");
        store.Replace(Folder.Inbox, [Entry(1, unread: true), Entry(2)]);
        store.Replace(projects, [Entry(1, unread: true)]);
        store.Add(projects, [Entry(9)]);
        store.Replace(Folder.Inbox, [Entry(2)]);
        Assert.Equal(0, store.UnreadCount(Folder.Inbox));
        Assert.Equal([Entry(9).Unid, Entry(1).Unid], store.List(projects, 0, 10).Select(m => m.Unid));
        store.SetUnread([Entry(1).Unid], false);
        Assert.Equal(0, store.UnreadCount(projects));
        store.Replace(projects, []);
        Assert.Single(store.Search("dana", 0, 10));
    }

    [Fact]
    public void A_copy_from_an_older_version_starts_again()
    {
        var store = new MailStore(File_, _key);
        store.Replace(Folder.Inbox, [Entry(1)]);
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = File_, Password = "raw:" + Convert.ToHexString(_key) }.ToString()))
        {
            c.Open();
            using var command = c.CreateCommand();
            command.CommandText = "PRAGMA user_version = 1";
            command.ExecuteNonQuery();
        }
        Assert.Equal(0, new MailStore(File_, _key).Count(Folder.Inbox));
    }

    [Fact]
    public void Finds_words_in_subject_people_body_and_files()
    {
        var store = new MailStore(File_, _key);
        store.Replace(Folder.Inbox, [Entry(1, "Printer"), Entry(2, "Lunch")]);
        Assert.Single(store.Search("print", 0, 10));
        store.SaveContent(Entry(2).Unid, Content("Meet at the harbor"));
        foreach (var typed in new[] { "harb", "lunch meet", "report.pdf", "sam@company" }) Assert.Equal(Entry(2).Unid, Assert.Single(store.Search(typed, 0, 10)).Unid);
        Assert.Equal(2, store.Search("dana", 0, 10).Count);
        foreach (var typed in new[] { "\"", "* OR", "NEAR(", "a\" OR \"b", "-", "'; DROP TABLE message;" }) store.Search(typed, 0, 10);
        Assert.Equal(2, store.Count(Folder.Inbox));
    }

    [Fact]
    public void A_damaged_or_foreign_copy_is_replaced_with_an_empty_one()
    {
        var data = new DataFolder(_folder);
        data.OpenMail().Replace(Folder.Inbox, [Entry(1)]);
        Assert.Equal(1, data.OpenMail().Count(Folder.Inbox));
        SqliteConnection.ClearAllPools();
        File.WriteAllBytes(Path.Combine(_folder, "mail.key"), [1, 2, 3]);
        Assert.Equal(0, data.OpenMail().Count(Folder.Inbox));
        SqliteConnection.ClearAllPools();
        File.WriteAllBytes(File_, RandomNumberGenerator.GetBytes(8192));
        Assert.Equal(0, data.OpenMail().Count(Folder.Inbox));
    }

    [Fact]
    public void Removing_the_app_leaves_nothing_behind()
    {
        var folder = Path.Combine(_folder, "removed");
        var data = new DataFolder(folder);
        var account = new Account($"https://{Guid.NewGuid():N}.example", "sam", "sam@company.example");
        data.SaveAccount(account);
        PasswordStore.Save(account, "secret");
        data.Signature = "Sam";
        data.OpenMail();
        data.RemoveAll();
        Assert.False(Directory.Exists(folder));
        Assert.Null(PasswordStore.Read(account));
    }

    [Fact]
    public void Password_is_kept_by_windows_and_removed_on_sign_out()
    {
        var data = new DataFolder(_folder);
        var account = new Account($"https://{Guid.NewGuid():N}.example", "sam", "sam@company.example");
        try
        {
            data.SaveAccount(account);
            PasswordStore.Save(account, "p\u00e4ss word");
            Assert.Equal("p\u00e4ss word", PasswordStore.Read(account));
            Assert.Null(PasswordStore.Read(account with { User = "lee" }));
            data.OpenMail();
        }
        finally { data.SignOut(account); }
        Assert.Null(PasswordStore.Read(account));
        Assert.Equal(new Account(account.Server, "", ""), data.LoadAccount());
        Assert.Equal(["settings.json"], Directory.GetFiles(_folder).Select(Path.GetFileName));
    }
}
