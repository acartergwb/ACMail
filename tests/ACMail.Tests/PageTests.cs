using System.Text;
using ACMail.Core;
using Xunit;

namespace ACMail.Tests;

public class PageTests
{
    private static readonly PageColors Colors = new("#202126", "#DCDEE4", "#48C78E", "#34363c", "#ffffff8b");
    private static MessagePage Page(string html, string text = "", bool pictures = false) => MessagePage.Build(new("", "", "", "", html, text, []), Colors, pictures);

    [Fact]
    public void Dangerous_parts_are_taken_out()
    {
        var html = Page("""
            <html><head><base href="https://bad.example/"><meta http-equiv="refresh" content="0;url=https://bad.example"><link rel="preconnect" href="https://bad.example"><style>.a{color:red}</style></head>
            <body onload="go()"><script>go()</script><iframe src="https://bad.example"></iframe><object data="x"></object><img src="x" onerror="go()"><video src="x"></video><button>Claim</button><a href="/m.nsf/0/$FILE/a.pdf">stray</a><a href="https://ok.example" ping="https://bad.example">Hello</a></body></html>
            """).Html;
        foreach (var bad in new[] { "bad.example", "go()", "<script", "<iframe", "<object", "refresh", "<base", "<video", "<button", "stray" }) Assert.DoesNotContain(bad, html);
        Assert.Contains("Hello", html);
        Assert.Contains(".a{color:red}", html);
    }

    [Fact]
    public void The_policy_blocks_everything_but_asked_for_pictures()
    {
        Assert.StartsWith("default-src 'none'; style-src 'unsafe-inline'; img-src data:;", Page("<p>x</p>").Policy);
        Assert.Contains("img-src data: https:;", Page("<p>x</p>", pictures: true).Policy);
        Assert.DoesNotContain("allow-scripts", Page("<p>x</p>").Policy);
    }

    [Theory]
    [InlineData("<img src=\"https://a.example/p.gif\">", true)]
    [InlineData("<div style=\"background:url('http://a.example/p.gif')\">", true)]
    [InlineData("<td background=//a.example/p.gif>", true)]
    [InlineData("<img src=\"data:image/png;base64,AA\">", false)]
    [InlineData("<a href=\"https://a.example\">x</a>", false)]
    public void Knows_when_pictures_are_hidden(string html, bool hidden)
    {
        Assert.Equal(hidden, Page(html).HasHiddenPictures);
        Assert.False(Page(html, pictures: true).HasHiddenPictures);
    }

    [Fact]
    public void Designed_mail_gets_white_paper_and_plain_mail_gets_the_apps_colors()
    {
        Assert.Contains("body{background:#fff", Page("<table bgcolor=\"#eee\"><tr><td>x</table>").Html);
        Assert.Contains("body{background:#202126", Page("<font color=\"black\">x</font>").Html);
    }

    [Fact]
    public void Plain_text_is_escaped_and_links_work()
    {
        var html = Page("", "a <b> & https://a.example/x?y=1&z=2.\nnext").Html;
        Assert.Contains("a &lt;b&gt; &amp; <a href=\"https://a.example/x?y=1&amp;z=2\">https://a.example/x?y=1&amp;z=2</a>.\nnext", html);
    }

    [Fact]
    public void Tags_nested_to_crash_are_shown_as_text() => Assert.Contains("the text", Page(string.Concat(Enumerable.Repeat("<div>", 50_000)) + "x", "the text").Html);

    [Fact]
    public void Pictures_inside_the_message_are_kept_but_not_scripts()
    {
        var mime = "From: dana@company.example\r\nMIME-Version: 1.0\r\nContent-Type: multipart/related; boundary=b\r\n\r\n--b\r\nContent-Type: text/html\r\n\r\n<img src=\"cid:logo\"><img src=\"cid:evil\">\r\n--b\r\nContent-Type: image/png\r\nContent-ID: <logo>\r\nContent-Transfer-Encoding: base64\r\n\r\nQUJD\r\n--b\r\nContent-Type: image/svg+xml\r\nContent-ID: <evil>\r\n\r\n<svg/>\r\n--b--\r\n";
        var html = MessageParser.FromMime(Encoding.UTF8.GetBytes(mime))!.Html;
        Assert.Contains("data:image/png;base64,QUJD", html);
        Assert.Contains("cid:evil", html);
    }

