using System.Net;
using ACMail.Core;
using Xunit;

namespace ACMail.Tests;

public class ClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly FakeDomino _domino = new();
    private DominoClient Client(string password = "right") => new(FakeDomino.Address, "sam", password, _domino);

    [Fact]
    public async Task Signs_in_and_reads_the_mail_address() => Assert.Equal("sam@company.example", await Client().SignInAsync(Ct));

    [Fact]
    public async Task Sends_a_rejected_password_only_once()
    {
        var client = Client("wrong");
        for (var i = 0; i < 3; i++)
            Assert.Equal(DominoProblem.WrongPassword, (await Assert.ThrowsAsync<DominoException>(() => client.SignInAsync(Ct))).Problem);
        Assert.Equal(1, _domino.SignIns);
    }

    [Fact]
    public async Task Signs_in_again_once_when_the_token_expires()
    {
        var client = Client();
        await client.SignInAsync(Ct);
        _domino.Token = "token-2";
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.ListAsync(Folder.Inbox, 0, 10, Ct)));
        Assert.Equal(2, _domino.SignIns);
    }

    [Theory]
    [InlineData("http://mail.company.example")]
    [InlineData("ftp://mail.company.example")]
    public void Refuses_an_address_without_https(string address) =>
        Assert.Throws<ArgumentException>(() => new DominoClient(new Uri(address), "sam", "right", _domino));

    [Fact]
    public async Task Does_not_follow_a_redirect_with_the_password()
    {
        var hosts = new List<string>();
        _domino.Before = r => { hosts.Add(r.RequestUri!.Host); return new(HttpStatusCode.TemporaryRedirect) { Headers = { Location = new Uri("https://elsewhere.example/") } }; };
        Assert.Equal(DominoProblem.NotDomino, (await Assert.ThrowsAsync<DominoException>(() => Client().SignInAsync(Ct))).Problem);
        Assert.Equal(["mail.company.example"], hosts);
    }

    [Fact]
    public async Task Says_when_the_address_is_not_domino()
    {
        _domino.Before = _ => new(HttpStatusCode.OK) { Content = new StringContent("<html>Welcome</html>") };
        Assert.Equal(DominoProblem.NotDomino, (await Assert.ThrowsAsync<DominoException>(() => Client().SignInAsync(Ct))).Problem);
    }

    [Fact]
    public async Task Says_when_the_server_cannot_be_reached()
    {
        _domino.Before = _ => throw new HttpRequestException("no route");
        Assert.Equal(DominoProblem.Unreachable, (await Assert.ThrowsAsync<DominoException>(() => Client().SignInAsync(Ct))).Problem);
    }

    [Fact]
    public async Task Reads_outside_mail_from_its_mime()
    {
        var mail = new FakeDomino.Mail(1) { Body = "", Mime = "From: Lee Park <lee@vendor.example>\r\nTo: sam@company.example\r\nContent-Type: text/plain\r\n\r\nHello there" };
        _domino.Inbox.Add(mail);
        var content = await Client().MessageAsync(mail.Unid, Ct);
        Assert.Equal(("Lee Park", "Hello there"), (content.From, content.Text));
    }

    [Fact]
    public async Task Never_puts_a_strange_id_in_an_address() =>
        await Assert.ThrowsAsync<ArgumentException>(() => Client().MessageAsync("../../v1/userinfo", Ct));

    [Fact]
    public async Task Marks_mail_read_and_unread()
    {
        var mail = new FakeDomino.Mail(1) { Unread = true };
        _domino.Inbox.Add(mail);
        await Client().SetUnreadAsync([mail.Unid], false, Ct);
        Assert.False(mail.Unread);
        await Client().SetUnreadAsync([mail.Unid], true, Ct);
        Assert.True(mail.Unread);
    }

    [Fact]
    public async Task Fetches_a_file_by_name()
    {
        _domino.Inbox.Add(new(1));
        Assert.Equal("file: a b#1.pdf"u8.ToArray(), await Client().AttachmentAsync(1.ToString("X32"), "a b#1.pdf", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => Client().AttachmentAsync(1.ToString("X32"), "..", Ct));
    }
}
