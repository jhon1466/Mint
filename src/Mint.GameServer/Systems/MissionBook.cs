using Mint.Database;
using Mint.GameServer.Data;

namespace Mint.GameServer.Systems;

/// <summary>A mission as the journal shows it: the steps (quests) that share a title.</summary>
/// <param name="Last">Steps that end it.</param>
/// <param name="Doubts">Objectives that cannot be completed in Mint: the mission stops there.</param>
/// <param name="Reachable">False: no order of steps leads to its end.</param>
public sealed record Mission(string Id, string Name, string Kind, IReadOnlyList<string> Steps, IReadOnlyList<string> Last, IReadOnlyList<string> Doubts, bool Reachable, bool Played);

public static class MissionBook
{
    /// <summary>
    /// Kinds that the server has to count and Mint does not yet: their minigames are missing (F-310). The client reports by itself
    /// TALK, CONVOY, SEQUENCE, ARRIVE_AREA, INTERACT, CHASE_TARGET and CHANGE_TIME (HTGame.exe 0xA1758A0).
    /// </summary>
    static readonly HashSet<string> Missing = ["DRUM_SONG", "MUSEUM_DETECTIVE_SETTLE"];
    /// <summary>A step that waits for a sentence that is not in the files of the game cannot end either.</summary>
    static bool Stuck(GameDataManager data, QuestObjective o) => Missing.Contains(o.Type) || (o.Type == "CHAT_END" && !o.Targets.Any(data.Likeability.Items.ContainsKey));
    /// <summary>Finished in the real client against Mint, from start to end.</summary>
    static readonly HashSet<string> SeenComplete = ["MP01", "MP02"];

    public static IReadOnlyList<Mission> Build(GameDataManager data)
    {
        var reachable = Reachable(data);
        return data.World.Quests.Values.Where(q => q.Enabled && q.Objectives.Count > 0 && data.World.MissionNames.ContainsKey(q.Mission))
            .GroupBy(q => q.Mission, StringComparer.OrdinalIgnoreCase).Select(g =>
            {
                var inside = g.Select(q => q.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var ends = g.Where(q => !q.Next.Any(inside.Contains)).ToList();
                if (ends.Count == 0) ends = [.. g];
                double end = ends.Max(q => q.Order);
                var last = ends.Where(q => q.Order == end).Select(q => q.Id).ToList();
                string type = g.GroupBy(q => q.Kind).MaxBy(k => k.Count())!.Key;
                return new Mission(g.Key, data.World.MissionNames[g.Key], g.Any(q => q.Main) ? "story" : type switch
                {
                    "LIKING" or "BREAKTHROUGH" => "character", "FAVORABILITY_ATMOSPHERE" => "moment", "SIDE" or "MAIN" => "side", _ => "other",
                }, [.. g.Select(q => q.Id)], last, [.. g.SelectMany(q => q.Objectives).Where(o => !o.Optional && Stuck(data, o)).Select(o => o.Type).Distinct()],
                    last.All(reachable.Contains), SeenComplete.Contains(g.Key));
            }).OrderBy(m => m.Kind == "story" ? 0 : 1).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>"done", "doing" (begun and not finished) or "" (not begun).</summary>
    public static string State(Mission mission, PlayerProfile player)
    {
        var done = (player.CompletedQuests ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (mission.Last.All(done.Contains)) return "done";
        return mission.Steps.Any(done.Contains) || (player.Quests ?? []).Any(q => mission.Steps.Contains(q.QuestId, StringComparer.OrdinalIgnoreCase)) ? "doing" : "";
    }

    /// <summary>Every step whose requirements can be met by finishing others, whatever the level.</summary>
    static HashSet<string> Reachable(GameDataManager data)
    {
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var left = data.World.Quests.Values.Where(q => q.Enabled && q.Objectives.Count > 0).ToList();
        while (left.RemoveAll(q => QuestSystem.Allowed(data, q, done.Contains) && done.Add(q.Id)) > 0) { }
        return done;
    }
}
