using System.Text.Json;
using static Mint.GameServer.Data.ProgressionTables;

namespace Mint.GameServer.Data;

/// <summary>An anomaly of DT_Vision. The condition decides how it is completed (F-273).</summary>
public sealed record VisionInfo(string Id, string Name, string Type, string MonsterTag, string PockmonId, string Spawner,
    string DropId, string SoulId, string Category, string QuestId, int CompleteDays, int Difficulty, double AwardDelay, string Area);

/// <summary>One step of the rewards for a number of completed anomalies (DT_VisionReceiveAward).</summary>
public sealed record VisionAwardInfo(string Id, string Area, int Amount, string DropId);

/// <summary>A soul that an anomaly leaves in the world (DT_VisionSoulDataTable).</summary>
public sealed record VisionSoulInfo(string Id, string ItemId, string DropId, double X, double Y, double Z, double Delay);

/// <summary>Conditions for the first difficulty of an advanced anomaly.</summary>
public sealed record VisionUnlock(string VisionId, string QuestId, int HunterLevel, int CompleteDays);

/// <summary>An advanced anomaly of DT_AdvVision (F-274).</summary>
public sealed record AdvVisionInfo(string Id, string Name, int Difficulties, IReadOnlyList<int> MinLevels, int Seconds,
    IReadOnlyList<string> ClearDrops, IReadOnlyList<string> Pools, IReadOnlyList<string> Scenes,
    IReadOnlyList<VisionUnlock> Unlocks, string Start);

