using System.Text.Json;

namespace Mint.GameServer.Data;

/// <param name="Fons">Total earned that the level asks for.</param>
/// <param name="Special">Item of the level that has its own screen (a character card).</param>
public sealed record TycoonLevel(int Level, long Fons, IReadOnlyList<string> Rights, IReadOnlyList<string> Tasks, IReadOnlyList<string> Quests, string DropId, string Special, bool Locked);
/// <param name="VehicleKeys">Kinds of vehicle that count (Car, Kart...).</param>
public sealed record TycoonTask(string Id, string Objective, string Target, long Amount, int Chapter, string Area, IReadOnlyList<string> Quests, IReadOnlyList<string> VehicleKeys, bool OnlyNew);

/// <summary>City tycoon: levels and their tasks (F-237).</summary>
public sealed class TycoonTables
{
    public SortedDictionary<int, TycoonLevel> Levels { get; } = [];
    public Dictionary<string, TycoonTask> Tasks { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Kind of key of each vehicle: Car, Kart, Motocycle...</summary>
    public Dictionary<string, string> VehicleKinds { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>What a right adds to a limit: kind and proportion.</summary>
    public Dictionary<string, (string Kind, double Value)> Additions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public long MaxFons => Levels.Count == 0 ? 0 : Levels.Values.Max(l => l.Fons);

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
            if (!Text(v, "TycoonType").EndsWith("::TycoonType_Tycoon", StringComparison.Ordinal)) return;
            int level = (int)Number(v, "Level");
            t.Levels[level] = new TycoonLevel(level, Number(v, "Fons"), Texts(v, "RightArray"), Texts(v, "ObjectiveArray"), Texts(v, "AcceptQuestArray"),
                Text(v, "AwardDropID"), Text(v, "SpecialItemID"), Yes(v, "Locked"));
        });
        ProgressionTables.Rows(directory, "SimpleQuest/DT_TycoonSimpleQuest", (id, v) =>
        {
            if (!v.TryGetProperty("ObjectiveInfo", out var o)) return;
            t.Tasks[id] = new TycoonTask(id, Text(o, "ObjectiveType").Split("::")[^1], Texts(o, "ItemIDArray").FirstOrDefault() ?? "", Math.Max(1, Number(o, "Amount")),
                (int)Number(o, "Chapter"), Text(o, "AreaId"), Texts(o, "SubQuests"), [.. Texts(o, "VehicleKeyTypeArray").Select(k => k.Split("EKUT_")[^1])], Yes(o, "bNeedNewAdd"));
        });
        ProgressionTables.Rows(directory, "Vehicle/DT_VehicleData", (id, v) => t.VehicleKinds[id] = Text(v, "VehicleKeyType").Split("EKUT_")[^1]);
        ProgressionTables.Rows(directory, "Tycoon/DT_TycoonRight", (id, v) =>
        {
            if (v.TryGetProperty("Data", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("Addition", out var a) && a.ValueKind == JsonValueKind.Number)
                t.Additions[id] = (Text(v, "RightType").Split("::")[^1], a.GetDouble());
        });
        return t;
    }
}
