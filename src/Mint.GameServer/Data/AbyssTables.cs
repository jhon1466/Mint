using System.Text.Json;
using static Mint.GameServer.Data.ProgressionTables;

namespace Mint.GameServer.Data;

/// <param name="Left">Seconds that have to be left at the end, or 0: beat every enemy.</param>
public sealed record AbyssCondition(int Index, double Left);
/// <param name="First">Group of enemies of each wave of the first half.</param>
/// <param name="ThreeLines">Its fight is in another arena, with three teams at once.</param>
public sealed record AbyssLevel(int Id, string Drop, int Seconds, bool OnlyHalf, IReadOnlyList<string> First, IReadOnlyList<string> Second, IReadOnlyList<AbyssCondition> Conditions, bool ThreeLines);
public sealed record AbyssPrize(int Index, int Stars, string Drop);
public sealed record AbyssSeason(string Id, bool Always, int Points)
{
    public List<AbyssLevel> Levels { get; } = [];
    public List<AbyssPrize> Prizes { get; } = [];
    /// <summary>Support cards: price and what comes back.</summary>
    public Dictionary<string, (int Price, int Back)> Cards { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Tables of the abyss (F-254).</summary>
public sealed class AbyssTables
{
    public Dictionary<string, AbyssSeason> Seasons { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Enemies of each group.</summary>
    public Dictionary<string, int> Enemies { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Prizes of the first victory. The groups are not in the tables of the client; their contents are, as droplist_(name)_(number).</summary>
    public Dictionary<string, List<(string Item, int Amount)>> FirstPrizes { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Tasks of the beginner's event, with their group.</summary>
    public List<(GuideTask Task, int Group)> Tasks { get; } = [];

    static bool Flag(JsonElement v, string name) => v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.True;
    static double Real(JsonElement v, string name) => v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0;
    static IEnumerable<JsonElement> Items(JsonElement v, string name) => v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Array ? x.EnumerateArray() : [];

    public static AbyssTables Load(string directory)
    {
        var t = new AbyssTables();
        Rows(directory, "Abyss/AbyssCloneSeasonDataTable", (id, v) =>
        {
            if (id != "Abyss_Test") t.Seasons[id] = new(id, Flag(v, "bAlwaysExist"), (int)Number(v, "StorePoints"));
        });
        Rows(directory, "Abyss/AbyssCloneLevelDataTable", (id, v) =>
        {
            if (!t.Seasons.TryGetValue(id, out var season)) return;
            foreach (var level in Items(v, "LevelConfigArray"))
            {
                IReadOnlyList<string> Waves(string half) => [.. Items(level, "SpawnMonsterConfigMap").Where(m => Text(m, "Key").EndsWith("::" + half, StringComparison.Ordinal))
                    .SelectMany(m => Items(m.GetProperty("Value"), "CloneSpawnMonsterConfigArray")).OrderBy(w => Number(w, "Wave")).Select(w => Text(w, "MonsterPoolID"))];
                season.Levels.Add(new((int)Number(level, "LevelID"), Text(level, "AwardDropID"), (int)Real(level, "MaximumTime"), Flag(level, "bOnlyHalf"), Waves("FirstHalf"), Waves("SecondHalf"),
                    [.. Items(level, "PassConditions").Select(c => new AbyssCondition((int)Number(c, "Index"), Real(c, "ResetTime")))], Text(level, "VirtualLevelConfigID") is not ("" or "None")));
            }
        });
        Rows(directory, "Abyss/DT_AbyssStarReward", (id, v) =>
        {
            if (t.Seasons.TryGetValue(id, out var season))
                season.Prizes.AddRange(Items(v, "RewardRowArray").Select(r => new AbyssPrize((int)Number(r, "RewardIndex"), (int)Number(r, "ConditionCount"), Text(r, "RewardDropID"))));
        });
        Rows(directory, "Abyss/AbyssCloneShopDataTable", (_, v) =>
        {
            if (t.Seasons.TryGetValue(Text(v, "AbyssID"), out var season)) season.Cards[Text(v, "ItemID")] = ((int)Number(v, "Price"), (int)Number(v, "RecoveryPrice"));
        });
        Rows(directory, "Drop/DropSequenceDataTable", (id, v) =>
        {
            if (!id.StartsWith("droplist_AbyssBase_", StringComparison.OrdinalIgnoreCase)) return;
            string group = "drop" + id["droplist".Length..id.LastIndexOf('_')];
            if (!t.FirstPrizes.TryGetValue(group, out var list)) t.FirstPrizes[group] = list = [];
            list.Add((Text(v, "ItemID"), (int)Number(v, "Num")));
        });
        Rows(directory, "Abyss/DT_AbyssMonsterPool", (id, v) => t.Enemies[id] = Items(v, "MonsterPoolArray").Sum(m => (int)Number(m, "MonsterCount")));
        Rows(directory, "SimpleQuest/DT_AbyssCommonActivityQuest", (id, v) => t.Tasks.Add((WorldTables.ReadGuideTask(id, v)!, (int)Number(v.GetProperty("ExtensionData"), "QuestGroup"))));
        return t;
    }
}
