using System.Text.Json;

namespace Mint.GameServer.Data;

public sealed record FishInfo(string Id, string Quality, IReadOnlyList<(double Min, double Max, int Weight)> Sizes, double PriceBase, double Price, string Coin,
    string Stamina, double EnergyBase, double Energy, double ExpBase, double Exp, int Chance, bool King, FishKeeping? Keeping = null);
/// <summary>What a fish needs in an aquarium. <paramref name="Weight"/> is a curve of its weight and <paramref name="Digestion"/> of the temperature.</summary>
public sealed record FishKeeping(FishCurve? Weight, double Eats, FishCurve? Digestion, double Cold, double Hot, double PhLow, double PhHigh, double Health, double HealthAdd, bool GreatFood);
/// <summary>Curve of the game with straight lines between its points.</summary>
public sealed record FishCurve(IReadOnlyList<(double Time, double Value)> Points)
{
    public double At(double time)
    {
        if (Points.Count == 0) return 0;
        if (time <= Points[0].Time) return Points[0].Value;
        for (int i = 1; i < Points.Count; i++)
            if (time <= Points[i].Time)
                return Points[i].Time <= Points[i - 1].Time ? Points[i].Value
                    : Points[i - 1].Value + (Points[i].Value - Points[i - 1].Value) * (time - Points[i - 1].Time) / (Points[i].Time - Points[i - 1].Time);
        return Points[^1].Value;
    }
}
/// <param name="Adds">What the rod adds to the weight, by quality: common fish and kings.</param>
public sealed record FishRod(string Id, IReadOnlyDictionary<string, (double Min, double Max)> Adds, IReadOnlyDictionary<string, (double Min, double Max)> Kings);
public sealed record FishRise(string Id, int Level, int Percent, int Max, string Fish, int Weight);
public sealed record FishAward(string Id, string Kind, int Amount, IReadOnlyList<(string Item, long Amount)> Awards);

