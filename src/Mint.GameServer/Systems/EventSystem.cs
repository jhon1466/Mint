using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Rewards that the player claims by hand: account levels, guide, hunter's path, sign-in, collected Forks and city tasks
/// (F-231). The state of each one travels in the properties the official server sends at login. Values and prizes come
/// from the game tables; tasks of systems that Mint lacks stay at 0.
/// </summary>
internal static class EventSystem
{
    public const int LevelFn = 897, LevelReply = 483, ActivityFn = 557, ActivityReply = 208, SignFn = 558, SignReply = 209, PathFn = 559, PathReply = 210,
        ForkFn = 556, CityFn = 554, WizardFn = 862, ChapterFn = 741, ChapterReply = 387;
    const int Reason = 86, TypeGoals = 5, TypeCity = 9;

    public static PlayerEvents Of(PlayerProfile player) => player.Events ?? PlayerEvents.Empty;
    public static bool Unlocked(GameDataManager data, PlayerProfile player, string function) => FunctionUnlockSystem.UnlockedFunctions(data, player).Contains(function);

    // --- account levels
    /// <summary>Nobody pays level 1 on arrival, so it is only taken when it was claimed: the official new account claims 1, 2 and 3 together (E-62).</summary>
    public static IReadOnlyList<int> ClaimedLevels(PlayerProfile player) =>
        [.. Of(player).FirstLevel ? new[] { 1 } : [], .. (Of(player).Levels ?? Enumerable.Range(1, Math.Max(0, player.RoleLevel))).Where(l => l != 1)];
    public static List<int> ReadyLevels(GameDataManager data, PlayerProfile player) => [.. Enumerable.Range(1, Math.Max(0, player.RoleLevel)).Except(ClaimedLevels(player))
        .Where(l => data.RoleLevels.TryGetValue(l, out var row) && data.DropGroups.ContainsKey(row.AwardDropId))];

    /// <summary>Before levels were claimed by hand they were paid on arrival: those count as taken.</summary>
    public static PlayerProfile KeepPaidLevels(PlayerProfile before, PlayerProfile after) => after.RoleLevel == before.RoleLevel || Of(after).Levels is not null ? after
        : after with { Events = Of(after) with { Levels = ClaimedLevels(before) } };

    // --- guide
    public static int Chapter(GuideTask task) => task.Chapter;
    public static bool IsSubmitted(PlayerProfile player, string id) => Of(player).Submitted?.Contains(id) == true;
    static List<GuideTask> ReadyGuide(GameDataManager data, PlayerProfile player, int chapter) => [.. GuideTasks.Progress(player, data)
        .Where(t => t.Task.Chapter == chapter && t.Done >= t.Task.Amount && !IsSubmitted(player, t.Task.Id)).Select(t => t.Task)];
    static bool ChapterReady(GameDataManager data, PlayerProfile player, int chapter) => Of(player).Chapters?.Contains(chapter) != true &&
        data.World.GuideTasks.Where(t => t.Chapter == chapter).ToList() is { Count: > 0 } tasks && tasks.All(t => IsSubmitted(player, t.Id));
    /// <summary>The page on which the guide opens: the one after the last whose prize was taken (0x946D1F0).</summary>
    static int CurrentChapter(PlayerProfile player) => (Of(player).Chapters ?? []).DefaultIfEmpty(0).Max() + 1;
    /// <summary>
    /// Only the current page lights the mark. The official account of 27/12 was on page 2 with fifteen tasks ready on pages 3 to 9 and had no mark,
    /// nor did it get one when AD9002 was finished (F-325, E-93).
    /// </summary>
    public static bool GuideHasRewards(GameDataManager data, PlayerProfile player) =>
        CurrentChapter(player) is var current && (ReadyGuide(data, player, current).Count > 0 || ChapterReady(data, player, current));
    static int ChapterMask(PlayerProfile player) => (Of(player).Chapters ?? []).Aggregate(0, (mask, c) => mask | 1 << c);