    [Theory]
    [InlineData("..\\..\\Startup\\run.exe", "run.exe")]
    [InlineData("a/b:c?.pdf", "b_c_.pdf")]
    [InlineData("..", "attachment")]
    [InlineData("invoice\u202Efdp.exe", "invoice_fdp.exe")]
    public void File_names_cannot_choose_a_folder(string sent, string safe) => Assert.Equal(safe, SafeFile.Name(sent));

    [Fact]
    public void Saved_files_are_marked_as_from_the_internet()
    {
        var path = Path.Combine(Path.GetTempPath(), $"acmail-test-{Guid.NewGuid():N}.txt");
        try
        {
            SafeFile.Save(path, "x"u8.ToArray());
            Assert.Contains("ZoneId=3", File.ReadAllText(path + ":Zone.Identifier"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Pictures_only_domino_can_reach_are_left_out()
    {
        var html = Page("<img src=\"/icons/ecblank.gif\"><img src=\"//a.example/x.png\"><img src=\"data:image/png;base64,AA\">").Html;
        Assert.DoesNotContain("ecblank", html);
        Assert.Contains("a.example", html);
        Assert.Contains("data:image/png", html);
    }

    [Theory]
    [InlineData("<table border=\"1\"><tr><td>&nbsp;<br></td></tr></table>", false)]
    [InlineData("<table border=1><tr><td><table border=1><tr><td><a href=\"/m.nsf/0/$FILE/a.pdf\">a.pdf</a></td></tr></table></td></tr></table>", false)]
    [InlineData("<table style=\"border:1px solid\"><tr><td> </td></tr></table>", false)]
    [InlineData("<table border=1><tr><td><img src=\"data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7\"></td></tr></table>", false)]
    [InlineData("<table border=1><tr><td><img src=\"data:image/gif;base64,R0lGODlhMAAwAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7\"></td></tr></table>", true)]
    // As found in real Notes mail.
    [InlineData("<table width=\"100%\" border=\"1\"><tr valign=\"top\"><td><img src=\"https://a.example/dot\" width=\"1\" height=\"1\" border=\"0\" alt=\"\"></td></tr></table>", false)]
    [InlineData("<table border=1><tr><td><img src=\"https://a.example/logo\" width=\"100%\" height=\"40\"></td></tr></table>", true)]
    [InlineData("<table border=1><tr><td>Total</td></tr></table>", true)]
    [InlineData("<table border=1><tr><td><img src=\"data:image/png;base64,AA\"></td></tr></table>", true)]
    [InlineData("<table bgcolor=red height=4><tr><td></td></tr></table>", true)]
    public void Empty_boxes_are_left_out(string html, bool kept) => Assert.Equal(kept, Page(html).Html.Contains("<table"));

    [Fact]
    public void Text_size_is_part_of_the_page() => Assert.Contains("html{zoom:1.2}", MessagePage.Build(new("", "", "", "", "<p>x</p>", "", []), Colors with { Zoom = 1.2 }, false).Html);

    [Fact]
    public void The_scroll_bar_goes_with_the_paper()
    {
        string Page(string html) => MessagePage.Build(new("Dana Ruiz", "", "", "", html, "", []), Colors, false).Html;
        Assert.Contains("background:#ffffff8b content-box", Page("<p>Hello</p>"));
        var paper = Page("<table bgcolor=\"#ffffff\"><tr><td>Hello</td></tr></table>");
        Assert.Contains("-corner{background:#fff}", paper);
        Assert.Contains("background:rgba(0,0,0,.45) content-box", paper);
    }

    [Fact]
    public void The_line_under_the_header_never_follows_the_scrolling_as_an_animation()
    {
        // With such an animation the browser sometimes stopped scrolling at the ends of a message.
        var page = Page("<p>Hello</p>").Html;
        Assert.DoesNotContain("@keyframes", page);
        Assert.DoesNotContain("animation-timeline", page);
        Assert.Contains("html::after{position:absolute;background:#202126}", page);
        Assert.Contains("html::after{position:absolute;background:#fff}", Page("<table bgcolor=\"#ffffff\"><tr><td>Hello</td></tr></table>").Html);
    }
}
