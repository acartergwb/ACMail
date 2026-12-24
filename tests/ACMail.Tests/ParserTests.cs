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
}
