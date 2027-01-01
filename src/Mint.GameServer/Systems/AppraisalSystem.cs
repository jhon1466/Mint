using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Appraiser level ("world level", F-314): rises with the account level, but levels 20, 40 and 50 also ask for a trial. The player
/// can lower it by one and raise it back, once a day. Limits of characters and Forks use the highest one, never the lowered one.
/// </summary>
internal static class AppraisalSystem
{
    // EWorldLevelMsgCToS and EWorldLevelMsgSToC
    public const int Decrease = 0, Restore = 1, AskTime = 4, Decreased = 5, Restored = 6, TimeLeft = 9;
    /// <summary>DT_RoleLevelBaseConfig: MinRestorWorldLevel and AjustWorldLevelCD.</summary>
    const int MinimumToChange = 3;
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(86400);

    static PlayerAppraisal Of(PlayerProfile player) => player.Events?.Appraisal ?? new PlayerAppraisal();
    static PlayerProfile With(PlayerProfile player, PlayerAppraisal appraisal) => player with { Events = (player.Events ?? PlayerEvents.Empty) with { Appraisal = appraisal } };

    /// <summary>The first trial that is still to be passed, or null.</summary>
    public static RoleLevelConfig? PendingTrial(GameDataManager data, PlayerProfile player)
    {
        int from = Of(player).TrialsFrom;
        return from == 0 || player.Sandbox ? null : data.RoleLevels.Values
            .Where(l => l.TrialQuest.Length > 0 && l.Level >= from && l.Level <= player.RoleLevel && !QuestSystem.IsDone(player, l.TrialQuest)).MinBy(l => l.Level);
    }

    public static int Highest(GameDataManager data, PlayerProfile player) =>
        player.Sandbox ? 5 : PendingTrial(data, player) is { } trial ? data.WorldLevel(trial.Level - 1) : data.WorldLevel(player.RoleLevel);

    public static int Current(GameDataManager data, PlayerProfile player) => Math.Max(0, Highest(data, player) - (Of(player).Reduced ? 1 : 0));

    /// <summary>Reaching a level with a trial leaves the account waiting for it.</summary>
    public static PlayerProfile Reached(GameDataManager data, PlayerProfile before, PlayerProfile after)
    {
        if (Of(after).TrialsFrom != 0) return after;
        var first = data.RoleLevels.Values.Where(l => l.TrialQuest.Length > 0 && l.Level > before.RoleLevel && l.Level <= after.RoleLevel).MinBy(l => l.Level);
        return first is null ? after : With(after, Of(after) with { TrialsFrom = first.Level });
    }

    /// <summary>MaxWorldLevel and LastAjustWorldLevelTime, in the order of the official login.</summary>
    public static (string, Action<BitWriter>)[] Properties(GameDataManager data, PlayerProfile player) =>
    [
        ("MaxWorldLevel", w => w.WriteInt32(Highest(data, player))),
        ("LastAjustWorldLevelTime", w => w.WriteUInt64((ulong)ServerTime.Local(Of(player).ChangedTicks))),
    ];

    public static void Follow(GameDataManager data, PlayerProfile before, PlayerProfile after, List<Outgoing> messages)
    {
        if (Highest(data, before) != Highest(data, after) || Of(before).ChangedTicks != Of(after).ChangedTicks) messages.Add(EventSystem.Property(Properties(data, after)));
    }

    static StateRpc Time(PlayerProfile player, DateTimeOffset now) =>
        new(EventSystem.LevelReply, w => w.Int32(TimeLeft).Wrappers(Wrapper.Int64(Left(player, now))));
    static long Left(PlayerProfile player, DateTimeOffset now) => Math.Clamp(Of(player).ChangedTicks + Wait.Ticks - now.UtcTicks, 0, Wait.Ticks);

    public static Outcome Handle(GameDataManager data, PlayerProfile player, int type, DateTimeOffset now)
    {
        if (type == AskTime) return new Outcome(player, "time to change the appraiser level", [Time(player, now)]);
        bool lower = type == Decrease;
        if (Highest(data, player) < MinimumToChange) return Outcome.Refuse($"the appraiser level can be changed from {MinimumToChange}");
        if (Of(player).Reduced == lower) return Outcome.Refuse(lower ? "the appraiser level is already lowered" : "the appraiser level is not lowered");
        if (Left(player, now) > 0) return Outcome.Refuse("the appraiser level was changed less than a day ago");
        var after = With(player, Of(player) with { Reduced = lower, ChangedTicks = now.UtcTicks });
        return new Outcome(after, $"appraiser level {Current(data, player)} -> {Current(data, after)}",
            [new StateRpc(EventSystem.LevelReply, w => w.Int32(lower ? Decreased : Restored).Wrappers(Wrapper.Int32(Current(data, after)))), Time(after, now)]);
    }
}
