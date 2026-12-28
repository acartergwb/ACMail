using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace ACMail.Core;

/// <summary>Colors for the page, as CSS values, and how large it is drawn.</summary>
/// <param name="Bar">For the scroll bar.</param>
public sealed record PageColors(string Back, string Text, string Link, string Line, string Bar, double Zoom = 1);

/// <summary>
/// A message as a page that is safe to show. The policy is the real protection: it goes out as
/// a header, so nothing in the message can change it, and it blocks scripts, frames, forms and
/// everything from the internet. Taking tags out covers what a policy can't, such as
/// refreshing to another address or looking up a host name early.
/// </summary>
public sealed partial record MessagePage(string Html, string Policy, bool HasHiddenPictures)
{
    private const int MaxDepth = 400;

    public static MessagePage Build(MessageContent content, PageColors colors, bool showPictures)
    {
        var (styles, body) = content.Html == "" ? ("", PlainText(content.Text)) : Clean(content.Html) ?? ("", PlainText(content.Text));
        // Mail with its own background was designed for white paper. Everything else follows
        // the app's colors and font, since Notes puts its own small font on every line.
        var paper = content.Html != "" && Background().IsMatch(content.Html);
        var look = paper
            ? "body{background:#fff;color:#1b1c21}"
            : $"body{{background:{colors.Back};color:{colors.Text}}}body *{{color:inherit!important;font-family:inherit!important}}body font:not([size]),body font[size='2'],body font[size='3']{{font-size:inherit!important}}body a,body a *{{color:{colors.Link}!important}}";
        // On white paper the bar is always a dark one, also when the rest of the app is dark.
        var (track, bar) = paper ? ("#fff", "rgba(0,0,0,.45)") : (colors.Back, colors.Bar);
        var html = $$"""
            <!doctype html><html><head><meta charset="utf-8"><title>Message</title>{{styles}}<style>
            html{zoom:{{colors.Zoom.ToString(CultureInfo.InvariantCulture)}}}@media(max-width:559px){body{padding:4px 20px 32px!important} }body{margin:0;padding:4px 32px 32px;font:15px/1.6 'Segoe UI Variable Text','Segoe UI',sans-serif;overflow-wrap:anywhere}
            /* A line under the message's header, only once the message has been scrolled: until then it is under a cover, which scrolls away with the page.
               Not an animation that follows the scrolling. With one, the browser sometimes stopped scrolling at the ends of a message. */
            html::before,html::after{content:"";z-index:2147483647;top:0;left:0;right:0;height:1px;pointer-events:none}html::before{position:fixed;background:{{colors.Line}}}html::after{position:absolute;background:{{track}}}
            /* The same scroll bar as in the app's lists: a thin line, which gets wider when it is pointed at. */
            ::-webkit-scrollbar{width:12px;height:12px}::-webkit-scrollbar-track,::-webkit-scrollbar-corner{background:{{track}}}::-webkit-scrollbar-thumb{min-height:32px;border:5px solid transparent;border-radius:6px;background:{{bar}} content-box}::-webkit-scrollbar-thumb:hover,::-webkit-scrollbar-thumb:active{border-width:3px}
            img{max-width:100%;height:auto}.plain{white-space:pre-wrap;max-width:700px}{{look}}
            </style></head><body>{{body}}</body></html>
            """;
        var policy = $"default-src 'none'; style-src 'unsafe-inline'; img-src data:{(showPictures ? " https:" : "")}; form-action 'none'; base-uri 'none'; frame-ancestors 'none'; sandbox allow-popups allow-top-navigation-by-user-activation";
        return new MessagePage(html, policy, !showPictures && OnlinePicture().IsMatch(content.Html));
    }

    /// <summary>A message's HTML made safe to send on inside another one, without its own styles.</summary>
    public static string ForQuoting(string html, string text)
    {
        if (html == "" || Clean(html) is not var (_, body)) return "<div>" + WebUtility.HtmlEncode(text).Replace("\n", "<br>\r\n") + "</div>";
        return body;
    }

    public static string WithoutPictures(string html) => EmbeddedPicture().Replace(html, "");