/// <summary>Fishing (F-243).</summary>
public sealed class FishTables
{
    public Dictionary<string, FishInfo> Fish { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Bait: what it adds to the chance of some fish.</summary>
    public Dictionary<string, Dictionary<string, int>> Baits { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, FishRod> Rods { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Fishing place: the fish it has.</summary>
    public Dictionary<string, List<string>> Places { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Seconds from the throw to the bite, by place.</summary>
    public Dictionary<string, (double Min, double Max)> Waits { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<FishRise> Rises { get; } = [];
    public List<(int[] Levels, int Weight)> Groups { get; } = [];
    public SortedDictionary<int, int> LevelExp { get; } = [];
    public List<FishAward> Awards { get; } = [];
    public List<string> Recommended { get; } = [];
    public int LockMax { get; private set; } = 30;

    /// <summary>Curves of the aquarium: health by hunger, temperature and acidity.</summary>
    public Dictionary<string, FishCurve> Curves { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static FishTables Load(string directory)
    {
        var t = new FishTables();
        static JsonElement Get(JsonElement v, string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var o) ? o : default;
        static double Real(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : 0;
        static IReadOnlyList<JsonElement> Items(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Array } a ? [.. a.EnumerateArray()] : [];
        static string Text(JsonElement v, string name) => ProgressionTables.Text(v, name);
        void Rows(string file, Action<string, JsonElement> row) => ProgressionTables.Rows(directory, file, row);
        foreach (string file in Directory.Exists(Path.Combine(directory, "Fish")) ? Directory.GetFiles(Path.Combine(directory, "Fish"), "Fish_*.json") : [])
        {
            using var curve = JsonDocument.Parse(File.ReadAllBytes(file));
            t.Curves[Path.GetFileNameWithoutExtension(file)] = new([.. Items(Get(Get(curve.RootElement[0], "Properties"), "FloatCurve"), "Keys").Select(k => (Real(k, "Time"), Real(k, "Value")))]);
        }
        FishCurve? Curve(JsonElement v, string name) => Text(Get(v, name), "ObjectName").Split('\'') is { Length: > 1 } parts ? t.Curves.GetValueOrDefault(parts[1]) : null;
        FishKeeping Keeping(JsonElement k) => new(Curve(k, "WeightCurve"), Real(k, "FeedEatSpeed"), Curve(k, "TemperatureFeedCurve"),
            Real(Get(k, "TemperatureComfortRange"), "X"), Real(Get(k, "TemperatureComfortRange"), "Y"), Real(Get(k, "PHValueComfortRange"), "X"), Real(Get(k, "PHValueComfortRange"), "Y"),
            Real(k, "HPBaseValue"), Real(k, "HPIncrementValue"), Items(k, "FishSpecialTag").Any(s => s.GetString() == "GreatFood"));
        Rows("Fish/StaticFishData", (id, v) =>
        {
            var e = Get(v, "ElementData");
            string quality = Text(v, "ItemQuality").Split("::")[^1];
            t.Fish[id] = new FishInfo(id, quality, [.. Items(e, "FishWeightList").Select(s => (Real(s, "MinWeight"), Real(s, "MaxWeight"), (int)Real(s, "Weight")))],
                Real(e, "PriceBase"), Real(e, "Price"), Text(e, "FishCapitalId"), Text(e, "StaminaName"), Real(e, "CityEnergyCastBase"), Real(e, "CityEnergyCast"),
                Real(e, "FishExpBase"), Real(e, "FishExp"), (int)Items(e, "FishWeightByQualityMap").Where(q => Text(q, "Key") == quality).Select(q => Real(q, "Value")).FirstOrDefault(),
                Get(e, "IsFishKing").ValueKind == JsonValueKind.True, Get(e, "FishKeepFishData").ValueKind == JsonValueKind.Object ? Keeping(Get(e, "FishKeepFishData")) : null);
        });
        Rows("Fish/StaticFishBaitData", (id, v) => t.Baits[id] = Items(Get(v, "ElementData"), "FishList").GroupBy(f => Text(f, "FishID"), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (int)Real(g.First(), "Weight"), StringComparer.OrdinalIgnoreCase));
        Rows("Fish/StaticFishRodData", (id, v) =>
        {
            Dictionary<string, (double, double)> Adds(string list) => Items(Get(v, "ElementData"), "FishRodAddFishWeightMap").Where(q => Items(Get(q, "Value"), list).Count > 0)
                .ToDictionary(q => Text(q, "Key"), q => Items(Get(q, "Value"), list)[0] is var a ? (Real(a, "MinValue"), Real(a, "MaxValue")) : default);
            t.Rods[id] = new FishRod(id, Adds("FishRodAddWeigths"), Adds("FishKingRodAddWeigths"));
        });
        var shoals = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var flocks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var waits = new Dictionary<string, (double, double)>(StringComparer.OrdinalIgnoreCase);
        Rows("Fish/StaticFishGlobalData", (id, v) => waits[id] = Get(v, "FishBaitRange") is var r ? (Real(Get(r, "LowerBound"), "Value"), Real(Get(r, "UpperBound"), "Value")) : default);
        Rows("Fish/StaticFishGlobalData", (id, v) => shoals[id] = [.. Items(v, "FishGlobalList").Select(f => f.GetString() ?? "").Where(t.Fish.ContainsKey)]);
        Rows("Fish/StaticFishFlockData", (id, v) => flocks[id] = Text(v, "FishGlobalID"));
        Rows("Fish/StaticFishInteractData", (id, v) =>
        {
            if (flocks.TryGetValue(Text(v, "FishFlockID"), out var shoal) && shoals.TryGetValue(shoal, out var fish) && fish.Count > 0) (t.Places[id], t.Waits[id]) = (fish, waits[shoal]);
        });
        Rows("Fish/StaticFishSellRiseLevelData", (id, v) => t.Rises.Add(new FishRise(id, (int)Real(v, "RiseLevel"), (int)Real(v, "RisePercent"), (int)Real(v, "MaxSellCount"), Text(v, "FishItemId"), (int)Real(v, "Weight"))));
        Rows("Fish/StaticFishSellGroupData", (_, v) => t.Groups.Add(([.. Items(v, "PriceRiseLevelArray").Select(n => n.GetInt32())], (int)Real(v, "Weight"))));
        foreach (var (file, kind) in new[] { ("DT_FishGradeSimpleQuest", "FishLevel"), ("DT_FishHandbookSimpleQuest", "FishHandbook") })
            Rows("SimpleQuest/" + file, (id, v) => t.Awards.Add(new FishAward(id, kind, (int)Real(Get(v, "ObjectiveInfo"), "Amount"),
                [.. Items(Get(v, "QuestAwardData"), "SimpleAwards").Select(a => (Text(a, "ItemID"), (long)Real(a, "Amount")))])));
        string asset = Path.Combine(directory, "Fish", "FishingDataAsset.json");
        if (!File.Exists(asset)) return t;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(asset));
        var root = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement[0] : doc.RootElement;
        var p = Get(root, "Properties") is { ValueKind: JsonValueKind.Object } o ? o : root;
        foreach (var level in Items(p, "FishLevelNeedExpMap")) t.LevelExp[int.Parse(Text(level, "Key"))] = (int)Real(level, "Value");
        t.Recommended.AddRange(Items(p, "SellListFishInterface").Select(s => s.GetString() ?? ""));
        t.LockMax = (int)Real(p, "FishLockMaxCount");
        return t;
    }
}
