using System.Text.Json;
using System.Text.Json.Serialization;

namespace ACMail.Core;

[JsonConverter(typeof(JsonStringEnumConverter<Theme>))] public enum Theme { Windows, Light, Dark }
[JsonConverter(typeof(JsonStringEnumConverter<TextSize>))] public enum TextSize { Small, Normal, Large }
[JsonConverter(typeof(JsonStringEnumConverter<ReadWhen>))] public enum ReadWhen { AtOnce, AfterASecond, WhenIChoose }

/// <summary>What the person chose in Settings. Kept on this computer, also after signing out.</summary>
public sealed record Preferences
{
    public static readonly IReadOnlyList<int> UndoChoices = [0, 5, 10, 30], CheckChoices = [30, 60, 300];

    public Theme Theme { get; init; }
    public TextSize TextSize { get; init; } = TextSize.Normal;
    public bool CompactList { get; init; }
    public bool KeepRunning { get; init; } = true;

    public ReadWhen ReadWhen { get; init; } = ReadWhen.AfterASecond;
    public bool OpenNext { get; init; } = true;
    public bool AlwaysShowPictures { get; init; }

    public bool SignReplies { get; init; } = true;
    public int UndoSeconds { get; init; } = 10;
    public bool AskOutside { get; init; }
    public bool CheckSpelling { get; init; } = true;

    public bool Alerts { get; init; } = true;
    public bool AlertDetails { get; init; } = true;
    public bool AlertSound { get; init; }
    public bool CountOnTaskbar { get; init; } = true;
    public int CheckSeconds { get; init; } = 30;

    /// <summary>Set by dragging the borders. The list has a usual width for each size of window until then, written as 0.</summary>
    public double SidebarWidth { get; init; } = 212;
    public double ListWidth { get; init; }

    // Not choices, but things to do only once.
    public bool ToldAboutRunning { get; init; }
    /// <summary>The last version installed while nobody was looking. It is tried once, so a version that won't install can't restart the app over and over.</summary>
    public string TriedUpdate { get; init; } = "";

    public static Preferences Parse(string json)
    {
        try
        {
            var read = JsonSerializer.Deserialize<Preferences>(json) ?? new();
            // Only the choices on offer: a damaged file must not make the app ask the server without a pause.
            return read with { UndoSeconds = UndoChoices.Contains(read.UndoSeconds) ? read.UndoSeconds : 10, CheckSeconds = CheckChoices.Contains(read.CheckSeconds) ? read.CheckSeconds : 30, TriedUpdate = read.TriedUpdate ?? "" };
        }
        catch (JsonException) { return new(); }
    }

    public string ToJson() => JsonSerializer.Serialize(this);
}
