using System.Text.Json;
using static Mint.GameServer.Data.ProgressionTables;

namespace Mint.GameServer.Data;

/// <summary>One difficulty of a dungeon.</summary>
/// <param name="Second">Group of enemies that follows when the first one falls.</param>
public sealed record CloneNode(int Level, int Stamina, string Drop, int Seconds, string Spawn, string Second);
/// <param name="Map">Level of its own, or empty: under the city.</param>
/// <param name="Start">Where the player appears, as text of a transform.</param>
/// <param name="Guid">Spawner of its enemies.</param>
public sealed record CloneInfo(string Id, string Kind, string Map, string Stamina, IReadOnlyList<CloneNode> Nodes, string Start, uint[] Guid, bool Double, bool Again, bool Skip,
    string Quest, string After, string Entrance, int UnlockLevel, string Exit);

/// <summary>Tables of the dungeons and weekly bosses (F-253).</summary>
public sealed class CloneTables
{
    /// <summary>The haunted house of the park: a map of its own that is entered like a dungeon, without rewards or groups of enemies (F-316).</summary>
    public const string House = "DLC_SpookHouse_FB", HouseKind = "PukalandHauntedHouse", HouseDoor = "Pukaland_HauntedHouse_01",
        DriveKind = "VehicleTrial";
    /// <summary>Tracks where a vehicle is tried before buying it, one for cars and one for boats (F-340).</summary>
    Dictionary<string, CloneInfo> Tracks { get; } = new(StringComparer.OrdinalIgnoreCase);

    public CloneInfo? HauntedHouse { get; private set; }
    public bool TryGet(string id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CloneInfo? clone) =>
        Clones.TryGetValue(id, out clone) || Tracks.TryGetValue(id, out clone) || (clone = id.Equals(House, StringComparison.OrdinalIgnoreCase) ? HauntedHouse : null) is not null;
    public Dictionary<string, CloneInfo> Clones { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Enemies of each group.</summary>
    public Dictionary<string, int> Enemies { get; } = new(StringComparer.OrdinalIgnoreCase);
    public const string AdvancedKind = "AdvVision";
    /// <summary>The spawner of the challenges that are fought in the city itself.</summary>
    public uint[] CitySpawner { get; private set; } = [];
    /// <summary>Rewards a week, by kind of dungeon.</summary>
    public Dictionary<string, int> Weekly { get; } = new(StringComparer.Ordinal);

    // The ActorID of the spawner that each weekly level holds, read from the level itself: no table names it.
    static readonly Dictionary<string, string> LevelSpawners = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DLC_Hockshop_week"] = "A3CA6DFD46CC37797E05249DB399A6C3",
        ["DLC_Hotel_Week"] = "E457A0BE4F39D4258EEFA6A9B8C322D8",
        ["DLC_DunnerHouse_Week"] = "FF4205714D35F1F679FD3F80B2C83EF1",
        ["DLC_WuChao_Week"] = "ABD21DA54AE79961C4A389A2B6533A20",
        ["DLC_HeiYu_Week"] = "8CDB97F94D4D5EFBB8707BA57C351990",
    };
    static readonly HashSet<string> Kinds = ["Weekly_Clone", "AirCurtain_Clone", "Talent_Clone", "ArcDisk_Clone", "Trial_Clone", "BreakThrough_Clone"];

    static uint[] Guid(string hex) => hex.Length != 32 ? [] : [.. Enumerable.Range(0, 4).Select(i => Convert.ToUInt32(hex.Substring(i * 8, 8), 16))];
    static string Kind(string value) => value.Split("::")[^1];

