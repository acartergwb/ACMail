using System.Text.Json.Nodes;
using ACMail.Core;
using Xunit;

namespace ACMail.Tests;

public class ParserTests
{
    private static MessageContent Parse(string body) => MessageParser.FromDocument(new JsonObject { ["From"] = "CN=Dana Ruiz/O=Company", ["Body"] = body });

    [Fact]
    public void Notes_html_becomes_readable_text()
    {
        var content = Parse("<style>p{}</style><div>Hi&nbsp;Sam,</div>\r\n<div><br></div><p>Two <b>things</b>:<br>one &amp; two</p><a href=\"/mail.nsf/0/$FILE/price%20list.pdf\">x</a>");
        Assert.Equal("Hi Sam,\n\nTwo things:\none & two", content.Text);
        Assert.Equal(["price list.pdf"], content.Attachments);
        Assert.Equal("Dana Ruiz", content.From);
    }

    [Fact]
    public void Multipart_in_the_body_is_decoded()
    {
        var content = Parse("This is a multipart message in MIME format.\r\n--=_abc\r\nContent-Type: text/html; charset=UTF-8\r\nContent-Transfer-Encoding: base64\r\n\r\nPHA+Q2Fmw6kgb3BlbjwvcD4=\r\n--=_abc\r\nContent-Type: application/pdf; name=\"a.pdf\"\r\nContent-Disposition: attachment; filename=\"a.pdf\"\r\nContent-Transfer-Encoding: base64\r\n\r\nQUJD\r\n--=_abc--\r\n");
        Assert.Equal("Caf\u00e9 open", content.Text);
        Assert.Equal(["a.pdf"], content.Attachments);
    }

    [Fact]
    public void Plain_text_keeps_its_lines() => Assert.Equal("one\ntwo < three", Parse("one\ntwo < three").Text);

    [Fact]
    public void Deeply_nested_html_does_not_crash() => Assert.Equal("deep", MessageParser.ToText(string.Concat(Enumerable.Repeat("<div>", 20_000)) + "deep"));

    [Theory]
    [InlineData("CN=Dana Ruiz/OU=West/O=Company", "Dana Ruiz")]
    [InlineData("Dana_Ruiz/Company", "Dana Ruiz")]
    [InlineData("\"Ruiz, Dana\" <dana@company.example>", "Ruiz, Dana")]
    [InlineData("<dana@company.example>", "dana@company.example")]
    [InlineData("dana@company.example", "dana@company.example")]
    [InlineData("", "")]
    public void Names_are_shown_plainly(string stored, string shown) => Assert.Equal(shown, MessageParser.DisplayName(stored));

    private const string Png = "iVBORw0KGgo=", Gif = "R0lGODlh";
    private static byte[] Mime(string html, params string[] parts) => System.Text.Encoding.ASCII.GetBytes(
        "From: Dana <dana@company.example>\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\nContent-Type: text/html\r\n\r\n" + html + "\r\n"
        + string.Concat(parts.Select(p => "--b\r\n" + p + "\r\n")) + "--b--\r\n");
    private static string Part(string type, string data, string more) => $"Content-Type: {type}\r\nContent-Transfer-Encoding: base64\r\n{more}\r\n\r\n{data}";

    [Fact]
    public void A_picture_with_a_place_in_the_text_goes_there_and_is_not_a_file()
    {
        var content = MessageParser.FromMime(Mime("<p>Hi</p><img src=\"cid:logo@x\">", Part("image/jpg; name=\"logo.jpg\"", Png, "Content-ID: <logo@x>\r\nContent-Disposition: inline; filename=\"logo.jpg\"")))!;
        Assert.Contains($"<img src=\"data:image/jpeg;base64,{Png}\">", content.Html);
        Assert.Empty(content.Attachments);
    }

    [Fact]
    public void Inline_files_without_a_place_are_listed_and_pictures_are_shown_below()
    {
        var content = MessageParser.FromMime(Mime("<p>Hi</p>", Part("application/pdf", "QUJD", "Content-Disposition: inline; filename=\"a.pdf\""), Part("image/png", Png, "Content-Disposition: inline; filename=\"b.png\"")))!;
        Assert.Equal(["a.pdf", "b.png"], content.Attachments);
        Assert.Contains($"<p>Hi</p>", content.Html);
        Assert.EndsWith($"<p><img src=\"data:image/png;base64,{Png}\"></p>", content.Html);
    }