    // --- hunter's path, sign-in, Forks
    public static bool PathOpen(GameDataManager data, PlayerProfile player) => Unlocked(data, player, "WorldLevelReward");
    public static List<PathSlot> ReadyPath(GameDataManager data, PlayerProfile player) => !PathOpen(data, player) ? []
        : [.. data.Events.Path.Where(s => player.RoleLevel >= s.Level && (Of(player).Path >> s.Index & 1) == 0)];
    public static List<int> ReadySign(GameDataManager data, PlayerProfile player) =>
        [.. Enumerable.Range(0, Math.Min(Of(player).SignDays, data.Events.SignIn.Count)).Where(i => (Of(player).Signed >> i & 1) == 0)];
    static bool OwnsFork(PlayerProfile player, string id) => (player.Forks ?? []).Any(f => Same(f.ForkId, id));
    public static List<ForkEntry> ReadyForks(GameDataManager data, PlayerProfile player) =>
        [.. data.Events.Forks.Where(f => OwnsFork(player, f.ForkId) && Of(player).Forks?.Contains(f.ForkId) != true)];
    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>One more day of the sign-in event, once a day.</summary>
    public static PlayerProfile SignToday(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        var events = Of(player);
        long day = ShopSystem.PeriodStart("Daily", now);
        return player.Sandbox || events.SignDay == day || events.SignDays >= data.Events.SignIn.Count ? player
            : player with { Events = events with { SignDay = day, SignDays = events.SignDays + 1 } };
    }

    /// <summary>What each system of the city has counted (F-242).</summary>
    static long CityProgress(PlayerProfile player, EventTask task) => task.Objective switch
    {
        "CityTycoonLevel" => TycoonSystem.Of(player).Level,
        "CommonStaminaTotalUsed" => TycoonSystem.Count(player, "CommonStaminaUsed"),
        var counted => TycoonSystem.Count(player, counted),
    };
    public static List<EventTask> ReadyCity(GameDataManager data, PlayerProfile player) =>
        [.. data.Events.City.Where(t => !IsSubmitted(player, t.Id) && CityProgress(player, t) >= t.Amount)];

    /// <summary>[id, progress, amount, state, type, refresh] of the city tasks and the goals of new players.</summary>
    public static IEnumerable<(string Id, long Done, long Amount, int State, int Type, int Refresh)> Rows(GameDataManager data, PlayerProfile player)
    {
        foreach (var task in data.Events.City)
        {
            long done = Math.Min(CityProgress(player, task), task.Amount);
            yield return (task.Id, done, task.Amount, IsSubmitted(player, task.Id) ? 3 : done >= task.Amount ? 2 : 1, TypeCity, 0);
        }
        foreach (var task in data.Events.Goals)
        {
            bool done = task.Objective switch
            {
                "StrongPathAward" => data.Events.Path.FirstOrDefault(s => s.Level == task.Level) is { } slot && (Of(player).Path >> slot.Index & 1) != 0,
                "SignInAward" => (Of(player).Signed >> task.Level & 1) != 0,
                "AdventureManual" => Of(player).Chapters?.Contains(task.Level) == true,
                _ => false,
            };
            yield return (task.Id, done ? task.Amount : 0, task.Amount, done ? 3 : 1, TypeGoals, 0); // the table hands them in by itself
        }
    }

    // --- messages
    public static StateRpc Path(GameDataManager data, PlayerProfile player) => new(PathReply, w => w.Int32(2).VarList(PathOpen(data, player) ? 3 : 1, Of(player).Path, 0L, true));
    public static StateRpc Sign(PlayerProfile player) => new(SignReply, w => w.Int32(2).VarList(Of(player).SignDays, Of(player).Signed, 0L, Of(player).SignDays > 0));
    internal static StateRpc Levels(PlayerProfile player) => new(LevelReply, w => w.Int32(3).Wrappers(Wrapper.Ints(ClaimedLevels(player)), Wrapper.Ints([])));

