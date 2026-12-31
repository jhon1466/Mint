using System.Text.Json;

namespace Mint.GameServer.Data;

/// <summary>Effects of the characters and what turns them on: Mint/CharacterKits.json, taken from the abilities of the game (F-264).</summary>
public sealed class CharacterKits
{
    /// <param name="Remove">The effect ends instead of beginning.</param>
    /// <param name="At">Only when the first one is on the character this many times.</param>
    public sealed record Link(string Id, int Stack = 0, int At = 0, bool Remove = false);
    public sealed record Grant(string Ability, int Input);
    /// <summary>What an effect changes of an attribute. 0 where the game works it out with code that cannot be read.</summary>
    public sealed record Mod(string Attribute, float Value);

    /// <param name="Seconds">-1: until something ends it.</param>
    /// <param name="Stack">Most times that it adds up; 0, it does not.</param>
    /// <param name="KeepTime">Another one does not make it last longer.</param>
    /// <param name="Needs">"+X"/"-X": with or without that effect. "=X": only that character. "?X": a condition that Mint cannot meet yet.</param>
    /// <param name="Instant">It is over at once; it only begins others.</param>
    /// <param name="Mods">All of them, in the order of the game: the client drops an effect that comes with another number of them (F-313).</param>
    public sealed record Effect(string Package, float Seconds, int Stack, bool KeepTime, bool OneByOne, bool Instant, IReadOnlyList<Grant> Grants, IReadOnlyList<string> Needs,
        IReadOnlyList<Link> Begin, IReadOnlyList<Link> Finish, IReadOnlyList<Link> After, IReadOnlyList<Mod> Mods)
    {
        public string Name => Package[(Package.LastIndexOf('/') + 1)..];
        public string Object => $"Default__{Name}_C";
        public string Path => $"{Package}.{Object}";
    }

    readonly Dictionary<string, Effect> _effects = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Dictionary<string, IReadOnlyList<string>>> _abilities = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _effects.Count;
    public IEnumerable<Effect> Effects => _effects.Values;
    public Effect? Of(string name) => _effects.GetValueOrDefault(name);

    /// <summary>Effects that an ability turns on in one of its moments.</summary>
    public IReadOnlyList<string> On(string ability, string moment) =>
        _abilities.TryGetValue(ability, out var moments) && moments.TryGetValue(moment, out var effects) ? effects : [];

    public static CharacterKits Load(string configDir)
    {
        var kits = new CharacterKits();
        string path = Path.Combine(configDir, "Mint", "CharacterKits.json");
        if (!File.Exists(path)) return kits;
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var row in json.RootElement.GetProperty("Effects").EnumerateObject())
        {
            var v = row.Value;
            bool Flag(string name) => v.TryGetProperty(name, out var flag) && flag.GetBoolean();
            List<Link> Links(string name) => !v.TryGetProperty(name, out var list) ? [] :
                [.. list.EnumerateArray().Select(l => l.ValueKind == JsonValueKind.String ? new Link(l.GetString()!) : new Link(l.GetProperty("Id").GetString()!,
                    l.TryGetProperty("Stack", out var stack) ? stack.GetInt32() : 0, l.TryGetProperty("At", out var at) ? at.GetInt32() : 0, l.TryGetProperty("Remove", out _)))];
            kits._effects[row.Name] = new Effect(v.TryGetProperty("Package", out var package) ? package.GetString()! : row.Name, v.TryGetProperty("Seconds", out var seconds) ? seconds.GetSingle() : -1,
                v.TryGetProperty("Stack", out var most) ? most.GetInt32() : 0, Flag("KeepTime"), Flag("OneByOne"), Flag("Instant"),
                v.TryGetProperty("Grants", out var grants) ? [.. grants.EnumerateArray().Select(g => new Grant(g.GetProperty("Ability").GetString()!, g.GetProperty("Input").GetInt32()))] : [],
                v.TryGetProperty("Needs", out var needs) ? [.. needs.EnumerateArray().Select(n => n.GetString()!)] : [], Links("Begin"), Links("Finish"), Links("After"),
                v.TryGetProperty("Mods", out var mods) ? [.. mods.EnumerateArray().Select(m => new Mod(m.GetProperty("Id").GetString()!, m.GetProperty("Value").GetSingle()))] : []);
        }
        foreach (var row in json.RootElement.GetProperty("Abilities").EnumerateObject())
            kits._abilities[row.Name] = row.Value.EnumerateObject().ToDictionary(m => m.Name, m => (IReadOnlyList<string>)[.. m.Value.EnumerateArray().Select(e => e.GetString()!)], StringComparer.OrdinalIgnoreCase);
        return kits;
    }
}
