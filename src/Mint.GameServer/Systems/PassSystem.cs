using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Combat pass, free rewards only (F-231): the other track is sold for real money and Mint never sells it. The season
/// comes from the dates of the game tables.
/// </summary>
internal static class PassSystem
{
    const int CheckFn = 602, SubmitAllFn = 863, SubmitFn = 864, ReceiveFn = 742, ExpReply = 347, ReceivedReply = 348, ShownReply = 439;
    const int TypePass = 3;

    static bool Open(GameDataManager data, PlayerProfile player) => EventSystem.Unlocked(data, player, "CombatAward");
    static long Period(EventTask task, DateTimeOffset now) => ShopSystem.PeriodStart(task.Refresh, now);

    /// <summary>The pass of today's season; an old season or week starts again.</summary>
    static PlayerPass? Current(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        if (data.Events.SeasonAt(now) is not { } season) return null;
        var pass = EventSystem.Of(player).Pass is { } saved && saved.Season == season.Id ? saved : new PlayerPass(season.Id);
        long week = ShopSystem.PeriodStart("Weekly", now);
        return pass.Week == week ? pass : pass with { Week = week, WeekExp = 0 };
    }

    static IEnumerable<EventTask> Tasks(GameDataManager data, PlayerPass pass) =>
        data.Events.Seasons.First(s => s.Id == pass.Season).Tasks.Select(id => data.Events.PassTasks.GetValueOrDefault(id)).OfType<EventTask>();

    static PassTaskState State(PlayerPass pass, EventTask task, DateTimeOffset now) =>
        pass.Tasks?.FirstOrDefault(t => t.Id == task.Id && t.Period == Period(task, now)) ?? new PassTaskState(task.Id, 0, false, Period(task, now));

    /// <summary>What can be read from the account at any time; the rest is counted in <see cref="Track"/>.</summary>
    static long Done(GameDataManager data, PlayerProfile player, PlayerPass pass, EventTask task, DateTimeOffset now) => Math.Min(task.Amount, task.Objective switch
    {
        "DailySign" => task.Amount,
        "ActivationValue" => DailySystem.Today(player, now).Activation,
        "SubQuest" => task.Quests.Count(q => QuestSystem.IsDone(player, q)),
        "ItemLevel" when task.Target == "NOTIFY_CHARACTER_LEVEL" => (player.Characters ?? []).Count(c => c.Level >= task.Level),
        "ItemLevel" when task.Target == "NOTIFY_FORK_STRENGTHENLEVEL" => (player.Forks ?? []).Count(f => f.Level >= task.Level),
        "EquipmentLevelUp" => (player.Modules ?? []).Count(m => m.Level >= task.Level && data.Equipment.Modules.GetValueOrDefault(m.ItemId)?.Core == task.Target.EndsWith("_CORE", StringComparison.Ordinal)),
        "AbyssCompleted" => AbyssSystem.Passed(player, task.Target, task.Level) ? task.Amount : 0,
        _ => State(pass, task, now).Done,
    });