    /// <summary>Permanent events that Mint has. The official list also names those of other systems; without them their pages would be empty.</summary>
    static readonly (int Id, string Name)[] Listed = [(1002, "StrongPath"), (1003, "NewBieGloals"), (1004, "AbyssCommon"), (1005, "CityGameplay"), (1006, "CollectingFork")];
    /// <summary>
    /// Both tabs of the screen: the permanent pages (source 0) and the limited events that are open (source 1, F-262). The client draws
    /// nothing that is not here, even if it already has the event. The long value is only copied by the client; its meaning is not known.
    /// </summary>
    internal static StateRpc List(IReadOnlyList<(int Id, string Custom, string Type)> limited, long value = 0, (int Id, string Name)[]? pages = null) => new(ActivityReply, w => w.Int32(8).VarList(
        [(pages ?? Listed).Length + limited.Count, .. (pages ?? Listed).SelectMany(e => new object[] { e.Id, "", e.Name, 0L, 0 }), .. limited.SelectMany(e => new object[] { e.Id, e.Custom, e.Type, value, 1 })]));

    /// <summary>Type 0 asks for the list. The others say that the page of a limited event was opened: its news mark does not come back (type 7 seen; 3 and 4 by analogy).</summary>
    static Outcome Opened(GameDataManager data, PlayerProfile player, RpcReader args, DateTimeOffset now)
    {
        int type = args.Int32();
        var events = OpActivitySystem.Offered(data, player, now);
        if (type == 0) return new Outcome(player, "event list", [List([.. events.Where(e => e.State == OpActivitySystem.Running).Select(e => (e.Id, e.Custom, e.Type))])]);
        if (type is not (3 or 4 or 7) || args.VarList() is not [int id, ..] || events.All(e => e.Id != id)) return new Outcome(player, $"event opened, {type}", []);
        var seen = Of(player).Seen ?? [];
        return new Outcome(seen.Contains(id) ? player : player with { Events = Of(player) with { Seen = [.. seen.Where(s => events.Any(e => e.Id == s)), id] } }, $"event {id} opened", []);
    }

    public static StateRpc Property(params (string Name, Action<BitWriter> Value)[] values) =>
        new(AppearanceSystem.PropertiesFn, w => AppearanceSystem.WriteProperties(w.Raw, CharacterSystem.PlayerStateGuid, [], values));

    static (string, Action<BitWriter>) SignProperty(PlayerProfile player) => ("ActSignInRecordData", w =>
    {
        w.WriteInt32(Of(player).SignDays);
        w.WriteInt32(Of(player).Signed);
        w.WriteUInt64(0);
        w.WriteBit(Of(player).SignDays > 0);
    });
    static (string, Action<BitWriter>) ForkProperty(GameDataManager data, PlayerProfile player) => ("ActCollectingForkSaveData", w =>
    {
        foreach (var ids in new[] { data.Events.Forks.Select(f => f.ForkId).Where(id => OwnsFork(player, id)).ToList(), (Of(player).Forks ?? []).ToList() })
        {
            w.WriteUInt16((ushort)ids.Count);
            foreach (string id in ids) RpcWriter.RawName(w, id);
        }
        w.WriteUInt64(0);
        w.WriteBit(true);
    });

    /// <summary>State of every event, as in the official login.</summary>
    public static IReadOnlyList<Outgoing> Login(GameDataManager data, PlayerProfile player, DateTimeOffset now) =>
    [
        Property(("AdventureManualChapterRewardRecord", w => w.WriteInt32(ChapterMask(player))), SignProperty(player), ForkProperty(data, player)),
        Path(data, player),
        .. PassSystem.Login(data, player, now),
    ];

