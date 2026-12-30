using System.Text.Json;
using static Mint.GameServer.Data.ProgressionTables;

namespace Mint.GameServer.Data;

/// <summary>Something that a stage does when it begins, ends or at a moment that the client chooses.</summary>
/// <param name="Time">1 begin, 2 end, 4 undone at the end, 8 at a moment of the client.</param>
/// <param name="Op">Add, Remove or FillOrRemove (a block of the whole lesson that this stage lifts).</param>
/// <param name="If">Class of its condition, or empty.</param>
public sealed record TeachEffect(string Kind, int Time, string Op, string Id = "", double Value = 0, bool Monster = false, bool Client = false, string If = "")
{
    public bool Begins => (Time & 1) != 0;
    public bool Ends => (Time & 2) != 0;
    public bool Undone => (Time & 4) != 0;
}

/// <summary>One thing to do in a stage.</summary>
/// <param name="When">Trigger, None (next section), NoneAndTrigger, End, AnimNotify, or Effect, Tag and Actor: only the client sees those.</param>
public sealed record TeachDetail(IReadOnlyList<string> Abilities, IReadOnlyList<string> Sections, string Effect, int Count, string When, double Delay);

public sealed record TeachStage(string Kind, double Wait, IReadOnlyList<TeachEffect> Effects, IReadOnlyList<TeachDetail> Details, int Need, string Period, bool Server,
    IReadOnlyList<int> Reactions, IReadOnlyList<string> Trials, IReadOnlyList<string> Guides, IReadOnlyList<string> Sources, int Changed, int Uses, int Amplified, int Steals, string Steal, double MonsterHealth,
    string ChangeTo, double Current, double Target, string Attribute, IReadOnlyList<TeachStage?> Nested, bool Independent, bool EndNest, bool AllNest, bool MonsterAttacks, bool NoRespawn, bool RecoverSteal)
{
    /// <summary>What has to be finished when the table gives no list of details.</summary>
    public int Slots => Details.Count > 0 ? Details.Count : Kind switch
    {
        "SimpleStage" => 0,
        "ChangeHP" or "Character_Fadia_3" => Math.Max(1, Changed),
        "Character_Haniya_AmplifierAttack" => Math.Max(1, Amplified),
        "Character_MingYin_Skill" => Math.Max(1, Uses),
        "StealGaCount" => Math.Max(1, Steals),
        _ => Nested.Count > 0 ? 0 : 1,
    };
}

/// <param name="Group">Enemies of the lesson.</param>
/// <param name="Loop">Enemies of the free practice that follows it.</param>
public sealed record TeachLesson(string Id, string CloneId, string Trial, string Group, string Loop, IReadOnlyList<string> Blocks, IReadOnlyList<TeachStage> Stages);

public sealed record TeachAward(int Index, int Count, IReadOnlyList<(string Id, int Amount)> Items);

/// <summary>Lessons to try a character (F-263).</summary>
public sealed class TeachTables
{
    public const string Map = "DLC_TrialCharacter_Rabbit";
    /// <summary>Place of the level where the player begins, read from the level itself.</summary>
    public const string Start = "204433.100000,-35658.402000,14715.725000|0.000000,90.000000,0.000000|1.000000,1.000000,1.000000";
    /// <summary>Spawners of the level: the one of the lesson and the one of the free practice.</summary>
    public static readonly uint[] Spawner = [0x87604E4E, 0x4DB6A3C3, 0x2A521C8F, 0x08B21F04], LoopSpawner = [0x2C26A350, 0x48126281, 0x8DB49080, 0xBBB4476E];