    public static PlayerProfile Track(GameDataManager data, PlayerProfile before, PlayerProfile after, DateTimeOffset now)
    {
        if (Current(data, after, now) is not { } pass) return after;
        static long Amount(PlayerProfile p, string id) => (p.Items ?? []).Where(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
        static int Rolls(PlayerProfile p) => (p.Gacha?.Boards ?? []).Sum(b => b.Total);
        static int Gifts(PlayerProfile p) => (p.Likeability?.Roles ?? []).Sum(r => r.Gifts);
        long Counted(string key) => TycoonSystem.Count(after, key) - TycoonSystem.Count(before, key);
        List<PassTaskState>? states = null;
        foreach (var task in Tasks(data, pass))
        {
            long gain = task.Objective switch
            {
                "ItemInBag" => (Amount(after, task.Target) - Amount(before, task.Target)) * (task.Spend ? -1 : 1),
                "RollDice" => Rolls(after) - Rolls(before),
                "ForkLottery" => (after.Gacha?.Forks?.Total ?? 0) - (before.Gacha?.Forks?.Total ?? 0),
                "SendGift" => Gifts(after) - Gifts(before),
                "CommonStaminaUsed" => Counted(CityStaminaSystem.Used + task.Target),
                "EquipmentLottery" => Counted(ModuleSystem.Rolled),
                "CloneCompleted" => CloneSystem.Won(after, task.Target, task.Quests) - CloneSystem.Won(before, task.Target, task.Quests),
                _ => 0,
            };
            var state = State(pass, task, now);
            if (gain <= 0 || state.Submitted || state.Done >= task.Amount) continue;
            states ??= [.. pass.Tasks ?? []];
            states.RemoveAll(s => s.Id == task.Id);
            states.Add(state with { Done = Math.Min(task.Amount, state.Done + gain) });
        }
        return states is null ? after : after with { Events = EventSystem.Of(after) with { Pass = pass with { Tasks = states } } };
    }

    static List<EventTask> Ready(GameDataManager data, PlayerProfile player, PlayerPass pass, DateTimeOffset now) => !Open(data, player) ? []
        : [.. Tasks(data, pass).Where(t => !State(pass, t, now).Submitted && Done(data, player, pass, t, now) >= t.Amount)];
    static List<int> ReadyLevels(PlayerPass pass) => [.. Enumerable.Range(1, pass.Level).Except(pass.Taken ?? [])];

    public static bool HasTasks(GameDataManager data, PlayerProfile player, DateTimeOffset now) => Current(data, player, now) is { } pass && Ready(data, player, pass, now).Count > 0;
    public static bool HasLevels(GameDataManager data, PlayerProfile player, DateTimeOffset now) => Open(data, player) && Current(data, player, now) is { } pass && ReadyLevels(pass).Count > 0;

    public static IEnumerable<(string Id, long Done, long Amount, int State, int Type, int Refresh)> Rows(GameDataManager data, PlayerProfile player, DateTimeOffset now) =>
        Current(data, player, now) is not { } pass ? [] : Tasks(data, pass).Select(t =>
        {
            long done = Done(data, player, pass, t, now);
            return (t.Id, done, t.Amount, State(pass, t, now).Submitted ? 3 : done >= t.Amount ? 2 : 1, TypePass, t.Refresh switch { "Daily" => 1, "Weekly" => 2, _ => 0 });
        });

    static Action<BitWriter> Records(PassSeason season, PlayerPass pass) => w =>
    {
        w.WriteUInt16((ushort)season.MaxLevel);
        for (int level = 1; level <= season.MaxLevel; level++)
        {
            w.WriteInt32(pass.Taken?.Contains(level) == true ? 1 : 0);
            w.WriteInt32(0); // paid pass
        }
    };

    public static IReadOnlyList<Outgoing> Login(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        if (Current(data, player, now) is not { } pass || data.Events.SeasonAt(now) is not { } season) return [];
        return
        [
            EventSystem.Property(
                ("CombatAwardEntranceConfigId", w => RpcWriter.RawName(w, season.Id)),
                ("CombatAwardLevel", w => w.WriteInt32(pass.Level)),
                ("CombatAwardExp", w => w.WriteInt32(pass.Exp)),
                ("WeekLimitedCombatAwardExp", w => w.WriteInt32(pass.WeekExp)),
                ("CombatAwardCertificateType", w => w.WriteByte(0)),
                ("CombatAwardEndDateTime", w => w.WriteUInt64((ulong)season.End.LocalDateTime.Ticks))),
            EventSystem.Property(("CombatAwardRecords", Records(season, pass))),
        ];
    }

    internal static StateRpc Exp(PlayerPass now, PlayerPass? before) => new(ExpReply, w =>
    {
        w.Name(now.Season).Int32(now.Level).Int32(now.Exp).Int32(now.WeekExp);
        if (before is null) w.Default().Int32(0).Int32(0).Int32(0);
        else w.Name(before.Season).Int32(before.Level).Int32(before.Exp).Int32(before.WeekExp);
    });
    /// <summary>Records after and before a claim.</summary>
    internal static StateRpc Received(PassSeason season, PlayerPass now, PlayerPass? before) => new(ReceivedReply, w =>
    {
        w.Raw.WriteBit(true);
        Records(season, now)(w.Raw);
        w.Raw.WriteBit(before is not null);
        if (before is not null) Records(season, before)(w.Raw);
    });

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int function, RpcReader args, DateTimeOffset now)
    {
        if (function is not (CheckFn or SubmitAllFn or SubmitFn or ReceiveFn)) return null;
        if (function == CheckFn) return new Outcome(player, "combat pass opened", []);
        if (Current(data, player, now) is not { } pass || data.Events.SeasonAt(now) is not { } season) return Outcome.Refuse("no combat pass on this date");
        if (!Open(data, player)) return Outcome.Refuse("the combat pass is not unlocked");
        if (function != ReceiveFn)
        {
            string? only = function == SubmitFn ? args.Name() : null;
            var ready = Ready(data, player, pass, now).Where(t => only is null || t.Id == only).ToList();
            if (ready.Count == 0) return Outcome.Refuse("no combat pass task to hand in");
            int limited = Math.Clamp(ready.Where(t => t.Capped).Sum(t => t.Exp), 0, Math.Max(0, season.WeekMaxExp - pass.WeekExp));
            int exp = pass.Exp + limited + ready.Where(t => !t.Capped).Sum(t => t.Exp), level = pass.Level;
            while (level < season.MaxLevel && level < season.Levels.Count && season.Levels[level].Exp > 0 && exp >= season.Levels[level].Exp) exp -= season.Levels[level++].Exp;
            var states = (pass.Tasks ?? []).Where(s => ready.All(t => t.Id != s.Id)).Concat(ready.Select(t => State(pass, t, now) with { Done = t.Amount, Submitted = true })).ToList();
            var next = pass with { Level = level, Exp = level >= season.MaxLevel ? 0 : exp, WeekExp = pass.WeekExp + limited, Tasks = states };
            return new Outcome(player with { Events = EventSystem.Of(player) with { Pass = next } }, $"combat pass tasks {string.Join(", ", ready.Select(t => t.Id))}: level {pass.Level} -> {level}",
                [Exp(next, pass)]);
        }

        var levels = ReadyLevels(pass).Where(l => l <= season.Levels.Count).ToList();
        if (levels.Count == 0) return Outcome.Refuse("no combat pass level to claim");
        var rewards = levels.Select(l => season.Levels[l - 1]).Where(l => l.Amount > 0 && l.ItemId is not ("" or "None")).GroupBy(l => l.ItemId, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RewardSystem.Reward(g.Key, g.Sum(l => (long)l.Amount))).ToList();
        var taken = pass with { Taken = [.. pass.Taken ?? [], .. levels] };
        var noted = player with { Events = EventSystem.Of(player) with { Pass = taken } };
        var after = RewardSystem.Apply(data, noted, rewards);
        // Official order: window, new records (of every level), and the same records as a property.
        var messages = new List<Outgoing>
        {
            new StateRpc(ShownReply, w => w.Awards([.. rewards.Select(r => (r.ItemId, r.Amount))]).Bool(levels.Any(l => season.Levels[l - 1].Notice)).Int32(pass.Level)),
            Received(season, taken, pass),
            EventSystem.Property(("CombatAwardRecords", Records(season, taken))),
        };
        ExplorationSystem.AddRoleExp(data, messages, player, after);
        ProgressionSystem.AddStacks(messages, player, after, 86);
        return new Outcome(after, $"combat pass levels {string.Join(", ", levels)} claimed", messages);
    }
}