    /// <summary>Changes made elsewhere that an event shows: Forks obtained and the path opening.</summary>
    public static void Follow(GameDataManager data, PlayerProfile before, PlayerProfile after, List<Outgoing> messages)
    {
        if (!ReferenceEquals(before.Forks, after.Forks) && !data.Events.Forks.Where(f => OwnsFork(before, f.ForkId)).SequenceEqual(data.Events.Forks.Where(f => OwnsFork(after, f.ForkId))))
            messages.Add(Property(ForkProperty(data, after)));
        if (PathOpen(data, before) != PathOpen(data, after)) messages.Add(Path(data, after));
    }

    // --- requests
    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, DateTimeOffset now, Random random)
    {
        if (channel != 4) return null;
        switch (function)
        {
            case LevelFn: return ClaimLevels(data, player, args, now, random);
            case WizardFn: return ClaimGuide(data, player, args.Int32(), random);
            case ChapterFn: return ClaimChapter(data, player, args.Int32(), random);
            case ActivityFn:
                return Opened(data, player, args, now);
            case PathFn:
            {
                int type = args.Int32();
                if (type == 0) return new Outcome(player, "hunter's path", [Path(data, player)]);
                if (type != 1 || args.VarList() is not [int index, ..]) return Outcome.Refuse($"hunter's path message {type} is not known");
                if (ReadyPath(data, player).FirstOrDefault(s => s.Index == index) is not { } slot) return Outcome.Refuse($"hunter's path {index} has nothing to claim");
                return Pay(data, player, player with { Events = Of(player) with { Path = Of(player).Path | 1 << index } }, [slot.DropId], $"hunter's path, level {slot.Level}", random,
                    after => [Path(data, after)]);
            }
            case SignFn:
            {
                int type = args.Int32();
                if (type == 0) return new Outcome(player, "sign-in", [Sign(player)]);
                var values = args.VarList();
                int day = type != 1 ? -1 : data.Events.SignIn.FindIndex(d => values.OfType<string>().Any(v => Same(v, d.Row)));
                if (day < 0 || !ReadySign(data, player).Contains(day)) return Outcome.Refuse($"sign-in {type} [{string.Join(",", values)}] has nothing to claim");
                return Pay(data, player, player with { Events = Of(player) with { Signed = Of(player).Signed | 1 << day } }, [data.Events.SignIn[day].DropId], $"sign-in day {day + 1}", random,
                    after => [Property(SignProperty(after)), Sign(after)]);
            }
            case ForkFn:
            {
                int type = args.Int32();
                if (type == 0) return new Outcome(player, "collected Forks", [Property(ForkProperty(data, player))]);
                var values = args.VarList();
                if (type != 1 || ReadyForks(data, player).FirstOrDefault(f => values.OfType<string>().Any(v => Same(v, f.ForkId) || Same(v, f.Row))) is not { } fork)
                    return Outcome.Refuse($"collected Forks {type} [{string.Join(",", values)}] has nothing to claim");
                return Pay(data, player, player with { Events = Of(player) with { Forks = [.. Of(player).Forks ?? [], fork.ForkId] } }, [fork.DropId], $"collected Fork {fork.ForkId}", random,
                    after => [Property(ForkProperty(data, after))]);
            }
            case CityFn:
            {
                // Message 0: the name of one task, or how many and their names (HTGame.exe RVA 0x9404F20 and 0x9405040).
                int type = args.Int32();
                var asked = args.VarList().OfType<string>().ToList();
                var ready = type != 0 ? [] : ReadyCity(data, player).Where(t => asked.Any(a => Same(a, t.Id))).ToList();
                if (ready.Count == 0) return Outcome.Refuse($"city tasks {type} [{string.Join(",", asked)}] have nothing to claim");
                return Pay(data, player, player with { Events = Of(player) with { Submitted = [.. Of(player).Submitted ?? [], .. ready.Select(t => t.Id)] } },
                    [.. ready.Select(t => t.DropId)], $"city tasks {string.Join(", ", ready.Select(t => t.Id))}", random, _ => []);
            }
            default: return PassSystem.Handle(data, player, function, args, now);
        }
    }

    static Outcome ClaimLevels(GameDataManager data, PlayerProfile player, RpcReader args, DateTimeOffset now, Random random)
    {
        int type = args.Int32();
        if (type is AppraisalSystem.Decrease or AppraisalSystem.Restore or AppraisalSystem.AskTime) return AppraisalSystem.Handle(data, player, type, now);
        if (type is not (2 or 3)) return Outcome.Refuse($"account level message {type} is not known");
        var ready = ReadyLevels(data, player);
        if (type == 2)
        {
            if (!args.Bool()) throw new InvalidDataException("The claim has no level.");
            int level = CombatSystem.ReadWrappers(args.Raw, args.Raw.Position + args.Left).Where(v => v.Data.Length == 4).Select(v => BitConverter.ToInt32(v.Data)).FirstOrDefault();
            ready = [.. ready.Where(l => l == level)];
        }
        if (ready.Count == 0) return Outcome.Refuse("no account level to claim");
        return Pay(data, player, player with { Events = Of(player) with { Levels = [.. ClaimedLevels(player).Concat(ready).Order()], FirstLevel = Of(player).FirstLevel || ready.Contains(1) } },
            [.. ready.Select(l => data.RoleLevels[l].AwardDropId)], $"rewards of account levels {string.Join(", ", ready)}", random, after => [Levels(after)]);
    }

    static Outcome ClaimGuide(GameDataManager data, PlayerProfile player, int chapter, Random random)
    {
        var ready = ReadyGuide(data, player, chapter);
        return ready.Count == 0 ? Outcome.Refuse($"guide chapter {chapter} has nothing to claim")
            : Pay(data, player, player with { Events = Of(player) with { Submitted = [.. Of(player).Submitted ?? [], .. ready.Select(t => t.Id)] } },
                [.. ready.Select(t => t.DropId)], $"guide tasks {string.Join(", ", ready.Select(t => t.Id))}", random, _ => []);
    }

    static Outcome ClaimChapter(GameDataManager data, PlayerProfile player, int chapter, Random random) =>
        !ChapterReady(data, player, chapter) ? Outcome.Refuse($"guide chapter {chapter} is not finished")
            : Pay(data, player, player with { Events = Of(player) with { Chapters = [.. Of(player).Chapters ?? [], chapter] } }, [$"drop_adventure_chapter{chapter}_reward"],
                $"guide chapter {chapter}", random, after => [new StateRpc(ChapterReply, w => w.Int32(ChapterMask(after)).Int32(chapter))]);

    /// <summary>Gives the contents of some drops with the claim already noted. An unknown prize refuses the claim, so it is not lost.</summary>
    internal static Outcome Pay(GameDataManager data, PlayerProfile player, PlayerProfile noted, IReadOnlyList<string> drops, string what, Random random, Func<PlayerProfile, IEnumerable<Outgoing>> state)
    {
        var rewards = new List<RewardSystem.Reward>();
        foreach (string drop in drops)
        {
            if (RewardSystem.Resolve(data, drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } content) return Outcome.Refuse($"{what}: unknown content {drop}");
            rewards.AddRange(content);
        }
        rewards = [.. rewards.GroupBy(r => r.ItemId, StringComparer.OrdinalIgnoreCase).Select(g => new RewardSystem.Reward(g.Key, g.Sum(r => r.Amount)))];
        return Give(data, player, noted, rewards, what, state);
    }

    internal static Outcome Give(GameDataManager data, PlayerProfile player, PlayerProfile noted, IReadOnlyList<RewardSystem.Reward> rewards, string what, Func<PlayerProfile, IEnumerable<Outgoing>> state)
    {
        var after = RewardSystem.Apply(data, noted, rewards);
        var messages = new List<Outgoing> { ProgressionSystem.Popup(rewards) };
        ExplorationSystem.AddRoleExp(data, messages, player, after);
        ProgressionSystem.AddStacks(messages, player, after, Reason);
        messages.AddRange(state(after));
        return new Outcome(after, what, messages);
    }
}
