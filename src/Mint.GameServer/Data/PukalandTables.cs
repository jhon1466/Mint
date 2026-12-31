using System.Text.Json;

namespace Mint.GameServer.Data;

/// <param name="Rewards">Tickets of the grades S, A, B and C.</param>
/// <param name="Trial">The one of a mission: it costs nothing and gives no tickets.</param>
/// <param name="Items">What the client may report while playing: the most in a game, and whether it goes away at the end.</param>
public sealed record PukalandGame(string Id, string Type, bool Enabled, bool Trial, long Price, IReadOnlyList<int> Rewards, int FirstClear, int MostTickets, int DailyTickets,
    (double X, double Y, double Z) Entrance, double Range, double Longest, double MinClear, double MinSettlement, int MostScore, double ScoreRate, bool Depletes,
    IReadOnlyList<string> Effects, IReadOnlyList<string> Layers, IReadOnlyDictionary<string, (long Most, bool Clear)> Items);

/// <summary>A stamp of the album. The server works out those of a grade; the client reports the rest.</summary>
public sealed record PukalandPunch(string Id, string Source, bool Ride, string Type, string? Grade, bool AtLeast, bool Completed, bool First, bool Challenge);

public sealed record PukalandTask(string Id, IReadOnlyList<string> Punches, int Amount, string Drop);

/// <summary>Tables of the amusement park (F-315).</summary>
public sealed class PukalandTables
{
    public Dictionary<string, PukalandGame> Games { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, (bool Enabled, long Price, IReadOnlyList<(string Item, long Amount)> Prize)> Rides { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PukalandPunch> Punches { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PukalandTask> Tasks { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Pages of the album: kind (EHTPukalandManualType), game, tasks of the grades and the others.</summary>
    public List<(int Kind, string Game, IReadOnlyList<string> Grades, IReadOnlyList<string> Others)> Pages { get; } = [];

    public static PukalandTables Load(string directory)
    {
        var t = new PukalandTables();
        static JsonElement Get(JsonElement v, string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var p) ? p : default;
        static string Text(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.String } s && s.GetString() is { } text and not "None" ? text.Split("::")[^1] : "";
        static double Real(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : 0;
        static bool Flag(JsonElement v, string name) => Get(v, name).ValueKind == JsonValueKind.True;
        static IEnumerable<JsonElement> Items(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];
        static IReadOnlyList<string> Names(JsonElement v, string name) => [.. Items(v, name).Select(i => i.GetString() ?? "").Where(i => i is not ("" or "None"))];
        static string Asset(JsonElement v) => Text(v, "AssetPathName").Split('.')[^1];
        void Rows(string file, Action<string, JsonElement> row) => ProgressionTables.Rows(directory, "Pukaland/" + file, row);

        Rows("DT_PukalandGameDefinition", (id, v) =>
        {
            var prize = Get(v, "Reward"); var rules = Get(v, "Validation"); var door = Get(v, "EntranceLocation");
            t.Games[id] = new PukalandGame(id, Text(v, "GameType"), Flag(v, "bEnabled"), Flag(v, "bTrialMode"), (long)Real(v, "FonsCost"),
                [(int)Real(prize, "STickets"), (int)Real(prize, "ATickets"), (int)Real(prize, "BTickets"), (int)Real(prize, "CTickets")],
                (int)Real(prize, "FirstClearBonusTickets"), (int)Real(prize, "MaxTicketsPerGame"), (int)Real(v, "DailyTicketRewardLimit"),
                (Real(door, "X"), Real(door, "Y"), Real(door, "Z")), Real(v, "GameRange"), Real(rules, "MaxSessionSeconds"), Real(rules, "MinClearSeconds"),
                Real(rules, "MinSettlementSeconds"), (int)Real(rules, "MaxValidatedScore"), Real(rules, "MaxScorePerSecond"), Flag(v, "bEnableScoreDepletionSettlement"),
                [.. Items(v, "BuffList").Select(Asset).Where(a => a.Length > 0).Select(a => a.EndsWith("_C", StringComparison.Ordinal) ? a[..^2] : a)],
                [.. Items(v, "DataLayerAssets").Select(Asset).Where(a => a.Length > 0)],
                Items(v, "ClientReportedItemConfigs").Where(i => Text(i, "ItemID").Length > 0).GroupBy(i => Text(i, "ItemID"), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => ((long)Real(g.First(), "MaxAcquireAmountPerSession"), Flag(g.First(), "bClearOnSessionEnd")), StringComparer.OrdinalIgnoreCase));
        });
        Rows("DT_PukalandAtmosphereGameDefinition", (id, v) => t.Rides[id] = (Flag(v, "bEnabled"), (long)Real(v, "FonsCost"),
            [.. Items(v, "RewardItems").Select(i => (Text(i, "ItemID"), (long)Real(i, "Amount"))).Where(i => i.Item1.Length > 0 && i.Item2 > 0)]));
        Rows("DT_PukalandPunchConfig", (id, v) =>
        {
            if (!Flag(v, "bEnabled")) return;
            var rule = Get(v, "Parameters");
            t.Punches[id] = new PukalandPunch(id, Text(v, "SourceID"), Text(v, "SourceType") == "AtmosphereGame", Text(v, "GameType"), Text(rule, "Grade") is { Length: > 0 } grade ? grade : null,
                Text(rule, "GradeMatch") == "AtLeast", Flag(rule, "bRequireCompleted"), Flag(rule, "bRequireFirstClear"), Flag(rule, "bRequireChallengeCleared"));
        });
        Rows("DT_PukalandManualSimpleQuest", (id, v) =>
        {
            var goal = Get(v, "ObjectiveInfo");
            t.Tasks[id] = new PukalandTask(id, Names(goal, "PunchIdArray") is { Count: > 0 } many ? many : [Text(goal, "PunchId")], Math.Max(1, (int)Real(goal, "Amount")), Text(Get(v, "QuestAwardData"), "AwardGroupID"));
        });
        Rows("DT_PukalandManualLarge", (id, v) => t.Pages.Add((1, id, Names(v, "ScoreQuestArray"), Names(v, "NormalQuestArray"))));
        Rows("DT_PukalandManualSmall", (id, v) => t.Pages.Add((2, id, Names(v, "ScoreQuestArray"), Names(v, "NormalQuestArray"))));
        Rows("DT_PukalandManualAtmosphere", (id, v) => t.Pages.Add((3, id, [], [Text(v, "QuestId")])));
        return t;
    }
}
