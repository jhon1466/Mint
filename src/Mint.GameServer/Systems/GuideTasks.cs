using Mint.Database;
using Mint.GameServer.Data;

namespace Mint.GameServer.Systems;

/// <summary>
/// Progress of the guide tasks (DT_AdventureManualSimpleQuest), worked out from the saved account. Objectives of systems
/// that Mint does not have yet stay at 0. EventSystem pays them.
/// </summary>
internal static class GuideTasks
{
    public static IEnumerable<(GuideTask Task, int Done)> Progress(PlayerProfile player, GameDataManager data) =>
        data.World.GuideTasks.Select(task => (task, Math.Clamp(Count(player, task, data), 0, task.Amount)));

    static bool IsStarter(GameDataManager data, PlayerFork fork, string owner) =>
        fork.Serial == 1 && fork.ForkId.Equals(RewardSystem.DefaultStarter.ForkId, StringComparison.OrdinalIgnoreCase) && data.Protagonists.Contains(owner);

    internal static int Count(PlayerProfile player, GuideTask task, GameDataManager data)
    {
        var characters = player.Characters ?? [];
        var forks = player.Forks ?? [];
        return task.Objective switch
        {
            // "Heterotopia" are the Wertheimer towers, "Transfer" the phone boxes.
            "ActiveTeleport" => (player.Teleports ?? []).Count(t => t.Unlocked != 0 &&
                t.PointId.StartsWith(task.Target == "Heterotopia" ? "WertheimerTower" : "MapTransfer", StringComparison.OrdinalIgnoreCase)),
            "SubQuest" => task.Quests.Count > 0 && task.Quests.All(q => QuestSystem.IsDone(player, q)) ? 1 : 0,
            "CloneCompleted" => task.Target == "AdvVision"
                ? (int)Math.Min(task.Amount, VisionSystem.AdvancedWon(data, player, task.Quests, task.CloneLevel > 0 ? task.CloneLevel : 1, DateTimeOffset.UtcNow))
                : (int)Math.Min(task.Amount, CloneSystem.Won(player, task.Target, task.Quests)),
            "VisionCompleted" => (int)Math.Min(task.Amount, task.VisionIds.Count > 0
                ? task.VisionIds.Count(id => VisionSystem.IsCompleted(data, player, id, DateTimeOffset.UtcNow))
                : VisionSystem.CompletedCount(data, player, DateTimeOffset.UtcNow)),
            "FinishedTrialTeach" => TeachSystem.Of(player).Finished.Count,
            "Kill" when task.WorldBoss => (int)Math.Min(task.Amount, TycoonSystem.Count(player, WorldBossSystem.Kills)),
            "CityTycoonLevel" => TycoonSystem.Level(player),
            "AbyssCompleted" => AbyssSystem.Passed(player, task.Target, task.Level) ? task.Amount : 0,
            "AbilityUpgrade" => characters.Count(c => (c.Abilities ?? []).Count(a => a.Value >= task.Level) >= task.AbilityCount),
            "ItemLevel" => task.Target switch
            {
                "NOTIFY_CHARACTER_LEVEL" => characters.Count(c => c.Level >= task.Level),
                "NOTIFY_CHARACTER_BREAKTHROUGH_LEVEL" => characters.Count(c => c.BreakthroughLevel >= task.Level),
                "NOTIFY_FORK_STRENGTHENLEVEL" => forks.Count(f => f.Level >= task.Level),
                "NOTIFY_EQUIPMENT_STRENGTHEN_LEVEL" => (player.Modules ?? []).Count(m => m.Level >= task.Level && data.Equipment.Modules.GetValueOrDefault(m.ItemId)?.Core == task.Core),
                // Only the Fork that came with the protagonist does not count: the same one on somebody else was equipped by the player (E-65).
                "NOTIFY_CHARACTER_FORK" => forks.Count(f => f.CharacterId is { } owner && !IsStarter(data, f, owner)),
                "NOTIFY_CHARACTER_EQUIPMENTSLOT_CHANGE" => (player.Modules ?? []).Count(m => m.CharacterId is not null),
                _ => 0,
            },
            _ => 0,
        };
    }
}
