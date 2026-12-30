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
        var found = Found(player, data).ToLookup(f => f.Area, f => data.World.ExploreValues[f.Kind], StringComparer.Ordinal);
        return data.World.ExploreAreas.Select(area => (area, found[area].Sum())).ToList();
    }

    static IEnumerable<(string Area, string Kind)> Found(PlayerProfile player, GameDataManager data)
    {
        foreach (string id in player.Collected ?? [])
            if (data.World.Collectibles.GetValueOrDefault(id) is { } c && Known(c.Kind == "OracleStone" ? "OracleStone" : "TreasureBox") is { } kind)
                yield return (c.AreaId, kind);
        foreach (var teleport in player.Teleports ?? [])
            if (teleport.Unlocked != 0 && data.TeleportPoints.GetValueOrDefault(teleport.PointId) is { } point &&
                Known(point.Id.Split('_')[0]) is { } kind)
                yield return (point.AreaId, kind);

        string? Known(string kind) => data.World.ExploreValues.ContainsKey(kind) ? kind : null;
    }
}
