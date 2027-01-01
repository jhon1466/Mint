using Mint.Database;
using Mint.GameServer.Data;

namespace Mint.GameServer.Systems;

/// <summary>
/// Exploration of each area: DT_MapExploreValueConfig points for what the player has found. The same sum gives the
/// official values exactly (area 001: 21 stones, 1 tower, 2 phone boxes, ... = 698; F-161).
/// </summary>
internal static class ExplorationProgress
{
    /// <summary>Rows of MapExploreNumRec: area + kind.</summary>
    public static IReadOnlyList<(string Key, int Count)> Counts(PlayerProfile player, GameDataManager data) =>
        Found(player, data).GroupBy(f => f.Area + f.Kind).Select(g => (g.Key, g.Count())).ToList();

    public static IReadOnlyList<(string Area, int Value)> Areas(PlayerProfile player, GameDataManager data)
    {
        var found = Found(player, data).ToLookup(f => f.Area, f => f.Value, StringComparer.Ordinal);
        return data.World.ExploreAreas.Select(area => (area, found[area].Sum())).ToList();
    }

    static IEnumerable<(string Area, string Kind, int Value)> Found(PlayerProfile player, GameDataManager data)
    {
        foreach (string id in player.Collected ?? [])
        {
            if (id.StartsWith(ExplorationSystem.ViewMark, StringComparison.OrdinalIgnoreCase))
            {
                string view = id[ExplorationSystem.ViewMark.Length..];
                if (data.World.ViewAreas.TryGetValue(view, out string? area) && data.World.ExploreValues.TryGetValue(view, out int value))
                    // The official MapExploreNumRec names each sightseeing spot by its own id
                    // ("001WP_00101"), not by an aggregate "ViewPoint" key. The client uses that
                    // key to know which spot is finished (IsViewPointFinished and the map icon).
                    yield return (area, view, value);
                continue;
            }
            if (data.World.Collectibles.GetValueOrDefault(id) is { } c && Known(c.Kind == "OracleStone" ? "OracleStone" : "TreasureBox") is { } kind)
                yield return (c.AreaId, kind, data.World.ExploreValues[kind]);
        }
        foreach (var teleport in player.Teleports ?? [])
            if (teleport.Unlocked != 0 && data.TeleportPoints.GetValueOrDefault(teleport.PointId) is { } point &&
                Known(point.Id.Split('_')[0]) is { } kind)
                yield return (point.AreaId, kind, data.World.ExploreValues[kind]);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // Anomalies ("visions") are counted per area ("001Vision"), from the completed rows of
        // VisionDataRec (state 4). The official records include them in the area exploration
        // value and count; without them the anomalies come back unfinished on the map.
        if (data.World.ExploreValues.TryGetValue("Vision", out int visionValue))
            foreach (var row in VisionSystem.Effective(data, player, DateTimeOffset.UtcNow).Rows)
                if (row.State == 4 && data.Vision.Visions.TryGetValue(row.Id, out var vision) && vision.Area.Length > 0)
                    yield return (vision.Area, "Vision", visionValue);

        // Bosses of the world whose box was taken: "003Boss_15_BP_WorldBoss" in the official record (F-362).
        foreach (var (box, _) in WorldBossSystem.Boxes(data, player))
            if (Known(box.Id) is { } boss) yield return (box.Area, WorldBossSystem.RecordId(box), data.World.ExploreValues[boss]);

        // "异闻录" (MapExploreCustom): the nine Record_009xx markers of area 009. They are YaHaHa
        // flags in the BigWorld record; the official count key is "009Custom".
        if (data.World.ExploreValues.TryGetValue("Custom", out int customValue))
            foreach (var flag in player.WorldFlags ?? [])
                if (flag.Key.StartsWith("Record_009", StringComparison.OrdinalIgnoreCase) && WorldFlagSystem.Active(player, flag.Key, now))
                    yield return ("009", "Custom", customValue);

        string? Known(string kind) => data.World.ExploreValues.ContainsKey(kind) ? kind : null;
    }
}
