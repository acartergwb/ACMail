using ACMail.Core;
using Xunit;

namespace ACMail.Tests;

public class RuleTests
{
    private static readonly InboxMail Mail = new("1", "Dana Ruiz", "dana@vendor.example", [new("Sam Hill", "sam@company.example"), new("Everyone", "")], "Your January Price Sheet", "See the packing slip.", true, true, true);
    private static readonly InboxMail Barely = Mail with { Address = null, To = null, Text = null, HasFiles = null, IsWhole = false };

    private static Rule Is(RuleField field, params string[] values) => new(field, false, values);

    [Theory]
    [InlineData(RuleField.From, "Dana Ruiz <dana@vendor.example>", true, true)]
    [InlineData(RuleField.From, "DANA@vendor.example", true, null)]
    [InlineData(RuleField.From, "@vendor.example", true, null)]
    // Not the end of another company's name.
    [InlineData(RuleField.From, "@dor.example", false, null)]
    [InlineData(RuleField.From, "dana ruiz", true, true)]
    [InlineData(RuleField.From, "Lee Park <lee@vendor.example>", false, null)]
    // The same name at another address is someone else.
    [InlineData(RuleField.From, "Dana Ruiz <dana@home.example>", false, true)]
    [InlineData(RuleField.To, "sam@company.example", true, null)]
    [InlineData(RuleField.To, "everyone", true, null)]
    [InlineData(RuleField.To, "@vendor.example", false, null)]
    [InlineData(RuleField.Subject, "price sheet", true, true)]
    [InlineData(RuleField.Subject, "invoice", false, false)]
    [InlineData(RuleField.Text, "packing", true, null)]
    [InlineData(RuleField.Files, "", true, null)]
    public void A_rule_matches_and_says_when_it_cannot_tell(RuleField field, string value, bool whole, bool? barely)
    {
        var rule = Is(field, value);
        Assert.Equal((whole, barely), (rule.Matches(Mail), rule.Matches(Barely)));
        // Turned around, what isn't known stays unknown. It must never become a yes.
        Assert.Equal((!whole, !barely), ((rule with { Not = true }).Matches(Mail), (rule with { Not = true }).Matches(Barely)));
    }

    [Fact]
    public void Any_needs_one_and_all_needs_every_one()
    {
        var (yes, no, unknown) = (Is(RuleField.Subject, "sheet"), Is(RuleField.Subject, "no"), Is(RuleField.Text, "x"));
        bool? Ask(bool all, params Rule[] rules) => new FolderRules(all, false, rules).Matches(Barely);
        Assert.Equal((true, null, false), (Ask(false, no, unknown, yes), Ask(false, no, unknown), Ask(false, no)));
        Assert.Equal((false, null, true), (Ask(true, yes, unknown, no), Ask(true, yes, unknown), Ask(true, yes, yes)));
        // Nothing to look for matches nothing, not everything.
        Assert.Equal((false, false, false), (Ask(true), Ask(false), Ask(true, Is(RuleField.From))));
    }

    [Fact]
    public void Rules_survive_being_saved_and_a_damaged_file_has_none()
    {
        var rules = new Dictionary<string, FolderRules> { ["F1"] = new(true, true, [Is(RuleField.From, "@vendor.example", "Dana Ruiz <dana@vendor.example>"), new(RuleField.Files, true, [])]) };
        Assert.Equal(FolderRules.Write(rules), FolderRules.Write(FolderRules.Parse(FolderRules.Write(rules))));
        Assert.Contains("\"From\"", FolderRules.Write(rules));
        foreach (var bad in new[] { "", "{", "[]", "{\"F1\":null}", "{\"F1\":{\"Rules\":null}}", "{\"F1\":{\"Rules\":[{\"Field\":\"From\"}]}}", "{\"F1\":{\"Rules\":[{\"Field\":\"Nonsense\",\"Values\":[]}]}}" }) Assert.Empty(FolderRules.Parse(bad));
    }
}
