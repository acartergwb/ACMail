using System.Net;
using System.Security.Cryptography;
using System.Text;
using ACMail.Core;
using Microsoft.Data.Sqlite;
using MimeKit;
using Xunit;

namespace ACMail.Tests;

public sealed class WritingTests : IDisposable
{
    private const string Me = "sam@company.example";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _folder = Directory.CreateTempSubdirectory("acmail-test-").FullName;
    private readonly FakeDomino _domino = new();
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly MailStore _store;
    private readonly Outbox _outbox;

    public WritingTests()
    {
        _store = new MailStore(Path.Combine(_folder, "mail.db"), _key);
        _outbox = new Outbox(new DominoClient(FakeDomino.Address, "sam", "right", _domino), _store, Me);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, true);
    }

    private static StoredMessage Message(string subject = "Printers") => new(1.ToString("X32"), subject, "Dana Ruiz", DateTimeOffset.UnixEpoch, "", false, false);
    private static MessageContent Content(string html = "<p>Hi</p>", string from = "Dana Ruiz <dana@company.example>", string to = "Sam <SAM@company.example>, \"Park, Lee\" <lee@vendor.example>", string cc = "tom@company.example, dana@company.example") =>
        new("Dana Ruiz", to, cc, "<abc@company.example>", html, "Hi", [], FromAddress: from);
    private static OutgoingMail Mail(string subject = "Hello") => new(["Dana <dana@company.example>"], ["lee@vendor.example"], ["secret@company.example"], subject, "Text");
    private Draft Saved(OutgoingMail mail, string? unid = null) { var draft = new Draft(0, unid, mail, DateTimeOffset.UtcNow); return draft with { Id = _store.SaveDraft(draft) }; }

    [Fact]
    public void Reply_goes_to_the_sender_and_reply_all_copies_everyone_but_me_once()
    {
        var reply = OutgoingMail.Reply(Message(), Content(), false, Me, "Sam");
        Assert.Equal(["Dana Ruiz <dana@company.example>"], reply.To);
        Assert.Empty(reply.Cc);
        Assert.Equal(("RE: Printers", "\n\nSam", "<abc@company.example>"), (reply.Subject, reply.Body, reply.InReplyTo));
        Assert.Equal(["lee@vendor.example", "tom@company.example"], OutgoingMail.Reply(Message(), Content(), true, Me, "").Cc.Select(OutgoingMail.BareAddress));
        Assert.Equal("Re: Printers", OutgoingMail.Reply(Message("Re: Printers"), Content(), false, Me, "").Subject);
    }

    [Fact]
    public void Replying_to_my_own_message_goes_to_the_people_i_wrote_to() =>
        Assert.Equal(["lee@vendor.example"], OutgoingMail.Reply(Message(), Content(from: Me, to: "lee@vendor.example"), false, Me, "").To);

    [Fact]
    public void A_sender_known_only_by_notes_name_is_left_for_the_person_to_fill_in() =>
        Assert.Empty(OutgoingMail.Reply(Message(), Content(from: ""), false, Me, "").To);

    [Fact]
    public void Quoted_mail_carries_nothing_dangerous_on()
    {
        var html = OutgoingMail.Forward(Message(), Content("<script>go()</script><img src=\"data:image/png;base64,AA\"><b onclick=\"go()\">Kept</b>"), "").Html();
        Assert.Contains("<b>Kept</b>", html);
        Assert.DoesNotContain("go()", html);
    }

    [Fact]
    public async Task The_message_arrives_as_written_and_bcc_stays_secret()
    {
        var mail = Mail("Caf\u00e9 \u2013 \u201cplans\u201d") with { Body = "a < b\nna\u00efve", InReplyTo = "<abc@company.example>", Files = [new("r\u00e9sum\u00e9.txt", [1, 2, 3])] };
        await _outbox.SendAsync(Saved(mail), Ct);
        var (people, mime) = Assert.Single(_domino.SentOut);
        Assert.Equal("[\"Dana <dana@company.example>\"]", people["to"]!.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal("secret@company.example", (string?)people["bccto"]![0]);
        Assert.Equal(mail.Subject, mime!.Subject);
        Assert.Contains("a &lt; b<br>", mime.HtmlBody);
        Assert.Contains("na\u00efve", WebUtility.HtmlDecode(mime.HtmlBody));
        Assert.Equal("abc@company.example", mime.InReplyTo);
        Assert.Equal("r\u00e9sum\u00e9.txt", Assert.IsAssignableFrom<MimePart>(Assert.Single(mime.Attachments)).FileName);
        Assert.DoesNotContain("secret", Encoding.UTF8.GetString(mail.Mime(Me)));
        Assert.Empty(_store.Drafts());
        Assert.Empty(_domino.Drafts);
    }

    [Fact]
    public async Task Saving_a_draft_again_replaces_the_one_on_domino()
    {
        await _outbox.SaveAsync(Saved(Mail("One")), Ct);
        await _outbox.SaveAsync(Saved(Mail("Two"), _domino.Drafts.Keys.Single()), Ct);
        Assert.Equal("Two", Assert.Single(_domino.Drafts).Value.Mime!.Subject);
        Assert.Empty(_domino.SentOut);
        Assert.Empty(_store.Drafts());
    }

    [Fact]
    public async Task A_refused_send_keeps_the_draft_here_and_leaves_nothing_on_domino()
    {
        _domino.OnWrite = _ => new(HttpStatusCode.InternalServerError);
        await Assert.ThrowsAsync<DominoException>(() => _outbox.SendAsync(Saved(Mail()), Ct));
        Assert.Equal("Hello", Assert.Single(_store.Drafts()).Mail.Subject);
        Assert.Empty(_domino.Drafts);
    }

    [Fact]
    public async Task A_lost_answer_is_not_sent_again()
    {
        var writes = 0;
        _domino.OnWrite = _ => { writes++; throw new HttpRequestException("lost"); };
        var problem = await Assert.ThrowsAsync<DominoException>(() => _outbox.SendAsync(Saved(Mail()), Ct));
        Assert.Contains("Check Sent", problem.Message);
        Assert.Equal(1, writes);
        Assert.Single(_store.Drafts());
    }

    [Fact]
    public async Task Sending_works_when_the_token_has_expired()
    {
        await _outbox.SaveAsync(Saved(Mail()), Ct);
        _domino.Token = "token-2";
        await _outbox.SendAsync(Saved(Mail()), Ct);
        Assert.Single(_domino.SentOut);
    }

    [Theory]
    [InlineData("dana@company.example", true)]
    [InlineData("\"Ruiz, Dana\" <dana@company.example>", true)]
    [InlineData("dana", false)]
    [InlineData("dana@localhost", false)]
    [InlineData("dana@company.example\r\nBcc: x@y.example", false)]
    [InlineData("a@company.example, b@company.example", false)]
    [InlineData("", false)]
    public void Only_real_addresses_are_accepted(string typed, bool ok) => Assert.Equal(ok, OutgoingMail.Address(typed) != null);

    [Fact]
    public void A_draft_can_be_taken_apart_and_continued()
    {
        var mail = OutgoingMail.Reply(Message(), Content("<p>Their <b>words</b></p>"), false, Me, "") with { Body = "My words\nline two" };
        var read = MessageParser.FromMime(mail.Mime(Me))!;
        var again = OutgoingMail.FromDraft(mail.Subject, read, []);
        Assert.Equal((mail.Body, mail.Subject), (again.Body, again.Subject));
        Assert.Contains("Their <b>words</b>", again.Quoted);
        Assert.Equal("Just text", OutgoingMail.FromDraft("s", Content() with { Html = "", Text = "Just text" }, []).Body);
    }

    [Fact]
    public void Suggests_people_from_mail_by_any_word_of_their_name()
    {
        _store.Replace(Folder.Inbox, [new(1.ToString("X32"), "s", "Dana Ruiz", DateTimeOffset.UnixEpoch, "", false)]);
        _store.SaveContent(1.ToString("X32"), Content());
        Assert.Equal(new Person("Dana Ruiz", "dana@company.example"), Assert.Single(_store.People("rui", 5)));
        Assert.Equal("lee@vendor.example", Assert.Single(_store.People("lee", 5)).Address);
        Assert.Empty(_store.People("%", 5));
        Assert.Empty(_store.People("", 5));
    }

    [Fact]
    public void Unsent_work_survives_a_new_version()
    {
        Saved(Mail("Precious"));
        var file = Path.Combine(_folder, "mail.db");
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Password = "raw:" + Convert.ToHexString(_key) }.ToString()))
        {
            c.Open();
            using var command = c.CreateCommand();
            command.CommandText = "PRAGMA user_version = 1";
            command.ExecuteNonQuery();
        }
        Assert.Equal("Precious", Assert.Single(new MailStore(file, _key).Drafts()).Mail.Subject);
    }

    [Fact]
    public void Pictures_in_quoted_mail_travel_beside_the_text()
    {
        var mail = new OutgoingMail(["lee@company.example"], [], [], "FW: x", "Look", "<p>Hi</p><img src=\"data:image/png;base64,iVBORw0KGgo=\"><img src=\"data:image/gif;base64,AAA\">", Files: [new("a.pdf", [1, 2])]);
        var sent = MimeKit.MimeMessage.Load(new MemoryStream(mail.Mime("sam@company.example")), Ct);
        Assert.DoesNotContain("data:image", sent.HtmlBody);
        var read = MessageParser.FromMime(mail.Mime("sam@company.example"))!;
        Assert.Contains("<img src=\"data:image/png;base64,iVBORw0KGgo=\">", read.Html);
        Assert.Equal(["a.pdf"], read.Attachments);
    }
}
