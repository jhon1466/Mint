using System.Text.Json;
using static Mint.GameServer.Data.ProgressionTables;

namespace Mint.GameServer.Data;

/// <summary>One star of a rival. With no condition of its own it is winning.</summary>
/// <param name="Ahead">Metres over the second.</param>
/// <param name="Seconds">Time that cannot be passed.</param>
public sealed record RaceStar(int Stamina, double? Ahead, double? Seconds, IReadOnlyList<string> Vehicles);
/// <param name="First">Known from the start: the first one of its team. The others wait for the one before them.</param>
public sealed record RacerInfo(string Id, string Fleet, string Track, string LimitKey, IReadOnlyList<RaceStar> Stars, bool First);
/// <param name="Level">Account level that opens it; -1 when only an event does.</param>
public sealed record FleetInfo(string Id, int Level, IReadOnlyList<(int Stars, string Drop)> Awards);
public sealed record RaceTrackInfo(string Id, string Level, double LeastSeconds, IReadOnlyList<string> LentVehicles);

/// <summary>Tables of the races (F-252).</summary>
public sealed class RacingTables
{
    /// <summary>In the order of the table, which is the order in which they open.</summary>
    public List<RacerInfo> RacerList { get; } = [];
    public Dictionary<string, RacerInfo> Racers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, FleetInfo> Fleets { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, RaceTrackInfo> Tracks { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Tracks to race with friends and the rival who opens each.</summary>
    public List<(string Id, string Racer)> Invites { get; } = [];
    public HashSet<string> KeyTypes { get; } = [];

    // The condition classes are lost by the exporter; they were read from the package itself: this team is "Custom" and closed in the official records.
    const string EventFleet = "Fleet999";

    public static RacingTables Load(string directory)
    {
        var t = new RacingTables();
        Rows(directory, "Racing/DT_Fleet", (id, v) => t.Fleets[id] = new(id, id == EventFleet ? -1 : (int)Number(Child(v, "UnlockFleetCondition"), "RoleLevel"),
            [.. Items(v, "StarAwardsData").Select(a => ((int)Number(a, "StarCount"), Text(a, "AwardDropID")))]));
        Rows(directory, "Racing/DT_RaceTrack", (id, v) => t.Tracks[id] = new(id, Text(v, "BelongsLevel"), Real(v, "LeastCompleteTime"),
            [.. Items(v, "LockVehicles").Select(x => x.GetString() ?? "")]));
        Rows(directory, "Racing/DT_Racer", (id, v) =>
        {
            string fleet = Text(v, "BelongsFleetID");
            var racer = new RacerInfo(id, fleet, Text(v, "RaceTrackID"), Text(v, "LimitVehicleItemID"),
                [.. Items(v, "PVEObjectives").Select(o => new RaceStar((int)Number(o, "CostStaminaAmountBase"), o.TryGetProperty("AheadDistance", out _) ? Real(o, "AheadDistance") : null,
                    o.TryGetProperty("TimeLimit", out _) ? Real(o, "TimeLimit") : null, [.. Items(o, "LimitVehicles").Select(x => x.GetString() ?? "")]))],
                fleet is "" or "None" || t.RacerList.All(r => r.Fleet != fleet));
            t.RacerList.Add(racer);
            t.Racers[id] = racer;
        });
        Rows(directory, "Racing/DT_RacingInviteModeData", (id, v) => t.Invites.Add((id, Text(v, "UnlockRacerID"))));
        Rows(directory, "Racing/DT_RacingGameMode", (id, v) => { if (id == "PVE") foreach (var type in Items(v, "UseVehicleKeyTypes")) t.KeyTypes.Add((type.GetString() ?? "").Split("::")[^1]); });
        return t;
    }

    static JsonElement Child(JsonElement v, string name) => v.TryGetProperty(name, out var x) ? x : default;
    static double Real(JsonElement v, string name) => v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0;
    static IEnumerable<JsonElement> Items(JsonElement v, string name) => v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Array ? x.EnumerateArray() : [];
}
