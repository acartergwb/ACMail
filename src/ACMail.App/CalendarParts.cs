using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using ACMail.Core;

namespace ACMail.App;

/// <summary>Small pieces that the calendar's views are put together from.</summary>
internal static class CalendarParts
{
    public static TextBlock Words(string text, string color = "Text", double size = 13, bool strong = false)
    {
        var words = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
        if (strong) words.FontWeight = FontWeights.SemiBold;
        words.SetResourceReference(TextBlock.ForegroundProperty, color);
        return words;
    }

    public static Icon Sign(string icon, double size = 17, string? color = null)
    {
        var sign = new Icon { Data = (Geometry)Application.Current.FindResource("Icon" + icon), Width = size, Height = size };
        if (color != null) sign.SetResourceReference(Icon.ForegroundProperty, color);
        return sign;
    }

    public static T Named<T>(this T element, string name) where T : DependencyObject
    {
        AutomationProperties.SetName(element, name);
        return element;
    }

    public static T Colored<T>(this T element, DependencyProperty property, string color) where T : FrameworkElement
    {
        element.SetResourceReference(property, color);
        return element;
    }

    public static string TitleOf(CalendarEvent e) => e.Title == "" ? "(no title)" : e.Title;

    /// <summary>What a view needs to find an event again after it was drawn anew.</summary>
    public static (string, DateTime) KeyOf(Occurrence o) => (o.Event.Unid, o.Start);

    /// <summary>An event as a colored block that can be pressed.</summary>
    public static Button Block(Occurrence o, UIElement content, (string, DateTime)? open, Action<FrameworkElement, Occurrence> pressed)
    {
        var block = new Button { Tag = o, Content = content, Style = (Style)Application.Current.FindResource("EventBlock"), ToolTip = $"{TitleOf(o.Event)}\n{EventWords.Hours(o)}{(o.Event.Unanswered ? "\nNot answered" : "")}" }.Named($"{TitleOf(o.Event)}, {EventWords.When(o)}{(o.Event.Unanswered ? ", not answered" : "")}");
        // With a dashed line around it, as something that isn't settled yet.
        if (o.Event.Unanswered) block.Uid = "unanswered";
        if (KeyOf(o) == open) block.SetResourceReference(Control.BorderBrushProperty, "Accent");
        block.Click += (_, _) => pressed(block, o);
        return block;
    }
}

/// <summary>Text with the words someone searched for marked in it.</summary>
public sealed class MarkedText : TextBlock
{
    public static readonly DependencyProperty PlainProperty = DependencyProperty.Register(nameof(Plain), typeof(string), typeof(MarkedText), new PropertyMetadata("", (d, _) => ((MarkedText)d).Fill()));
    public static readonly DependencyProperty TypedProperty = DependencyProperty.Register(nameof(Typed), typeof(string), typeof(MarkedText), new PropertyMetadata("", (d, _) => ((MarkedText)d).Fill()));

    public string Plain { get => (string)GetValue(PlainProperty); set => SetValue(PlainProperty, value); }
    public string Typed { get => (string)GetValue(TypedProperty); set => SetValue(TypedProperty, value); }

    private void Fill()
    {
        Inlines.Clear();
        var (rest, words) = (Plain ?? "", Agenda.Words(Typed ?? ""));
        while (rest != "" && words.Select(w => (At: Agenda.At(rest, w), w.Length)).Where(f => f.At >= 0).OrderBy(f => f.At).ThenByDescending(f => f.Length).Take(1).ToList() is [var (at, length)])
        {
            length = Math.Min(length, rest.Length - at);
            Inlines.Add(rest[..at]);
            var mark = new Run(rest.Substring(at, length));
            mark.SetResourceReference(TextElement.BackgroundProperty, "AccentBack");
            mark.SetResourceReference(TextElement.ForegroundProperty, "Accent");
            Inlines.Add(mark);
            rest = rest[(at + length)..];
        }
        Inlines.Add(rest);
    }
}