    public static CloneTables Load(string directory)
    {
        var t = new CloneTables();
        string city = "", asset = Path.Combine(directory, "CloneSystem", "CloneSystemDataAsset.json");
        if (File.Exists(asset))
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(asset));
            var p = doc.RootElement[0].GetProperty("Properties");
            city = Text(p, "CloneAISpawnManagerGuid");
            t.CitySpawner = Guid(city);
            foreach (var limit in Items(p, "ReceiveAwardDatas")) t.Weekly[Kind(Text(limit, "CloneType"))] = (int)Number(limit, "ReceiveCount");
        }
        var maps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Rows(directory, "Matchmaking/DT_MatchConfig", (id, v) => maps[id] = Text(v, "MapName"));
        var starts = MapStarts.Load(directory);
        var entrances = new Dictionary<string, (string Id, int Level, string Exit)>(StringComparer.OrdinalIgnoreCase);
        Rows(directory, "CloneSystem/DT_CloneEnter", (id, v) =>
        {
            foreach (var clone in Items(v, "CloneSystemIDs")) entrances.TryAdd(clone.GetString() ?? "", (id, (int)Number(v, "UnlockLevel"), Text(v, "ExitCloneTransferID")));
        });
        Rows(directory, "CloneSystem/DT_CloneMonsterConfig", (id, v) =>
            t.Enemies[id] = Items(v, "SpawnWaveEntriesOverride").SelectMany(w => Items(w, "SpawnEntries")).Sum(e => (int)Number(e, "Count")));
        Rows(directory, "CloneSystem/CloneSystemDataTable", (id, v) =>
        {
            string kind = Kind(Text(v, "CloneType"));
            if (kind == DriveKind && starts.GetValueOrDefault(maps.GetValueOrDefault(Text(v, "MatchCfgMapKey"), ""))?.Starts.FirstOrDefault() is { } begin)
                t.Tracks[id] = new(id, kind, maps[Text(v, "MatchCfgMapKey")], "", [], FormattableString.Invariant($"{begin.At[0]:F6},{begin.At[1]:F6},{begin.At[2]:F6}|0.000000,{begin.Yaw:F6},0.000000|1.000000,1.000000,1.000000"),
                    [], false, true, false, "", "", HouseDoor, 0, HouseDoor);
            if (kind == HouseKind && starts.GetValueOrDefault(maps.GetValueOrDefault(Text(v, "MatchCfgMapKey"), ""))?.Starts.FirstOrDefault() is { } first)
                t.HauntedHouse = new(id, kind, maps[Text(v, "MatchCfgMapKey")], "", [], FormattableString.Invariant($"{first.At[0]:F6},{first.At[1]:F6},{first.At[2]:F6}|0.000000,{first.Yaw:F6},0.000000|1.000000,1.000000,1.000000"),
                    [], false, true, false, "", "", HouseDoor, 0, HouseDoor);
            if (!Kinds.Contains(kind) || !entrances.TryGetValue(id, out var door)) return;
            string map = v.TryGetProperty("bCrossScene", out var cross) && cross.ValueKind == JsonValueKind.True ? maps.GetValueOrDefault(Text(v, "MatchCfgMapKey"), "?") : "";
            var guid = Guid(map.Length == 0 ? city : LevelSpawners.GetValueOrDefault(map, ""));
            if (guid.Length == 0) return; // the memories of the museum: story, without a spawner
            string start = Items(v, "ReliveOrChallengeTransforms").Select(Place).FirstOrDefault() ?? "";
            if (start.Length == 0) return;
            t.Clones[id] = new(id, kind, map, Text(v, "StaminaID"),
                [.. Items(v, "CloneSystemSubNodes").Select(n => new CloneNode((int)Number(n, "DifficultyLevel"), (int)Number(n, "StaminaCount"), Text(n, "DropID"),
                    (int)Number(n, "KillMonsterTimeLimit"), Text(n, "SpawnID"), n.TryGetProperty("ExtensionData", out var more) && more.ValueKind == JsonValueKind.Object ? Text(more, "SuccessSpawnId") : ""))],
                start, guid, Flag(v, "IsDoubleAward"), Flag(v, "bRepetitionChallenge"), Flag(v, "bShowSkipUI"), Named(Text(v, "QuestId")),
                v.TryGetProperty("PreQuestDetails", out var before) ? Named(Text(before, "PreFinishedQuestID")) : "", door.Id, door.Level, door.Exit);
        });
        return t;
    }

    static string Named(string id) => id is "None" ? "" : id;
    static bool Flag(JsonElement v, string name) => v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.True;
    static double Real(JsonElement v, string name) => v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0;
    static IEnumerable<JsonElement> Items(JsonElement v, string name) => v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Array ? x.EnumerateArray() : [];
    static string Place(JsonElement at)
    {
        var (p, r) = (at.GetProperty("Translation"), at.GetProperty("Rotation"));
        return FormattableString.Invariant($"{Real(p, "X"):F6},{Real(p, "Y"):F6},{Real(p, "Z"):F6}|{WorldTables.Rotator(Real(r, "X"), Real(r, "Y"), Real(r, "Z"), Real(r, "W"))}|1.000000,1.000000,1.000000");
    }
}