    private static (string Styles, string Body)? Clean(string html)
    {
        // Tags nested too deeply could crash the parser. Such a message is shown as text.
        var document = new HtmlDocument { OptionMaxNestedChildNodes = MaxDepth };
        try { document.LoadHtml(html); }
        catch (Exception) { return null; }
        foreach (var node in document.DocumentNode.Descendants().Where(n => n.Name is "script" or "iframe" or "frame" or "frameset" or "object" or "embed" or "applet" or "link" or "meta" or "base" or "title"
                or "video" or "audio" or "button" or "input" or "select" or "textarea" || n.NodeType == HtmlNodeType.Comment
                // A picture on Domino's own website, such as an invisible spacer. It would show as broken.
                || (n.Name == "img" && n.GetAttributeValue("src", "") is ['/', not '/', ..])
                // The label of a Notes attachment. Files are listed above the message.
                || (n.Name == "a" && n.GetAttributeValue("href", "").Contains("/$FILE/", StringComparison.OrdinalIgnoreCase))).ToList())
            node.Remove();
        foreach (var node in document.DocumentNode.Descendants().Where(n => n.HasAttributes))
            foreach (var attribute in node.Attributes.Where(a => a.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase) || a.Name is "ping" or "srcdoc").ToList())
                attribute.Remove();
        // A bordered table with nothing in it is an empty box on the page. Notes puts them around things that
        // were taken out above. The innermost come first, since one may be all that another holds.
        foreach (var table in document.DocumentNode.Descendants("table").Reverse().ToList())
            if (HasBorder(table) && !table.Descendants("img").Any(i => !IsSpacer(i)) && string.IsNullOrWhiteSpace(HtmlEntity.DeEntitize(table.InnerText))) table.Remove();
        var styles = document.DocumentNode.Descendants("style").ToList();
        var css = string.Concat(styles.Select(s => s.OuterHtml));
        foreach (var style in styles) style.Remove();
        var body = document.DocumentNode.SelectSingleNode("//body") ?? document.DocumentNode;
        return (css, body.InnerHtml);
    }

    /// <summary>A picture of a pixel or two, which Notes and newsletters use as invisible padding.</summary>
    private static bool IsSpacer(HtmlNode image)
    {
        if (image.GetAttributeValue("width", int.MaxValue) <= 2 && image.GetAttributeValue("height", int.MaxValue) <= 2) return true;
        var address = image.GetAttributeValue("src", "");
        var start = address.IndexOf(";base64,", StringComparison.Ordinal) + 8;
        var head = new byte[24];
        if (!address.StartsWith("data:image/", StringComparison.Ordinal) || start < 8 || address.Length < start + 16
            || !Convert.TryFromBase64String(address.Substring(start, Math.Min(32, (address.Length - start) / 4 * 4)), head, out var size)) return false;
        // Where each format keeps its width and height.
        var (width, height) = head[0] == 'G' && size >= 10 ? (head[6] | head[7] << 8, head[8] | head[9] << 8)
            : head[1] == 'P' && size >= 24 ? (head[18] << 8 | head[19], head[22] << 8 | head[23]) : (int.MaxValue, int.MaxValue);
        return width <= 2 && height <= 2;
    }

    private static bool HasBorder(HtmlNode table) =>
        table.GetAttributeValue("border", "0").Trim() is not ("" or "0") || table.DescendantsAndSelf().Any(n => n.GetAttributeValue("style", "").Contains("border", StringComparison.OrdinalIgnoreCase));

    private static string PlainText(string text)
    {
        var html = new StringBuilder("<div class=\"plain\">");
        var at = 0;
        foreach (Match link in Address().Matches(text))
        {
            html.Append(WebUtility.HtmlEncode(text[at..link.Index]));
            var address = WebUtility.HtmlEncode(link.Value);
            html.Append($"<a href=\"{address}\">{address}</a>");
            at = link.Index + link.Length;
        }
        return html.Append(WebUtility.HtmlEncode(text[at..])).Append("</div>").ToString();
    }

    [GeneratedRegex(@"\bbackground(-color)?\s*[:=]|\bbgcolor\s*=", RegexOptions.IgnoreCase, 1000)] private static partial Regex Background();
    [GeneratedRegex(@"(src|background)\s*=\s*[""']?\s*(https?:)?//|url\(\s*[""']?\s*(https?:)?//", RegexOptions.IgnoreCase, 1000)] private static partial Regex OnlinePicture();
    [GeneratedRegex(@"<img\b[^>]*\bsrc\s*=\s*[""']?(data|cid):[^>]*>", RegexOptions.IgnoreCase, 1000)] private static partial Regex EmbeddedPicture();
    [GeneratedRegex(@"https?://[^\s<>""']+[^\s<>""'.,;:!?)\]]", RegexOptions.IgnoreCase, 1000)] private static partial Regex Address();
}
