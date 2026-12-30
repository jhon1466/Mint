using System.Text.Json;

namespace Mint.GameServer.Data;

/// <summary>Tables of the net fishing event (F-250).</summary>
public sealed class NetFishingTables
{
    public Dictionary<string, (int Min, int Max, int Hp)> Fish { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Harpoon, net and bomb.</summary>
    public List<(int Level, int Damage, double Wait)> Tools { get; } = [];
    public SortedDictionary<int, (int Need, IReadOnlyList<(string Item, long Amount)> Gifts)> Levels { get; } = [];
    public Dictionary<int, List<(string Quality, int Amount)>> Daily { get; } = [];
    public Dictionary<string, ((double X, double Y) Place, (double X, double Y, double Z) Centre, (double X, double Y) Extent)> Pools { get; } = new(StringComparer.OrdinalIgnoreCase);
    public double Seconds { get; private set; } = 60;
    public double Every { get; private set; } = 3;
    public int MaxAlive { get; private set; } = 40;
    public int SpawnMin { get; private set; } = 3;
    public int SpawnMax { get; private set; } = 5;

    public static NetFishingTables Load(string directory)
    {
        var t = new NetFishingTables();
        static JsonElement Get(JsonElement v, string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var o) ? o : default;
        static double Real(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : 0;
        static IEnumerable<JsonElement> Items(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];
        static string Text(JsonElement v, string name) => ProgressionTables.Text(v, name);
        void Rows(string file, Action<string, JsonElement> row) => ProgressionTables.Rows(directory, file, row);
        Rows("Fish/StaticNetFishingData", (id, v) => t.Fish[id] = ((int)Real(v, "MinWeight"), (int)Real(v, "MaxWeight"), (int)Real(v, "HP")));
        var tools = new Dictionary<string, (int, int, double)>();
        Rows("Fish/StaticNetFishingToolsData", (id, v) => tools[id] = ((int)Real(v, "UnlockedLevel"), (int)Real(v, "Damage"), Real(v, "ToolCD")));
        foreach (string tool in (string[])["Harpoon", "Net", "Bomb"]) if (tools.TryGetValue(tool, out var row)) t.Tools.Add(row);
        Rows("Fish/DT_NetFishingLevelData", (id, v) => t.Levels[int.Parse(id)] = ((int)Real(v, "NeedFishingExp"),
            [.. Items(v, "Gifts").Select(g => (g.GetString() ?? "").Split(':')).Where(g => g.Length == 2).Select(g => (g[0], long.Parse(g[1])))]));
        Rows("Fish/StaticNetFishingDailyAddData", (id, v) => t.Daily[int.Parse(id)] =
            [.. Items(v, "DailyAddFishesMap").Select(q => (Text(q, "Key").Split("::")[^1], (int)Real(q, "Value")))]);
        var flocks = new Dictionary<string, ((double, double, double), (double, double))>(StringComparer.OrdinalIgnoreCase);
        Rows("Fish/StaticFishFlockData", (id, v) => flocks[id] = Get(v, "WorldLocation") is var at ? ((Real(at, "X"), Real(at, "Y"), Real(at, "Z")), (Real(v, "XRadius"), Real(v, "YRadius"))) : default);
        Rows("Fish/StaticFishInteractData", (id, v) =>
        {
            if (flocks.TryGetValue(Text(v, "FishFlockID"), out var flock) && flock.Item2 is { Item1: > 0, Item2: > 0 })
                t.Pools[id] = (Get(v, "WorldLocation") is var at ? (Real(at, "X"), Real(at, "Y")) : default, flock.Item1, flock.Item2);
        });
        string asset = Path.Combine(directory, "Fish", "FishingDataAsset.json");
        if (!File.Exists(asset)) return t;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(asset));
        var p = Get(doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement[0] : doc.RootElement, "Properties");
        if (Real(p, "NetFishingMaxAliveFishCount") <= 0) return t;
        (t.Seconds, t.Every, t.MaxAlive) = (Real(p, "NetFishingGameDurationSeconds"), Real(p, "NetFishingSpawnInterval"), (int)Real(p, "NetFishingMaxAliveFishCount"));
        (t.SpawnMin, t.SpawnMax) = ((int)Real(p, "NetFishingMinSpawnCount"), (int)Real(p, "NetFishingMaxSpawnCount"));
        return t;
    }
}
