using System.Text.Json;

namespace Mint.GameServer.Data;

/// <summary>Own gauge of some characters (moon, charge, rhythm...): Mint/Gauges.json, taken from the pawns and curve tables of the game (F-266).</summary>
public sealed class GaugeTables
{
    /// <param name="Object">Name of the object inside the pawn.</param>
    /// <param name="Lists">Figures by the name of an effect or of a section.</param>
    /// <param name="Curves">Points (level, value).</param>
    public sealed record Row(string CharacterId, string Object, IReadOnlyDictionary<string, IReadOnlyDictionary<string, float>> Lists,
        IReadOnlyDictionary<string, IReadOnlyList<float>> Steps, IReadOnlyDictionary<string, IReadOnlyList<(float Level, float Value)>> Curves)
    {
        public float Of(string list, string name) => Lists.TryGetValue(list, out var values) ? values.GetValueOrDefault(name) : 0;
        public float At(string curve, int level)
        {
            if (!Curves.TryGetValue(curve, out var points) || points.Count == 0) return 0;
            int next = 0;
            while (next < points.Count && points[next].Level < level) next++;
            if (next == 0) return points[0].Value;
            if (next == points.Count) return points[^1].Value;
            var (a, b) = (points[next - 1], points[next]);
            return a.Value + (b.Value - a.Value) * (level - a.Level) / (b.Level - a.Level);
        }
    }

    readonly Dictionary<string, Row> _rows = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, string> _attacks = [];

    public IReadOnlyDictionary<string, Row> All => _rows;
    public Row? Of(string characterId) => _rows.GetValueOrDefault(characterId);
    /// <summary>Name of the effect of an attack: the hits carry its number.</summary>
    readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Package of an effect, or null if the game does not have it.</summary>
    public string? PackageOf(string effect) => _paths.GetValueOrDefault(effect);
    public string Attack(int index) => _attacks.GetValueOrDefault(index, "");
    internal int IndexOf(string attack) => _attacks.FirstOrDefault(a => a.Value.Equals(attack, StringComparison.OrdinalIgnoreCase)).Key;

    public static GaugeTables Load(string configDir)
    {
        var tables = new GaugeTables();
        string path = Path.Combine(configDir, "Mint", "Gauges.json"), effects = Path.Combine(configDir, "Skill", "DT_GameplayEffectMappingData.json");
        if (!File.Exists(path)) return tables;
        using (var json = JsonDocument.Parse(File.ReadAllText(path)))
            foreach (var row in json.RootElement.EnumerateObject())
            {
                var lists = new Dictionary<string, IReadOnlyDictionary<string, float>>();
                var steps = new Dictionary<string, IReadOnlyList<float>>();
                var curves = new Dictionary<string, IReadOnlyList<(float, float)>>();
                static IReadOnlyList<(float, float)> Points(JsonElement e) => [.. e.EnumerateArray().Select(p => (p[0].GetSingle(), p[1].GetSingle()))];
                foreach (var part in row.Value.EnumerateObject())
                    if (part.Value.ValueKind == JsonValueKind.Array)
                        if (part.Value[0].ValueKind == JsonValueKind.Array) curves[part.Name] = Points(part.Value);
                        else steps[part.Name] = [.. part.Value.EnumerateArray().Select(v => v.GetSingle())];
                    else if (part.Value.ValueKind == JsonValueKind.Object)
                        foreach (var entry in part.Value.EnumerateObject())
                            if (entry.Value.ValueKind == JsonValueKind.Array) curves[entry.Name] = Points(entry.Value);
                            else
                            {
                                if (!lists.TryGetValue(part.Name, out var list)) lists[part.Name] = list = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
                                ((Dictionary<string, float>)list)[entry.Name] = entry.Value.GetSingle();
                            }
                tables._rows[row.Name] = new Row(row.Name, row.Value.GetProperty("Object").GetString()!, lists, steps, curves);
            }
        if (!File.Exists(effects)) return tables;
        using var names = JsonDocument.Parse(File.ReadAllText(effects));
        foreach (var row in names.RootElement[0].GetProperty("Rows").EnumerateObject())
        {
            tables._attacks[row.Value.GetProperty("UniqueIndex").GetInt32()] = row.Name;
            if (row.Value.GetProperty("GameplayEffectClass").GetProperty("AssetPathName").GetString() is { } asset && asset.LastIndexOf('.') is > 0 and var dot) tables._paths[row.Name] = asset[..dot];
        }
        return tables;
    }
}