    public Dictionary<string, TeachLesson> Lessons { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> Enemies { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Rewards of the guide, by lessons finished.</summary>
    public List<TeachAward> Guide { get; } = [];
    /// <summary>Reward of the event page for each character.</summary>
    public Dictionary<string, IReadOnlyList<(string Id, int Amount)>> Page { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Characters that can be tried in the page of each board.</summary>
    public Dictionary<string, IReadOnlyList<string>> Boards { get; } = new(StringComparer.OrdinalIgnoreCase);

    static string S(JsonElement v, string name) => v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString()! : "";
    static double N(JsonElement v, string name) => v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0;
    static bool B(JsonElement v, string name) => v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.True;
    static IEnumerable<JsonElement> A(JsonElement v, string name) => v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Array ? x.EnumerateArray() : [];
    static List<string> Words(JsonElement v, string name) => [.. A(v, name).Select(x => x.GetString() ?? "")];
    static List<(string, int)> Awards(JsonElement list) => [.. list.EnumerateArray().Select(i => (S(i, "Id"), (int)N(i, "Amount")))];

    static TeachStage Stage(JsonElement v) => new(S(v, "Kind"), N(v, "Wait"),
        [.. A(v, "Effects").Select(e => new TeachEffect(S(e, "Kind"), (int)N(e, "Time"), S(e, "Op"), S(e, "Id"), N(e, "Value"), B(e, "Monster"), B(e, "Client"), S(e, "If")))],
        [.. A(v, "Details").Select(d => new TeachDetail(Words(d, "Abilities"), Words(d, "Sections"), S(d, "Effect"), Math.Max(1, (int)N(d, "Count")), S(d, "When"), N(d, "Delay")))],
        (int)N(v, "Need"), S(v, "Period"), B(v, "Server"), [.. A(v, "Reactions").Select(r => r.GetInt32())], Words(v, "Trials"), Words(v, "Guides"), Words(v, "SourceAbilities"),
        (int)N(v, "ChangedCount"), (int)N(v, "SkillFinishCount"), (int)N(v, "AmplifierAttackCount"), (int)N(v, "StealCount"), S(v, "StealAbilityName"), N(v, "MonsterHPPercent"), S(v, "ChangeCharacterID"),
        N(v, "CurrentValue"), N(v, "TargetValue"), S(v, "AttributeType"),
        [.. A(v, "Nested").Select(n => n.ValueKind == JsonValueKind.Object ? Stage(n) : null)], B(v, "Independent"), B(v, "EndNest"), B(v, "AllNest"), B(v, "MonsterAttacks"), B(v, "NoRespawn"), B(v, "RecoverStealAbility"));

    public static TeachTables Load(string directory)
    {
        var t = new TeachTables();
        string lessons = Path.Combine(directory, "Mint", "TrialLessons.json"), awards = Path.Combine(directory, "Mint", "TeachAwards.json");
        if (!File.Exists(lessons) || !File.Exists(awards)) return t;
        Rows(directory, "Character/Trial/DT_TrialCharacterCloneMonsterConfig", (id, v) =>
            t.Enemies[id] = A(v, "SpawnWaveEntriesOverride").SelectMany(w => A(w, "SpawnEntries")).Sum(e => (int)N(e, "Count")));
        var clones = new Dictionary<string, (string Trial, string Group)>(StringComparer.OrdinalIgnoreCase);
        Rows(directory, "Character/Trial/DT_TrialCloneDataTable", (id, v) => clones[id] = (S(v, "TrialID"), S(v, "MonsterID")));
        using (var json = JsonDocument.Parse(File.ReadAllBytes(lessons)))
            foreach (var row in json.RootElement.EnumerateObject())
            {
                string clone = S(row.Value, "Clone");
                var (trial, group) = clones.GetValueOrDefault(clone);
                t.Lessons[row.Name] = new(row.Name, clone, trial ?? "", group ?? "", S(row.Value, "Loop"), Words(row.Value, "Buffs"), [.. A(row.Value, "Stages").Select(Stage)]);
            }
        using (var json = JsonDocument.Parse(File.ReadAllBytes(awards)))
        {
            foreach (var g in A(json.RootElement, "Guide")) t.Guide.Add(new((int)N(g, "Index"), (int)N(g, "Count"), Awards(g.GetProperty("Items"))));
            foreach (var p in json.RootElement.GetProperty("Page").EnumerateObject()) t.Page[p.Name] = Awards(p.Value);
            foreach (var m in json.RootElement.GetProperty("Modules").EnumerateObject()) t.Boards[m.Name] = [.. m.Value.EnumerateArray().Select(x => x.GetString()!)];
        }
        return t;
    }
}
