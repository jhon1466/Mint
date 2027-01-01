using Mint.Database;
using Mint.GameServer.Data;

namespace Mint.GameServer.Systems;

/// <param name="Flag">YaHaHa id, or anomaly if <paramref name="Vision"/>.</param>
/// <param name="Done">The flag has to be set (the anomaly finished), or the opposite.</param>
public sealed record SceneCondition(string Flag, bool Vision, bool Done);
/// <summary>Row of ActivityLocalDataLayerDataTable: a part of the map that is there while its conditions hold.</summary>
/// <param name="Layers">Layer instances by map.</param>
public sealed record SceneLayer(string Id, IReadOnlyList<(string Map, string Layer)> Layers, SceneCondition? Open, SceneCondition? Close, bool OnlyLoad);

/// <summary>
/// Parts of the map that appear with an anomaly or a boss (E-128): the ring of a boxer, the sea of the whale and the boss in it. The client
/// only says which switch it has changed; the official server answers with 271 action 39 (on) or 40 (off) 0.2 s later (F-357).
/// Rows without an opening condition (AutoActive) depend on the area and the login message deals with them.
/// </summary>
internal static class SceneSystem
{
    const int Off = 0;

    internal static bool Holds(GameDataManager data, PlayerProfile player, SceneCondition condition, DateTimeOffset now) => condition.Done ==
        (condition.Vision ? VisionSystem.IsCompleted(data, player, condition.Flag, now) : WorldFlagSystem.Active(player, condition.Flag, now.ToUnixTimeSeconds()));

    static bool IsOpen(GameDataManager data, PlayerProfile player, SceneLayer row, DateTimeOffset now) =>
        row.Open is { } open && Holds(data, player, open, now) && !(row.Close is { } close && close != open && Holds(data, player, close, now));

    /// <summary>State that each layer of the player's map should have: active, only loaded, or off.</summary>
    internal static Dictionary<string, int> States(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        var states = new Dictionary<string, int>();
        string map = QuestSystem.MapOf(player);
        foreach (var row in data.World.Scenes)
        {
            if (row.Open is null) continue;
            int state = !IsOpen(data, player, row, now) ? Off : row.OnlyLoad ? QuestSystem.LayerLoaded : QuestSystem.LayerActive;
            foreach (var (on, layer) in row.Layers)
                if (on.Equals(map, StringComparison.OrdinalIgnoreCase) && (!states.TryGetValue(layer, out int had) || had == Off || state == QuestSystem.LayerActive)) states[layer] = state;
        }
        return states;
    }

    public static IEnumerable<StateRpc> Login(GameDataManager data, PlayerProfile player, DateTimeOffset now) =>
        States(data, player, now).Where(s => s.Value != Off).Select(s => QuestSystem.Layer(s.Key, s.Value));

    public static void Follow(GameDataManager data, PlayerProfile before, PlayerProfile after, List<Outgoing> messages, DateTimeOffset now)
    {
        if (ReferenceEquals(before.WorldFlags, after.WorldFlags) && ReferenceEquals(before.Events, after.Events)) return;
        var had = States(data, before, now);
        foreach (var (layer, state) in States(data, after, now))
        {
            int old = had.GetValueOrDefault(layer);
            if (old == state) continue;
            if (old != Off && state != QuestSystem.LayerActive) messages.Add(QuestSystem.Layer(layer, old == QuestSystem.LayerActive ? QuestSystem.LayerInactive : QuestSystem.LayerUnloaded));
            if (state != Off) messages.Add(QuestSystem.Layer(layer, state));
        }
    }
}