    [Fact]
    public void An_attached_picture_is_a_file_and_is_not_put_in_the_text()
    {
        var content = MessageParser.FromMime(Mime("<p>Hi</p>", Part("image/png", Png, "Content-Disposition: attachment; filename=\"b.png\"")))!;
        Assert.Equal(["b.png"], content.Attachments);
        Assert.DoesNotContain("<img", content.Html);
    }

    [Fact]
    public void A_file_with_two_names_uses_the_one_domino_answers_to() =>
        Assert.Equal(["ATT1.pdf"], Parse("<p>x</p><a href=\"/m.nsf/0/$FILE/ATT1.pdf/Price%20list.pdf\">x</a>").Attachments);

    [Fact]
    public void Notes_pictures_are_filled_in_and_the_text_stays_as_it_was()
    {
        var notes = Parse("<p>Caf\u00e9</p><img src=\"/icons/ecblank.gif\"><img width=9 src=\"/m.nsf/0/9A/Body/M2.2?OpenElement&FieldElemFormat=png\">");
        Assert.True(MessageParser.LacksPictures(notes));
        var full = MessageParser.WithPictures(notes, Mime("<img src=\"cid:1@x\"><img src=\"cid:2@x\">", Part("image/gif", Gif, "Content-ID: <1@x>"), Part("image/png", Png, "Content-ID: <2@x>")));
        Assert.Equal($"<p>Caf\u00e9</p><img src=\"data:image/gif;base64,{Gif}\"><img width=9 src=\"data:image/png;base64,{Png}\">", full.Html);
        Assert.False(MessageParser.LacksPictures(full));
    }

    [Fact]
    public void Notes_mail_is_left_alone_when_its_mime_is_no_help()
    {
        var notes = Parse("<p>Hi</p><img src=\"/m.nsf/0/9A/Body/M2.2?OpenElement&FieldElemFormat=png\">");
        Assert.Equal(notes, MessageParser.WithPictures(notes, []));
        Assert.False(MessageParser.LacksPictures(Parse("<p>Hi</p><img src=\"https://a.example/x.png?OpenElement\">")));
    }

    private static string To(object names, object? addresses) => MessageParser.FromDocument(new JsonObject { ["From"] = "CN=Dana Ruiz/O=Company", ["INetFrom"] = "dana@company.example", ["SendTo"] = Node(names), ["InetSendTo"] = Node(addresses), ["Body"] = "x" }).To;
    private static JsonNode? Node(object? value) => value is string[] many ? new JsonArray(many.Select(m => (JsonNode)m).ToArray()) : (string?)value;
    private static string[] Shown(string list) => MessageParser.Names(list).Select(p => p.Name + "|" + p.Address).ToArray();

    [Fact]
    public void Names_and_addresses_are_matched_up_and_groups_are_kept()
    {
        var to = To(new[] { "CN=Lee Park/O=Company", "All Branches", "A/P Team (West)", "tom@vendor.example" }, new[] { "lee@company.example", ".", ".", "tom@vendor.example" });
        Assert.Equal(["Lee Park|lee@company.example", "All Branches|", "A/P Team (West)|", "|tom@vendor.example"], Shown(to));
        Assert.Equal(["lee@company.example", "tom@vendor.example"], MessageParser.People(to).Select(OutgoingMail.BareAddress));
    }

    [Fact]
    public void Lists_that_do_not_match_up_lose_nobody()
    {
        Assert.Equal(["All Branches|", "|lee@company.example"], Shown(To(new[] { "CN=Lee Park/O=Company", "All Branches" }, "lee@company.example")));
        Assert.Equal(["All Branches|"], Shown(To("All Branches", null)));
        Assert.Equal(["All Branches|"], Shown(To("All Branches@COMPANY", ".")));
        Assert.Equal(["Everyone|"], Shown(To("Everyone", ".")));
        Assert.Equal(["Sales, \"East\"|"], Shown(To("Sales, \"East\"", ".")));
    }

    [Fact]
    public void The_sender_has_a_name_and_an_address() =>
        Assert.Equal(["Dana Ruiz|dana@company.example"], Shown(MessageParser.FromDocument(new JsonObject { ["From"] = "CN=Dana Ruiz/O=Company", ["INetFrom"] = "dana@company.example", ["Body"] = "x" }).FromAddress));
}
