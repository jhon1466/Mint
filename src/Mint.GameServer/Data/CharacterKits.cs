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
    /// <param name="Curve">Its figures by the stars of the weapon, or by the level of the ability <paramref name="By"/> (A-11).</param>
    /// <param name="Of">Attribute of the character that the figure multiplies.</param>
    public sealed record Mod(string Attribute, float Value, IReadOnlyList<float>? Curve = null, string? By = null, string? Of = null);
    /// <summary>What an effect does when something happens in the fight.</summary>
    /// <param name="Target">On the enemy, not on the character.</param>
    public sealed record Reaction(string On, string? By, bool Target, IReadOnlyList<string> Needs, IReadOnlyList<Link> Do);
    /// <summary>What a character is born with.</summary>
    sealed record Birth(IReadOnlyList<string> Class, IReadOnlyList<string> Awaken, IReadOnlyList<string> Extra3, IReadOnlyList<string> Extra6);

    /// <param name="Seconds">-1: until something ends it.</param>
    /// <param name="Stack">Most times that it adds up; 0, it does not.</param>
    /// <param name="KeepTime">Another one does not make it last longer.</param>
    /// <param name="Needs">"+X"/"-X": with or without that effect. "=X": only that character. "?X": a condition that Mint cannot meet yet.
    /// "1072+X": that character has it. "@playing", "@main=X", "@fight", "@resting", "@melee", "@ultimate", "@attack=X": how things are. "A|B": one is enough.</param>
    /// <param name="Instant">It is over at once; it only begins others.</param>
    /// <param name="Mods">All of them, in the order of the game: the client drops an effect that comes with another number of them (F-313).</param>
    public sealed record Effect(string Package, float Seconds, int Stack, bool KeepTime, bool OneByOne, bool Instant, IReadOnlyList<Grant> Grants, IReadOnlyList<string> Needs,
        IReadOnlyList<Link> Begin, IReadOnlyList<Link> Finish, IReadOnlyList<Link> After, IReadOnlyList<Mod> Mods)
    {
        public IReadOnlyList<Reaction> Reactions { get; init; } = [];
        /// <summary>Seconds between its PERIODIC, or 0.</summary>
        public float Period { get; init; }
        public string Name => Package[(Package.LastIndexOf('/') + 1)..];
        public string Object => $"Default__{Name}_C";
        public string Path => $"{Package}.{Object}";
    }

    readonly Dictionary<string, Effect> _effects = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Dictionary<string, IReadOnlyList<string>>> _abilities = new(StringComparer.OrdinalIgnoreCase);

    readonly Dictionary<string, Birth> _births = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, IReadOnlyList<string>> _passives = new(StringComparer.OrdinalIgnoreCase), _forks = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Dictionary<int, IReadOnlyList<string>>> _suits = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Effects that a character has from the moment it appears, in the order of the official server (F-368): class, awakenings, passives, weapon and suit.</summary>
    /// <param name="active">Awakening effects that are on, from 1 to 6.</param>
    public IReadOnlyList<Effect> Born(string characterId, IEnumerable<int> active, int awaken, IEnumerable<string> passives, string? fork, string? suit, int pieces)
    {
        List<string> all = [];
        if (_births.GetValueOrDefault(characterId) is { } birth)
        {
            all.AddRange(birth.Class);
            all.AddRange(active.Where(n => n >= 1 && n <= birth.Awaken.Count).Order().Select(n => birth.Awaken[n - 1]));
            if (awaken >= 3) all.AddRange(birth.Extra3);
            if (awaken >= 6) all.AddRange(birth.Extra6);
        }
        foreach (string passive in passives) all.AddRange(_passives.GetValueOrDefault(passive) ?? []);
        if (fork is not null) all.AddRange(_forks.GetValueOrDefault(fork) ?? []);
        if (suit is not null && _suits.TryGetValue(suit, out var steps)) all.AddRange(steps.Where(s => pieces >= s.Key).SelectMany(s => s.Value));
        return [.. all.Distinct(StringComparer.OrdinalIgnoreCase).Select(Of).OfType<Effect>()];
    }

    void LoadBirths(string path)
    {
        if (!File.Exists(path)) return;
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        static IReadOnlyList<string> Names(JsonElement list) => [.. list.EnumerateArray().Select(n => n.GetString()!)];
        static IReadOnlyList<string> Of(JsonElement row, string name) => row.TryGetProperty(name, out var list) ? Names(list) : [];
        foreach (var row in json.RootElement.GetProperty("Characters").EnumerateObject())
            _births[row.Name] = new(Of(row.Value, "Class"), Of(row.Value, "Awaken"), Of(row.Value, "Extra3"), Of(row.Value, "Extra6"));
        foreach (var row in json.RootElement.GetProperty("Passives").EnumerateObject()) _passives[row.Name] = Names(row.Value);
        foreach (var row in json.RootElement.GetProperty("Forks").EnumerateObject()) _forks[row.Name] = Names(row.Value);
        foreach (var row in json.RootElement.GetProperty("Suits").EnumerateObject()) _suits[row.Name] = row.Value.EnumerateObject().ToDictionary(s => int.Parse(s.Name), s => Names(s.Value));
    }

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
            List<Link> Links(string name) => v.TryGetProperty(name, out var list) ? LinksOf(list) : [];
            static List<Link> LinksOf(JsonElement list) =>
                [.. list.EnumerateArray().Select(l => l.ValueKind == JsonValueKind.String ? new Link(l.GetString()!) : new Link(l.GetProperty("Id").GetString()!,
                    l.TryGetProperty("Stack", out var stack) ? stack.GetInt32() : 0, l.TryGetProperty("At", out var at) ? at.GetInt32() : 0, l.TryGetProperty("Remove", out _)))];
            kits._effects[row.Name] = new Effect(v.TryGetProperty("Package", out var package) ? package.GetString()! : row.Name, v.TryGetProperty("Seconds", out var seconds) ? seconds.GetSingle() : -1,
                v.TryGetProperty("Stack", out var most) ? most.GetInt32() : 0, Flag("KeepTime"), Flag("OneByOne"), Flag("Instant"),
                v.TryGetProperty("Grants", out var grants) ? [.. grants.EnumerateArray().Select(g => new Grant(g.GetProperty("Ability").GetString()!, g.GetProperty("Input").GetInt32()))] : [],
                v.TryGetProperty("Needs", out var needs) ? [.. needs.EnumerateArray().Select(n => n.GetString()!)] : [], Links("Begin"), Links("Finish"), Links("After"),
                v.TryGetProperty("Mods", out var mods) ? [.. mods.EnumerateArray().Select(m => new Mod(m.GetProperty("Id").GetString()!, m.GetProperty("Value").GetSingle(),
                    m.TryGetProperty("Curve", out var curve) ? [.. curve.EnumerateArray().Select(c => c.GetSingle())] : null, m.TryGetProperty("By", out var by) ? by.GetString() : null, m.TryGetProperty("Of", out var of) ? of.GetString() : null))] : [])
            {
                Period = v.TryGetProperty("Period", out var period) ? period.GetSingle() : 0,
                Reactions = !v.TryGetProperty("Events", out var events) ? [] : [.. events.EnumerateArray().Select(e => new Reaction(e.GetProperty("On").GetString()!,
                    e.TryGetProperty("By", out var own) ? own.GetString() : null, e.TryGetProperty("Target", out var target) && target.GetBoolean(),
                    e.TryGetProperty("Needs", out var when) ? [.. when.EnumerateArray().Select(n => n.GetString()!)] : [], LinksOf(e.GetProperty("Do"))))],
            };
        }
        foreach (var row in json.RootElement.GetProperty("Abilities").EnumerateObject())
            kits._abilities[row.Name] = row.Value.EnumerateObject().ToDictionary(m => m.Name, m => (IReadOnlyList<string>)[.. m.Value.EnumerateArray().Select(e => e.GetString()!)], StringComparer.OrdinalIgnoreCase);
        kits.LoadBirths(Path.Combine(configDir, "Mint", "BornEffects.json"));
        return kits;
    }
}
