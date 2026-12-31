using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.Gate;

namespace Mint.GameServer.Systems;

/// <summary>
/// Achievements (F-166). Progress and rewards come from DT_AchievementConfigInfo; the client claims a whole category
/// through the AchievementComponent of the PlayerState. Kinds that Mint cannot measure stay without a row.
/// </summary>
internal static class AchievementSystem
{
    /// <summary>Requests of the component reach the handlers with this channel number.</summary>
    /// <summary>Components have no channel of their own. Negative: every channel above 4 can be a character (F-228).</summary>
    public const int Channel = -1;
    /// <summary>bIsActive, bReplicates, ClientPopupAchievementTips, ServerAchievementRPC, ServerRequestAchievementData.</summary>
    public const int FunctionCount = 5, PopupFn = 2, RequestFn = 3, DataFn = 4;
    const int MessageType = 103, ClaimCategory = 3, Reason = 24;
    internal static string? CategoryAt(int index) => Categories.ElementAtOrDefault(index);
    static readonly string[] Categories = ["MainTypeExplore", "MainTypeFight", "MainTypeQuest", "MainTypeInterest", "MainTypeSocial", "MainTypeDevelop", "MainTypePlay", "MainTypeCity"];

    /// <summary>What the account has of an achievement, or null if Mint does not measure its kind.</summary>
    static long? Measure(PlayerProfile p, AchievementInfo a, GameDataManager data)
    {
        if (a.Condition is not { } condition) return null;
        long Points(string prefix) => (p.Teleports ?? []).Count(t => t.Unlocked != 0 && t.PointId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        int.TryParse(condition, out int level);
        return a.Type switch
        {
            "RoleLevel" when condition == "" => p.RoleLevel,
            "SubmitQuest" when condition is not ("" or "?") => QuestSystem.IsDone(p, condition) ? 1 : 0,
            "VisionComplete" when condition is not ("" or "?") => VisionSystem.IsCompleted(data, p, condition, DateTimeOffset.UtcNow) ? 1 : 0,
            // The first character does not count: the official account showed 1 when it got its second one.
            "ItemGet" when condition == "ITEM_TYPE_CHARACTER" => Math.Max(0, (p.Characters?.Count ?? 0) - 1),
            "ItemGet" when condition == "ITEM_TYPE_FORK" => p.Obtained?.GetValueOrDefault(RewardSystem.AnyFork) ?? 0,
            "ItemGet" when condition is not ("" or "?") && !condition.StartsWith("ITEM_", StringComparison.Ordinal) =>
                p.Obtained?.GetValueOrDefault(condition.ToLowerInvariant()) ?? 0,
            "TeleportData" when condition == "=0" => Points("MapTransfer"),
            "TeleportData" when condition.StartsWith("MapTransfer", StringComparison.OrdinalIgnoreCase) =>
                (p.Teleports ?? []).Any(t => t.Unlocked != 0 && t.PointId.Equals(condition, StringComparison.OrdinalIgnoreCase)) ? 1 : 0,
            "WertheimerTowerCount" when condition == "" => Points("WertheimerTower"),
            "CharacterFixedLevel" when level > 0 => (p.Characters ?? []).Count(c => c.Level >= level),
            "ForkFixedLevel" when level > 0 => (p.Forks ?? []).Count(f => f.Level >= level),
            "OpenTreasureBox" when condition == "" => (p.Collected ?? []).Count(id => data.World.Collectibles.GetValueOrDefault(id)?.Kind is "Common" or "Envir"),
            "StoreOpen" when condition == "" => StoreSystem.Of(p).Brands.Count,
            "StoreOnlineStar" when condition == "" => StoreOnlineSystem.Stars(data, StoreSystem.Of(p)),
            "RaceGamePVE" when condition is not ("" or "?") => RacingSystem.Of(p).Results.Any(r => r.Beaten && r.Racer.Equals(condition, StringComparison.OrdinalIgnoreCase)) ? 1 : 0,
            "EquipmentFixed" when condition.Split('|') is [var kind, var quality, var least] && int.TryParse(least, out int wanted) => (p.Modules ?? []).Count(m =>
                m.Level >= wanted && data.Progression.Items.GetValueOrDefault(m.ItemId)?.Quality == quality && data.Equipment.Modules.GetValueOrDefault(m.ItemId)?.Core == kind.EndsWith("_CORE", StringComparison.Ordinal)),
            "ProactiveSkillUpgrade" when condition.StartsWith("Ability.", StringComparison.Ordinal) => (p.Characters ?? []).Sum(c =>
                (data.CharacterAbilities.GetValueOrDefault(c.CharacterId) ?? []).Where(s => s.SkillTag == condition).Sum(s => (long)Math.Max(0, c.AbilityLevel(s.SkillId) - 1))),
            "LikeabilityLevel" when level > 0 => (p.Likeability?.Roles ?? []).FirstOrDefault(r => r.RoleId == condition)?.Level ?? 0,
            "LikeabilityFixedLevel" when level > 0 => (p.Likeability?.Roles ?? []).Count(r => r.Level >= level),
            "LikeabilityGiveGift" when level > 0 => TycoonSystem.Count(p, LikeabilitySystem.GiftsGiven + condition),
            "BuyVehicle" when condition == "" => VehicleSystem.Owned(data, p).Count,
            "BuyRealEstate" when condition == "" => HomeSystem.Of(p).Houses.Count,
            "FurnitureUpgrade" when condition == "" => HomeSystem.Of(p).Special.Sum(s => Math.Max(0, s.Level - 1)),
            "CommonStaminaConsumed" when condition == CityStaminaSystem.City => TycoonSystem.Count(p, "CommonStaminaUsed"),
            "CityEventEvil" when condition == "" => TycoonSystem.Count(p, "CityEvent"),
            "ClawGet" when condition == "" => TycoonSystem.Count(p, ClawSystem.Won),
            "TaxiFinished" when condition == "" => TycoonSystem.Count(p, "TaxiGameplayFinishedCnt"),
            "OrderFinished" when condition == "" => TycoonSystem.Count(p, "TakeOrders"),
            "Fish" when condition == "" => TycoonSystem.Count(p, FishingSystem.Caught),
            "RollDice" when condition == "" => (p.Gacha?.Modules ?? []).Sum(m => (long)m.Rolls),
            "CityAbilityLevel" when condition == "" => (p.Characters ?? []).SelectMany(c => c.Abilities ?? []).Where(x => PlayerCharacter.IsCityAbility(x.Key)).Sum(x => (long)x.Value),
            _ => null,
        };
    }

    public static bool IsMeasured(PlayerProfile player, AchievementInfo a, GameDataManager data) => Measure(player, a, data) is not null;

    /// <summary>Rows appear with the first change, as in the official account, and stop when the goal is reached.</summary>
    public static PlayerProfile Track(GameDataManager data, PlayerProfile before, PlayerProfile after, List<Outgoing> messages)
    {
        List<PlayerAchievement>? rows = null;
        foreach (var a in data.World.Achievements.Values)
        {
            if (Measure(after, a, data) is not { } now || now <= 0) continue;
            if (now <= (Measure(before, a, data) ?? 0)) continue;
            rows ??= (after.Achievements ?? []).ToList();
            int index = rows.FindIndex(r => r.Id.Equals(a.Id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0 && (rows[index].AchievedTicks != 0 || rows[index].Progress >= now)) continue;
            var row = new PlayerAchievement(a.Id, now, now >= a.Amount ? DateTime.Now.Ticks : 0, Repeated: index >= 0);
            if (index >= 0) rows[index] = row; else rows.Add(row);
            // The Playstation ones are trophies of that platform: they have a row but no window.
            if (row.AchievedTicks != 0 && !a.Id.StartsWith("Playstation", StringComparison.OrdinalIgnoreCase)) messages.Add(new ComponentRpc(PopupFn, w => WriteTip(w, row)));
        }
        return rows is null ? after : after with { Achievements = rows };
    }

    /// <summary>What the account did before Mint measured it: its rows, without windows.</summary>
    public static PlayerProfile CatchUp(GameDataManager data, PlayerProfile player)
    {
        if (player.Sandbox) return player;
        var rows = (player.Achievements ?? []).ToList();
        int known = rows.Count;
        foreach (var a in data.World.Achievements.Values)
            if (rows.All(r => !r.Id.Equals(a.Id, StringComparison.OrdinalIgnoreCase)) && Measure(player, a, data) is > 0 and var now)
                rows.Add(new PlayerAchievement(a.Id, now, now >= a.Amount ? DateTime.Now.Ticks : 0, Repeated: false));
        return rows.Count == known ? player : player with { Achievements = rows };
    }

    /// <summary>TArray of FHTAchievementRowData; the official message always carries tick 0.</summary>
    internal static void WriteTip(RpcWriter rpc, PlayerAchievement row)
    {
        var w = rpc.Raw;
        w.WriteBit(true);
        w.WriteUInt16(1);
        RpcWriter.RawName(w, row.Id);
        w.WriteUInt64((ulong)row.Progress);
        w.WriteUInt64(0);
        w.WriteBit(false);                                  // bGotAward
        w.WriteUInt16((ushort)(row.Repeated ? 1 : 0));      // SubProgresses
        if (row.Repeated) w.WriteUInt64(0);
        w.WriteUInt64(0);                                   // HistoryProgress
        w.WriteBit(false);                                  // bHostSynced
    }

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (channel != Channel || function != RequestFn) return null;
        var values = args.HottaInts(out int type);
        if (type != MessageType || values.Count != 2 || values[0] != ClaimCategory)
            return Outcome.Refuse($"achievement message {type} [{string.Join(",", values)}] is not known");
        if (values[1] < 0 || values[1] >= Categories.Length) return Outcome.Refuse($"achievement category {values[1]} does not exist");
        string category = Categories[values[1]];
        var ready = (player.Achievements ?? []).Where(r => r is { AchievedTicks: not 0, Claimed: false } &&
            data.World.Achievements.GetValueOrDefault(r.Id)?.Category == category).ToList();
        var rewards = ready.SelectMany(r => data.World.Achievements[r.Id].Awards).GroupBy(a => a.ItemId, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RewardSystem.Reward(g.Key, g.Sum(a => (long)a.Amount))).ToList();
        if (ready.Count == 0) return Outcome.Refuse($"nothing to claim in {category}");
        var paid = RewardSystem.Apply(data, player, rewards) with
        {
            Achievements = player.Achievements!.Select(r => ready.Contains(r) ? r with { Claimed = true } : r).ToList(),
        };
        var messages = new List<Outgoing>();
        if (rewards.Count > 0) messages.Add(ProgressionSystem.Popup(rewards));
        ExplorationSystem.AddRoleExp(data, messages, player, paid);
        ProgressionSystem.AddStacks(messages, player, paid, Reason, toast: true);
        return new Outcome(paid, $"{ready.Count} achievements claimed: {string.Join(", ", ready.Select(r => r.Id))}", messages);
    }

    public static List<RecordValue[]> Rows(PlayerProfile player) => (player.Achievements ?? []).Select(a => new[]
    {
        RecordValue.Ansi(a.Id), RecordValue.Long(a.Progress), RecordValue.Long(a.AchievedTicks), a.Claimed ? 1 : 0,
        RecordValue.Ansi(a.Repeated ? "0" : ""), RecordValue.Long(0), 0
    }).ToList();
}
