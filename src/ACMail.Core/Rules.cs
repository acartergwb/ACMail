using System.Text.Json;
using System.Text.Json.Serialization;

namespace ACMail.Core;

[JsonConverter(typeof(JsonStringEnumConverter<RuleField>))] public enum RuleField { From, To, Subject, Text, Files }

/// <summary>One line, such as "From is any of these". A person is "Dana Ruiz &lt;dana@company.example&gt;", an address, a name, or "@company.example" for everyone there.</summary>
/// <param name="Not">Turns it around: isn't, doesn't contain, has none.</param>
public sealed record Rule(RuleField Field, bool Not, IReadOnlyList<string> Values)
{
    [JsonIgnore] public bool IsWhole => Field == RuleField.Files || Values.Count > 0;

    /// <summary>Null when what the rule looks at isn't known for this message.</summary>
    public bool? Matches(InboxMail mail)
    {
        var found = Field switch
        {
            RuleField.From => Any(Values.Select(v => IsPerson(v, mail.From, mail.Address))),
            RuleField.To => mail.To == null ? null : Any(Values.SelectMany(v => mail.To.Select(p => IsPerson(v, p.Name, p.Address)))),
            RuleField.Subject => Contains(mail.Subject),
            RuleField.Text => mail.Text == null ? null : Contains(mail.Text),
            _ => mail.HasFiles
        };
        return Not ? !found : found;
    }

    private bool Contains(string text) => Values.Any(v => text.Contains(v, StringComparison.CurrentCultureIgnoreCase));

    /// <param name="address">Null when it isn't known, and empty for a group that has none.</param>
    private static bool? IsPerson(string wanted, string name, string? address)
    {
        if (wanted.StartsWith('@')) return address?.EndsWith(wanted, StringComparison.OrdinalIgnoreCase);
        var (wantedName, wantedAddress) = (MessageParser.DisplayName(wanted), OutgoingMail.BareAddress(wanted));
        if (!wantedAddress.Contains('@')) return name.Equals(wantedName, StringComparison.CurrentCultureIgnoreCase);
        if (!string.IsNullOrEmpty(address)) return address.Equals(wantedAddress, StringComparison.OrdinalIgnoreCase);
        return name.Equals(wantedName, StringComparison.CurrentCultureIgnoreCase) ? true : address == null ? null : false;
    }

    /// <summary>One yes is enough. Without one, something unknown leaves the answer unknown.</summary>
    internal static bool? Any(IEnumerable<bool?> answers)
    {
        bool? all = false;
        foreach (var one in answers) { if (one == true) return true; all = one == null ? null : all; }
        return all;
    }
}

/// <summary>What puts mail in a folder by itself.</summary>
/// <param name="All">Every rule has to match, not just one.</param>
public sealed record FolderRules(bool All, bool MarkRead, IReadOnlyList<Rule> Rules)
{
    /// <summary>Null when it can't be told from what is known of the message.</summary>
    public bool? Matches(InboxMail mail)
    {
        var whole = Rules.Where(r => r.IsWhole).Select(r => r.Matches(mail)).ToList();
        return whole.Count == 0 ? false : All ? !Rule.Any(whole.Select(a => !a)) : Rule.Any(whole);
    }

    public static string Write(IReadOnlyDictionary<string, FolderRules> rules) => JsonSerializer.Serialize(rules);

    /// <summary>The rules by the id of their folder. None when the file is damaged.</summary>
    public static IReadOnlyDictionary<string, FolderRules> Parse(string json)
    {
        try
        {
            return (JsonSerializer.Deserialize<Dictionary<string, FolderRules>>(json) ?? []).Where(r => r.Value is { Rules: { } all } && all.All(one => one is { Values: not null })).ToDictionary();
        }
        catch (JsonException) { return new Dictionary<string, FolderRules>(); }
    }
}

/// <summary>What rules look at. Null is for what isn't known until the message has been downloaded.</summary>
public sealed record InboxMail(string Unid, string From, string? Address, IReadOnlyList<Person>? To, string Subject, string? Text, bool? HasFiles, bool Unread, bool IsWhole);