/// <summary>Tables of the anomalies: normal, advanced, their rewards, souls and categories.</summary>
public sealed class VisionTables
{
    public Dictionary<string, VisionInfo> Visions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> Comments { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<VisionAwardInfo> Awards { get; } = [];
    public Dictionary<string, VisionSoulInfo> Souls { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, AdvVisionInfo> Advanced { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Dungeon entry of each advanced anomaly; kept apart from CloneTables so the normal dungeons do not change.</summary>
    public Dictionary<string, CloneInfo> Dungeons { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Enemies of each advanced pool (DT_AdvVisionMonsterPool).</summary>
    public Dictionary<string, int> PoolEnemies { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Map layer of each advanced scene (DT_AdvVisionSceneData): its arena and the points where its enemies come out.</summary>
    public Dictionary<string, string> SceneLayers { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Gameplay entrances: (av advanced relation, entry teleport).</summary>
    public Dictionary<string, (string AdvVision, string Entry)> Entrances { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Vision IDs named by an entrance condition (DT_GameplayEntrance).</summary>
    public Dictionary<string, IReadOnlyList<string>> EntranceVisions { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static VisionTables Load(string directory)
    {
        var t = new VisionTables();
        Rows(directory, "Vision/DT_Vision", (id, v) =>
        {
            var condition = Obj(v, "VisionCondition");
            var active = Obj(v, "ActiveCondition");
            var award = Obj(v, "VisionAward");
            t.Visions[id] = new VisionInfo(id, Text(Obj(v, "VisionName"), "SourceString"), Tail(Text(v, "VisionType")),
                Text(condition, "MonsterTag"), Text(condition, "PockmonID"), Text(condition, "SpawnerActorID"),
                Text(award, "DropID"), Named(Text(v, "VisionSoulID")), Text(v, "VisionCategory"),
                Named(Text(active, "QuestId")), (int)Number(active, "CompleteDays"), (int)Number(v, "Difficulty"), Real(v, "VisionAwardUIDelayTime"),
                Text(v, "BelongsAreaID"));
        });
        Rows(directory, "Vision/DT_VisionCategory", (id, v) => t.Comments[id] = Items(v, "CustomComments").Count());
        Rows(directory, "Vision/DT_VisionReceiveAward", (id, v) => t.Awards.Add(new VisionAwardInfo(id, Text(v, "AreaId"),
            (int)Number(Obj(v, "CompleteCondition"), "CompleteVisionAmount"), Text(v, "AwardDropID"))));
        Rows(directory, "DT_VisionSoulDataTable", (id, v) =>
        {
            var at = Obj(v, "Location");
            t.Souls[id] = new VisionSoulInfo(id, Named(Text(v, "SoulItemID")), Named(Text(v, "AwardDropID")),
                Real(at, "X"), Real(at, "Y"), Real(at, "Z"), Real(v, "VisionDelayTime"));
        });
        Rows(directory, "Vision/DT_AdvVision", (id, v) =>
        {
            var unlocks = Items(v, "FirstLvlUnlockConditionArray").Select(u => new VisionUnlock(Named(Text(u, "VisionID")),
                Named(Text(u, "QuestId")), (int)Number(u, "HunterLevel"), (int)Number(u, "CompleteDays"))).Where(u =>
                u.VisionId.Length > 0 || u.QuestId.Length > 0 || u.HunterLevel > 0 || u.CompleteDays > 0).ToList();
            string start = Items(v, "StreamingSourceActorSpawnStarts").Select(x => Place(Obj(x, "Value"))).FirstOrDefault(s => s.Length > 0) ?? "";
            t.Advanced[id] = new AdvVisionInfo(id, Text(Obj(v, "VisionName"), "SourceString"), (int)Number(v, "DiffLvlNums"),
                Items(v, "CharacterMinLvls").Select(x => (int)Number(x, "Value")).ToList(),
                (int)(Items(v, "ChallengeSecondMap").Select(x => Number(x, "Value")).FirstOrDefault()),
                Keyed(v, "FirstClearRewardDropIDs"), Keyed(v, "SpawnMonsterPoolIds"), Keyed(v, "SceneDataIds"), unlocks, start);
        });
        Rows(directory, "Vision/DT_AdvVisionMonsterPool", (id, v) => t.PoolEnemies[id] =
            Items(v, "MonsterPoolArray").Sum(m => (int)Number(m, "MonsterCount")));
        Rows(directory, "Vision/DT_AdvVisionSceneData", (id, v) => t.SceneLayers[id] = Items(v, "TransformedLoadLayerAssets").Select(a => Text(a, "AssetPathName").Split('.')[^1]).FirstOrDefault() ?? "");
        Rows(directory, "DT_GameplayEntrance", (id, v) =>
        {
            t.Entrances[id] = (Named(Text(v, "RelateAdvVisionID")), Named(Text(v, "EntryTeleportID")));
            t.EntranceVisions[id] = [.. Items(v, "ActiveCondition").Select(c => Named(Text(c, "VisionID"))).Where(x => x.Length > 0)];
        });
        return t;
    }

    /// <summary>The 13 advanced anomalies use the dungeon protocol with an entry built from DT_AdvVision (DEDUCIDO).</summary>
    public void RegisterClones(CloneTables clones)
    {
        foreach (var adv in Advanced.Values)
        {
            var nodes = new List<CloneNode>();
            for (int level = 1; level <= adv.Difficulties; level++)
            {
                string pool = adv.Pools.ElementAtOrDefault(level - 1) ?? adv.Pools.FirstOrDefault() ?? "";
                if (pool.Length == 0) pool = adv.Id;
                if (PoolEnemies.TryGetValue(pool, out int count)) clones.Enemies[pool] = count;
                nodes.Add(new CloneNode(level, 0, adv.ClearDrops.ElementAtOrDefault(level - 1) ?? "", adv.Seconds, pool, ""));
            }
            // WorldBossSpawnMgrGuid is the anomaly of the street, which stays away meanwhile; the enemies of a challenge in the city
            // come out of the spawner that they all share (DEDUCIDO: DT_AISpawnerRefreshConfigCollect has no other for them).
            Dungeons[adv.Id] = new CloneInfo(adv.Id, CloneTables.AdvancedKind, "", "", nodes, adv.Start, clones.CitySpawner, false, true, false, "", "", adv.Id, 1, "");
        }
    }

    static IReadOnlyList<string> Keyed(JsonElement v, string name) =>
        [.. Items(v, name).OrderBy(x => (int)Number(x, "Key")).Select(x => Named(Text(x, "Value")))];

    static string Place(JsonElement at)
    {
        if (at.ValueKind != JsonValueKind.Object || !at.TryGetProperty("Translation", out var p) || !at.TryGetProperty("Rotation", out var r)) return "";
        return FormattableString.Invariant($"{Real(p, "X"):F6},{Real(p, "Y"):F6},{Real(p, "Z"):F6}|{WorldTables.Rotator(Real(r, "X"), Real(r, "Y"), Real(r, "Z"), Real(r, "W"))}|1.000000,1.000000,1.000000");
    }

    static string Tail(string value) => value.Split("::")[^1];
    static string Named(string value) => value is "None" ? "" : value;
    static JsonElement Obj(JsonElement v, string name)
    {
        if (v.ValueKind != JsonValueKind.Object) return default;
        if (v.TryGetProperty(name, out var exact)) return exact;
        foreach (var p in v.EnumerateObject())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return default;
    }
    static IEnumerable<JsonElement> Items(JsonElement v, string name) =>
        Obj(v, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];
    static double Real(JsonElement v, string name) => Obj(v, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : 0;
}
