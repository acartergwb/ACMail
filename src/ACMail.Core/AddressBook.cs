using System.Text.Json.Nodes;

namespace ACMail.Core;

/// <summary>What the company directory knows.</summary>
/// <param name="Listed">People with a record of their own, and groups that have an address.</param>
/// <param name="FromGroups">People at related companies. They have no record here, but are members of groups.</param>
public sealed record AddressBook(IReadOnlyList<Person> Listed, IReadOnlyList<Person> FromGroups)
{
    /// <summary>The mail domains of the companies that groups have members at, which may include this one.</summary>
    public IReadOnlyList<string> Related { get; init; } = [];

    public static AddressBook From(IEnumerable<JsonObject> people, IReadOnlyCollection<JsonObject> groups)
    {
        var listed = people.Select(r =>
        {
            var full = MessageParser.DisplayName(DominoClient.Text(r["FullName"] is JsonArray all ? all.FirstOrDefault() : r["FullName"]));
            var name = $"{DominoClient.Text(r["FirstName"])} {DominoClient.Text(r["LastName"])}".Trim();
            return new Person(name == "" ? full : name, OutgoingMail.BareAddress(DominoClient.Text(r["InternetAddress"])), DominoClient.Text(r["ShortName"]).Replace(",", ""), full);
        }).Concat(groups.Select(g => new Person(DominoClient.Text(g["ListName"]).Trim(), OutgoingMail.BareAddress(DominoClient.Text(g["InternetAddress"])))))
            .Where(p => p.Name != "" && OutgoingMail.Address(p.Address) != null).ToList();
        var known = listed.Select(p => p.Address).ToHashSet();
        var members = Members(groups).ToList();
        return new(listed, members.Where(p => !known.Contains(p.Address)).ToList()) { Related = members.Select(p => p.Address.Split('@')[1]).Distinct().Order().ToList() };
    }

    /// <summary>
    /// Groups also hold private addresses, which must not turn up as suggestions. An address counts only when
    /// its domain is that of a Notes organization that also has members: "/O=Sister Co" and "@sisterco.example".
    /// </summary>
    private static IEnumerable<Person> Members(IEnumerable<JsonObject> groups)
    {
        var members = groups.SelectMany(g => g["Members"] is JsonArray many ? many.Select(DominoClient.Text) : [DominoClient.Text(g["Members"])]).Select(m => m.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var names = members.Where(m => m.Contains("/O=", StringComparison.OrdinalIgnoreCase))
            .ToLookup(m => Letters(m[(m.LastIndexOf("/O=", StringComparison.OrdinalIgnoreCase) + 3)..].Split('@')[0]), MessageParser.DisplayName);
        foreach (var address in members.Select(OutgoingMail.Address).OfType<string>().Select(OutgoingMail.BareAddress).Distinct())
        {
            var parts = address.Split('@');
            if (Letters(parts[1].Split('.')[0]) is not { Length: > 0 } company || !names.Contains(company)) continue;
            // "dana.ruiz@" and "druiz@" are Dana Ruiz, as long as nobody else there could be.
            var fits = names[company].Distinct().Where(n => Fits(n, Letters(parts[0]))).ToList();
            yield return new(fits.Count == 1 ? fits[0] : address, address);
        }
    }

    private static bool Fits(string name, string box)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Letters).Where(w => w != "").ToList();
        return words.Count > 1 && (box == words[0] + words[^1] || box == words[0][..1] + words[^1]);
    }

    private static string Letters(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
