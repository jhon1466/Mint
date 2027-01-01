using System.Text.Json;

namespace Mint.GameServer.Data;

/// <param name="Fons">Total earned that the level asks for.</param>
/// <param name="Special">Item of the level that has its own screen (a character card).</param>
public sealed record TycoonLevel(int Level, long Fons, IReadOnlyList<string> Rights, IReadOnlyList<string> Tasks, IReadOnlyList<string> Quests, string DropId, string Special, bool Locked);
/// <param name="VehicleKeys">Kinds of vehicle that count (Car, Kart...).</param>
/// <param name="Spent">Counts what is spent instead of what is obtained.</param>
/// <param name="Dungeon">Kind of dungeon that has to be finished.</param>
public sealed record TycoonTask(string Id, string Objective, string Target, long Amount, int Chapter, string Area, IReadOnlyList<string> Quests, IReadOnlyList<string> VehicleKeys, bool OnlyNew,
    bool Spent = false, string Dungeon = "");
public sealed record TycoonTraining(int Level, string Attribute, long Fons, int PukalandLevel, bool Locked);
public sealed record TycoonAward(string Id, string Period, int From, int To, string DropId);

/// <summary>City tycoon: levels and their tasks (F-237).</summary>
public sealed class TycoonTables
{
    public SortedDictionary<int, TycoonLevel> Levels { get; } = [];
    /// <summary>Levels of the second plan, Pukaland (F-341).</summary>
    public SortedDictionary<int, TycoonLevel> Pukaland { get; } = [];
    public SortedDictionary<int, TycoonLevel> Plan(int type) => type == 1 ? Pukaland : Levels;
    public SortedDictionary<int, TycoonTraining> Training { get; } = [];
    public List<TycoonAward> Awards { get; } = [];
    public List<(string Id, DateTimeOffset Start, DateTimeOffset End)> Periods { get; } = [];
    /// <summary>What the first hundred of the ranking have each day of a period, from most to least.</summary>
    public Dictionary<string, long[][]> Rivals { get; private set; } = [];
    /// <summary>Boxes that can be donated: what one costs and adds.</summary>
    public Dictionary<string, (long Price, long Fons)> Gifts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, TycoonTask> Tasks { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Kind of key of each vehicle: Car, Kart, Motocycle...</summary>
    public Dictionary<string, string> VehicleKinds { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>What a right adds to a limit: kind and proportion.</summary>
    public Dictionary<string, (string Kind, double Value)> Additions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public long MaxFons(int type) => Plan(type).Values.Select(l => l.Fons).DefaultIfEmpty(0).Max();

    public static TycoonTables Load(string directory)
    {
        var t = new TycoonTables();
        static string Text(JsonElement v, string name) => ProgressionTables.Text(v, name) is var s && s == "None" ? "" : ProgressionTables.Text(v, name);
        static long Number(JsonElement v, string name) => (long)ProgressionTables.Number(v, name);
        static bool Yes(JsonElement v, string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var o) && o.ValueKind == JsonValueKind.True;
        static List<string> Texts(JsonElement v, string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(i => i.GetString() ?? "").Where(s => s is not ("" or "None")).ToList() : [];

        ProgressionTables.Rows(directory, "Tycoon/DT_Tycoon", (_, v) =>
        {
            int level = (int)Number(v, "Level");
            t.Plan(Text(v, "TycoonType").EndsWith("_Pukaland", StringComparison.Ordinal) ? 1 : 0)[level] = new TycoonLevel(level, Number(v, "Fons"), Texts(v, "RightArray"), Texts(v, "ObjectiveArray"), Texts(v, "AcceptQuestArray"),
                Text(v, "AwardDropID"), Text(v, "SpecialItemID"), Yes(v, "Locked"));
        });
        ProgressionTables.Rows(directory, "SimpleQuest/DT_TycoonSimpleQuest", (id, v) =>
        {
            if (!v.TryGetProperty("ObjectiveInfo", out var o)) return;
            t.Tasks[id] = new TycoonTask(id, Text(o, "ObjectiveType").Split("::")[^1], Texts(o, "ItemIDArray").FirstOrDefault() ?? "", Math.Max(1, Number(o, "Amount")),
                (int)Number(o, "Chapter"), Text(o, "AreaId"), Texts(o, "SubQuests"), [.. Texts(o, "VehicleKeyTypeArray").Select(k => k.Split("EKUT_")[^1])], Yes(o, "bNeedNewAdd"),
                Yes(o, "bUseItem"), Text(o, "CloneType").Split("::")[^1]);
        });
        ProgressionTables.Rows(directory, "Vehicle/DT_VehicleData", (id, v) => t.VehicleKinds[id] = Text(v, "VehicleKeyType").Split("EKUT_")[^1]);
        ProgressionTables.Rows(directory, "Tycoon/DT_TycoonRight", (id, v) =>
        {
            if (v.TryGetProperty("Data", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("Addition", out var a) && a.ValueKind == JsonValueKind.Number)
                t.Additions[id] = (Text(v, "RightType").Split("::")[^1], a.GetDouble());
        });
        ProgressionTables.Rows(directory, "Tycoon/DT_TycoonPukalandTraining", (_, v) =>
        {
            if (Number(v, "Level") is > 0 and var level) t.Training[(int)level] = new((int)level, Text(v, "AttributeID"), Number(v, "Fons"), (int)Number(v, "PukalandLevel"), Yes(v, "Locked"));
        });
        ProgressionTables.Rows(directory, "Tycoon/DT_TycoonRankAward", (id, v) => t.Awards.Add(new(id, Text(v, "PeriodID"), (int)Number(v, "RankBegin"), (int)Number(v, "RankEnd"), Text(v, "DropGroupID"))));
        ProgressionTables.Rows(directory, "Tycoon/DT_TycoonRankPeriod", (id, v) => t.Periods.Add((id, ProgressionTables.OverseaDate(v, "StartDateTime"), ProgressionTables.OverseaDate(v, "EndDateTime"))));
        string rivals = Path.Combine(directory, "Mint", "TycoonRank.json");
        if (File.Exists(rivals)) t.Rivals = JsonSerializer.Deserialize<Dictionary<string, long[][]>>(File.ReadAllText(rivals)) ?? [];
        ProgressionTables.Rows(directory, "Inventory/DT_ItemConfig", (id, v) =>
        {
            if (v.TryGetProperty("ElementData", out var e) && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("FonsAmount", out _))
                t.Gifts[id] = (Number(e, "BuyPrice"), Number(e, "FonsAmount"));
        });
        return t;
    }
}
