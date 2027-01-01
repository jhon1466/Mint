using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// City tycoon (F-237). Fons earned count twice for the level (factor 1.0 of DT_TycoonFactor plus one) and once for the ranking,
/// as in the captures of 27/12. A level asks for a total of fons and for its tasks; it opens menus and starts quests.
/// There are two plans, tycoon and Pukaland: what is earned goes to the one in use, and what a full plan cannot take goes to the
/// other (F-341, read in the client, which carries the server's own code for it).
/// </summary>
internal static class TycoonSystem
{
    public const int RequestFn = 550, ReplyFn = 200;
    const int LevelUpRequest = 120, AwardRequest = 121, ChangeRequest = 122, DonateRequest = 123, BuyRequest = 124, TrainRequest = 125;
    const int LevelUpReply = 130, FonsReply = 131, RankReply = 132, AwardReply = 133, DonateReply = 134, BuyReply = 135, TrainReply = 136;
    const int BuyPath = 0xe0, DonatePath = 0x835, TrainPath = 0x839, TypeTycoon = 4;
    public const int Main = 0, Pukaland = 1;
    /// <summary>Box that the donation screen sells, and the one that only the tycoon plan takes (TycoonDataAsset).</summary>
    public const string Box = "NewTycoon_Donation_01", TycoonBox = "NewTycoon_Donation_02";
    const string Coin = "fons", Menu = "CityTycoon", TotalKey = "newfons", TaskKey = "task:";

    public static PlayerTycoon Of(PlayerProfile player) => EventSystem.Of(player).Tycoon ??
        new PlayerTycoon(Total: 2 * (player.Obtained?.GetValueOrDefault(Coin) ?? 0), Rank: player.Obtained?.GetValueOrDefault(Coin) ?? 0); // what an older account earned before
    public static int Level(PlayerProfile player, int type = Main) => type == Pukaland ? Of(player).PukalandLevel : Of(player).Level;
    static long Total(PlayerTycoon tycoon, int type) => type == Pukaland ? tycoon.PukalandTotal : tycoon.Total;
    /// <summary>One plus UpgradeRate of TycoonDataAsset: 1 for the tycoon plan and 0 for Pukaland.</summary>
    public static int Rate(int type) => type == Main ? 2 : 1;
    /// <summary>Whether a plan can be used: Pukaland comes with level 16 of the other.</summary>
    static bool Open(GameDataManager data, PlayerProfile player, int type) => Open(player) && (type == Main || type == Pukaland && Rights(data, player).Contains("TycoonPukaland"));
    static bool Open(PlayerProfile player) => !player.Sandbox && QuestSystem.IsDone(player, "B110004");
    public static long Count(PlayerProfile player, string key) => Of(player).Counts?.GetValueOrDefault(key) ?? 0;
    static PlayerProfile With(PlayerProfile player, PlayerTycoon tycoon) => player with { Events = EventSystem.Of(player) with { Tycoon = tycoon } };

    /// <summary>Notes something done in another system (a purchase, a race...) that the tasks count.</summary>
    public static PlayerProfile Add(PlayerProfile player, string key, long amount = 1)
    {
        var tycoon = Of(player);
        return With(player, tycoon with { Counts = new Dictionary<string, long>(tycoon.Counts ?? new Dictionary<string, long>()) { [key] = Count(player, key) + amount } });
    }

    public static IReadOnlyList<string> Rights(GameDataManager data, PlayerProfile player) =>
        [.. data.Tycoon.Levels.Values.Where(l => l.Level <= Level(player)).Concat(data.Tycoon.Pukaland.Values.Where(l => l.Level <= Level(player, Pukaland))).SelectMany(l => l.Rights).Distinct()];

    /// <summary>Attribute pack that the training gives to the team.</summary>
    public static IEnumerable<string> Attributes(GameDataManager data, PlayerProfile? player) =>
        player is not null && data.Tycoon.Training.TryGetValue(Of(player).Training, out var level) && level.Attribute.Length > 0 ? [level.Attribute] : [];

    public static (string, Action<BitWriter>)[] Properties(GameDataManager data, PlayerProfile player) =>
    [
        ("TycoonLevel", w => w.WriteInt32(Level(player))),
        ("PukalandLevel", w => w.WriteInt32(Level(player, Pukaland))),
        ("PukalandTrainingLevel", w => w.WriteInt32(Of(player).Training)),
        ("TycoonType", w => w.WriteByte((byte)Of(player).Type)),
        ("TycoonRightArray", w =>
        {
            var rights = Rights(data, player);
            w.WriteUInt16((ushort)rights.Count);
            foreach (string right in rights) RpcWriter.RawName(w, right);
        }),
    ];

    public static StateRpc Fons(PlayerProfile player) => OpActivitySystem.HottaMessage(ReplyFn, FonsReply,
        [Wrapper.Int64(Of(player).Total), Wrapper.Int64(Of(player).PukalandTotal), Wrapper.Int64(Of(player).Rank)]);

    /// <summary>
    /// Adds progress to a plan. A full one takes no more, and what goes over its last level passes to the other at the rate of each;
    /// the other is then the one in use, if it is open.
    /// </summary>
    static PlayerTycoon Earn(GameDataManager data, PlayerProfile player, PlayerTycoon tycoon, int type, long fons)
    {
        long max = data.Tycoon.MaxFons(type), total = Total(tycoon, type);
        static PlayerTycoon Set(PlayerTycoon t, int plan, long value) => plan == Pukaland ? t with { PukalandTotal = value } : t with { Total = value };
        if (total < max) total += fons * Rate(type);
        int other = 1 - type;
        if (total < max || Total(tycoon, other) >= data.Tycoon.MaxFons(other)) return Set(tycoon, type, Math.Max(Total(tycoon, type), Math.Min(total, max)));
        tycoon = Set(tycoon, type, max);
        if (total > max) tycoon = Set(tycoon, other, Total(tycoon, other) + (long)Math.Round((double)(total - max) / Rate(type) * Rate(other)));
        return tycoon.Type == type && Open(data, player, other) ? tycoon with { Type = other } : tycoon;
    }

    static long Done(GameDataManager data, PlayerProfile player, TycoonTask task) => task.Objective switch
    {
        "SubQuest" => task.Quests.Count > 0 && task.Quests.All(q => QuestSystem.IsDone(player, q)) ? 1 : 0,
        "ItemInBag" when task.VehicleKeys.Count > 0 => VehicleSystem.Owned(data, player).Count(v => task.VehicleKeys.Contains(data.Tycoon.VehicleKinds.GetValueOrDefault(v) ?? "")),
        "ItemInBag" when task.OnlyNew => Math.Max(Count(player, TaskKey + task.Id), task.Target.Equals(Coin, StringComparison.OrdinalIgnoreCase) && !task.Spent ? Count(player, TotalKey) : 0),
        "CloneCompleted" => Count(player, CloneSystem.Wins + task.Dungeon),
        "ItemInBag" => (player.Items ?? []).Where(i => i.ItemId.Equals(task.Target, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount),
        "AdventureManual" => EventSystem.Of(player).Chapters?.Contains(task.Chapter) == true ? 1 : 0,
        "MapExploreValue" => ExplorationProgress.Areas(player, data).FirstOrDefault(a => a.Area == task.Area).Value,
        "BuyRealEstate" or "PurchasedRealEstateCount" => HomeSystem.Of(player).Houses.Count,
        "FurnitureComfort" => HomeSystem.Of(player).Comfort,
        "FurnitureCollect" => HomeSystem.CollectionLevel(data, player),
        "StoreManagerLevel" => StoreSystem.Of(player).Brands.Count == 0 ? 0 : StoreSystem.Level(data, player),
        "BoughtVehicleCount" => VehicleSystem.Owned(data, player).Count,
        _ => Count(player, task.Objective),
    };

    /// <summary>[id, progress, amount, state 1 open / 2 done / 3 handed in, type, refresh] of every level task.</summary>
    public static IEnumerable<(string Id, long Done, long Amount, int State, int Type, int Refresh)> Rows(GameDataManager data, PlayerProfile player)
    {
        foreach (int plan in new[] { Main, Pukaland })
        foreach (var level in data.Tycoon.Plan(plan).Values)
            foreach (var task in level.Tasks.Select(id => data.Tycoon.Tasks.GetValueOrDefault(id)).OfType<TycoonTask>())
            {
                bool past = level.Level <= Level(player, plan);
                long done = past ? task.Amount : Math.Clamp(Done(data, player, task), 0, task.Amount);
                yield return (task.Id, done, task.Amount, past ? 3 : done >= task.Amount ? 2 : 1, TypeTycoon, 0);
            }
    }

    public static bool CanLevelUp(GameDataManager data, PlayerProfile player, int type = Main) => Open(data, player, type) && Missing(data, player, type) is null;

    /// <summary>What the next level still asks for, or null.</summary>
    static string? Missing(GameDataManager data, PlayerProfile player, int type)
    {
        if (!data.Tycoon.Plan(type).TryGetValue(Level(player, type) + 1, out var next)) return "it is the last level";
        if (Total(Of(player), type) < next.Fons) return $"{Total(Of(player), type)} of {next.Fons} fons";
        return next.Tasks.Select(id => data.Tycoon.Tasks.GetValueOrDefault(id)).FirstOrDefault(t => t is null || Done(data, player, t) < t.Amount) is { } task ? $"task {task.Id}" : null;
    }

    /// <summary>Fons earned by any means, and quests that wait for a level.</summary>
    public static PlayerProfile Track(GameDataManager data, PlayerProfile before, PlayerProfile after, List<Outgoing> messages, Random random)
    {
        static long Money(PlayerProfile p) => Held(p, Coin);
        after = CountTasks(data, before, after);
        if (Money(after) - Money(before) is > 0 and var gain)
        {
            var tycoon = EventSystem.Of(after).Tycoon ?? Of(before);
            int plan = tycoon.Type;
            after = With(after, Earn(data, after, tycoon, plan, gain) with { Rank = tycoon.Rank + gain });
            if (Level(after) >= 6) after = Add(after, TotalKey, gain); // task of level 7: fons earned from then on
            messages.Add(Fons(after));
            if (Of(after).Type != plan) messages.Add(EventSystem.Property(Properties(data, after)));
            after = Reach(data, after, DateTimeOffset.UtcNow, messages);
        }
        after = HomeSystem.Track(data, before, after, messages);
        long points = Count(after, "CommonStaminaUsed"), spent = points - Count(before, "CommonStaminaUsed");
        foreach (var (type, amount, add) in spent > 0 ? new[] { ("COMMON_STAMINA_USED", spent, true), ("COMMON_STAMINA_TOTAL_USED", points, false) } : [])
            if (QuestSystem.Report(data, after, type, (int)Math.Min(int.MaxValue, amount), random, add: add) is { Player: { } counted } used)
            {
                after = counted;
                messages.AddRange(used.Messages);
            }
        if (QuestSystem.Report(data, after, "TYCOON_LEVEL", Level(after), random, add: false) is { Player: { } reported } step)
        {
            after = reported;
            messages.AddRange(step.Messages);
        }
        return after;
    }

    static long Held(PlayerProfile player, string item) => (player.Items ?? []).Where(i => i.ItemId.Equals(item, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);

    /// <summary>Tasks that count what is obtained or spent only since their level is the next one.</summary>
    static PlayerProfile CountTasks(GameDataManager data, PlayerProfile before, PlayerProfile after)
    {
        foreach (int type in new[] { Main, Pukaland })
        {
            if (!Open(data, before, type) || !data.Tycoon.Plan(type).TryGetValue(Level(before, type) + 1, out var next)) continue;
            foreach (var task in next.Tasks.Select(id => data.Tycoon.Tasks.GetValueOrDefault(id)).OfType<TycoonTask>().Where(t => t is { Objective: "ItemInBag", OnlyNew: true, VehicleKeys.Count: 0 }))
            {
                long change = Held(after, task.Target) - Held(before, task.Target);
                if (task.Spent) change = -change;
                if (change > 0) after = Add(after, TaskKey + task.Id, change);
            }
        }
        return after;
    }

    // --- ranking: 123 rivals of the tables, whose money of each day is known
    static (string Id, int Day, DateTimeOffset End)? Period(GameDataManager data, DateTimeOffset now) =>
        data.Tycoon.Periods.Where(p => p.Start <= now && now < p.End).Select(p => ((string, int, DateTimeOffset)?)(p.Id, (int)(now - p.Start).TotalDays, p.End)).FirstOrDefault();

    public static int Position(GameDataManager data, PlayerProfile player, DateTimeOffset now) =>
        Period(data, now) is { } period && data.Tycoon.Rivals.GetValueOrDefault(period.Id) is { Length: > 0 } days
            ? 1 + days[Math.Clamp(period.Day, 1, days.Length) - 1].Count(f => f > Of(player).Rank) : int.MaxValue;

    public static StateRpc? Ranking(GameDataManager data, PlayerProfile player, DateTimeOffset now) => Period(data, now) is not { } period ? null :
        OpActivitySystem.HottaMessage(ReplyFn, RankReply, [Wrapper.Int64(Of(player).Rank), Wrapper.Name(period.Id), Wrapper.Int32(period.Day), Wrapper.Date(period.End.LocalDateTime.Ticks)]);
    static StateRpc AwardList(PlayerProfile player) => OpActivitySystem.HottaMessage(ReplyFn, AwardReply, [Wrapper.RankAwards([.. (Of(player).Awards ?? new Dictionary<string, bool>()).Select(a => (a.Key, a.Value))])]);

    /// <summary>Notes the award of the position reached. It is claimed apart.</summary>
    static PlayerProfile Reach(GameDataManager data, PlayerProfile player, DateTimeOffset now, List<Outgoing> messages)
    {
        if (!Open(player) || !Rights(data, player).Contains("TycoonRank") || Period(data, now) is not { } period) return player;
        int position = Position(data, player, now);
        var awards = Of(player).Awards ?? new Dictionary<string, bool>();
        if (data.Tycoon.Awards.FirstOrDefault(a => a.Period == period.Id && a.From <= position && position <= a.To) is not { } award || awards.ContainsKey(award.Id)) return player;
        player = With(player, Of(player) with { Awards = new Dictionary<string, bool>(awards) { [award.Id] = false } });
        messages.Add(AwardList(player));
        return player;
    }
    public static bool HasAward(PlayerProfile player) => Of(player).Awards?.Values.Any(claimed => !claimed) == true;

    /// <summary>What the client needs when it enters.</summary>
    public static IEnumerable<Outgoing> Login(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        yield return Fons(player);
        if (Ranking(data, player, now) is { } ranking) yield return ranking;
        if (Of(player).Awards is { Count: > 0 }) yield return AwardList(player);
    }

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Random random)
    {
        if (channel != 4 || function != RequestFn) return null;
        var (type, values) = args.HottaMessage();
        if (!Open(player)) return Outcome.Refuse("the tycoon menu is locked");
        int plan = values.Count > 0 ? (int)values[0].Number : Main;
        return type switch
        {
            LevelUpRequest => LevelUp(data, player, plan, random),
            AwardRequest => Claim(data, player, values, random),
            ChangeRequest when values.Count == 1 => Change(data, player, plan),
            DonateRequest when values.Count == 3 => Donate(data, player, plan, values[1].Word, values[2].Number),
            BuyRequest when values.Count == 2 => Buy(data, player, plan, values[1].Number),
            TrainRequest => Train(data, player),
            _ => Outcome.Refuse($"tycoon message {type} with {values.Count} values is not known"),
        };
    }

    static Outcome LevelUp(GameDataManager data, PlayerProfile player, int plan, Random random)
    {
        if (!Open(data, player, plan)) return Outcome.Refuse($"tycoon plan {plan} is locked");
        if (Missing(data, player, plan) is { } why) return Outcome.Refuse($"tycoon plan {plan}, level {Level(player, plan) + 1}: {why}");
        var next = data.Tycoon.Plan(plan)[Level(player, plan) + 1];
        if (RewardSystem.Resolve(data, next.DropId, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } rewards)
            return Outcome.Refuse($"tycoon plan {plan}, level {next.Level}: unknown content {next.DropId}");
        var noted = With(player, plan == Pukaland ? Of(player) with { PukalandLevel = next.Level } : Of(player) with { Level = next.Level });
        return EventSystem.Give(data, player, noted, rewards, $"tycoon plan {plan}, level {next.Level}", after =>
        [
            OpActivitySystem.HottaMessage(ReplyFn, LevelUpReply, [Wrapper.Enum(plan), Wrapper.Int32(next.Level), Wrapper.Names(next.Rights), Wrapper.Names([]), Wrapper.Name(next.Special.Length > 0 ? next.Special : "None")]),
            EventSystem.Property(Properties(data, after)),
        ]) is { Player: { } leveled } outcome ? StartQuests(data, outcome, leveled, next) : Outcome.Refuse("tycoon level not given");
    }

    static Outcome Change(GameDataManager data, PlayerProfile player, int plan)
    {
        if (!Open(data, player, plan)) return Outcome.Refuse($"tycoon plan {plan} is locked");
        if (plan == Of(player).Type) return Outcome.Refuse($"tycoon plan {plan} is already in use");
        if (Total(Of(player), plan) >= data.Tycoon.MaxFons(plan)) return Outcome.Refuse($"tycoon plan {plan} is full");
        var after = With(player, Of(player) with { Type = plan });
        return new Outcome(after, $"tycoon plan {plan} in use", [EventSystem.Property(Properties(data, after))]);
    }

    /// <summary>Boxes that still add something to a plan; the screen offers no more.</summary>
    static long Useful(GameDataManager data, PlayerProfile player, int plan, long fons) =>
        Math.Max(0, (long)Math.Ceiling((data.Tycoon.MaxFons(plan) - Total(Of(player), plan)) / (double)(fons * Rate(plan))));

    static Outcome Donate(GameDataManager data, PlayerProfile player, int plan, string item, long count)
    {
        if (!Open(data, player, plan)) return Outcome.Refuse($"tycoon plan {plan} is locked");
        bool takes = item.Equals(Box, StringComparison.OrdinalIgnoreCase) || plan == Main && item.Equals(TycoonBox, StringComparison.OrdinalIgnoreCase);
        if (!takes || !data.Tycoon.Gifts.TryGetValue(item, out var gift) || gift.Fons <= 0) return Outcome.Refuse($"tycoon plan {plan} does not take {item}");
        if (count <= 0 || count > Useful(data, player, plan, gift.Fons)) return Outcome.Refuse($"{count} {item} are more than plan {plan} can take");
        if (RewardSystem.Spend(player, [new(item, count)]) is not { } paid) return Outcome.Refuse($"{count} {item}: {Held(player, item)} in the bag");
        int used = Of(player).Type;
        var after = With(paid, Earn(data, paid, Of(player), plan, count * gift.Fons));
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, DonatePath);
        messages.Add(OpActivitySystem.HottaMessage(ReplyFn, DonateReply, [Wrapper.Enum(plan), Wrapper.Int64(Of(after).PukalandTotal), Wrapper.Int64(Of(after).Total), Wrapper.Int64(count * gift.Fons * Rate(plan))]));
        if (Of(after).Type != used) messages.Add(EventSystem.Property(Properties(data, after)));
        return new Outcome(after, $"{count} x {item} donated to plan {plan}", messages);
    }

    static Outcome Buy(GameDataManager data, PlayerProfile player, int plan, long count)
    {
        if (!Open(data, player, plan)) return Outcome.Refuse($"tycoon plan {plan} is locked");
        if (!data.Tycoon.Gifts.TryGetValue(Box, out var gift) || gift.Price <= 0 || count <= 0 || count > Useful(data, player, plan, gift.Fons)) return Outcome.Refuse($"{count} boxes cannot be bought for plan {plan}");
        if (RewardSystem.Spend(player, [new(Coin, count * gift.Price)]) is not { } paid) return Outcome.Refuse($"{count} boxes: {Held(player, Coin)} fons");
        var after = RewardSystem.Apply(data, paid, [new(Box, count)]);
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, BuyPath);
        messages.Add(OpActivitySystem.HottaMessage(ReplyFn, BuyReply, [Wrapper.Enum(plan), Wrapper.Int32((int)count)]));
        return new Outcome(after, $"{count} boxes bought", messages);
    }

    static Outcome Train(GameDataManager data, PlayerProfile player)
    {
        int level = Of(player).Training + 1;
        if (!Open(data, player, Pukaland) || !data.Tycoon.Training.TryGetValue(level, out var next)) return Outcome.Refuse($"Pukaland training {level} does not exist or is locked");
        if (Level(player, Pukaland) < next.PukalandLevel) return Outcome.Refuse($"Pukaland training {level} needs level {next.PukalandLevel}");
        if (RewardSystem.Spend(player, [new(Coin, next.Fons)]) is not { } paid) return Outcome.Refuse($"Pukaland training {level}: {Held(player, Coin)} of {next.Fons} fons");
        var after = With(paid, Of(paid) with { Training = level });
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, TrainPath);
        messages.Add(OpActivitySystem.HottaMessage(ReplyFn, TrainReply, [Wrapper.Int32(level)]));
        return new Outcome(after, $"Pukaland training {level}", messages, next.Attribute);
    }

    /// <summary>One award by name, or all of them (the request then carries a yes).</summary>
    static Outcome Claim(GameDataManager data, PlayerProfile player, List<Wrapper> values, Random random)
    {
        string one = values is [{ } value] ? value.Typed : "";
        var ready = (Of(player).Awards ?? new Dictionary<string, bool>()).Where(a => !a.Value && (one.Length == 0 || a.Key.Equals(one, StringComparison.OrdinalIgnoreCase))).Select(a => a.Key).ToList();
        if (ready.Count == 0) return Outcome.Refuse($"tycoon ranking: no award {one} to claim");
        var rewards = ready.Select(id => data.Tycoon.Awards.First(a => a.Id == id)).SelectMany(a => RewardSystem.Resolve(data, a.DropId, player.RoleLevel, AppraisalSystem.Current(data, player), random) ?? []).ToList();
        if (rewards.Count == 0) return Outcome.Refuse("tycoon ranking: unknown award");
        var awards = new Dictionary<string, bool>(Of(player).Awards!);
        foreach (string id in ready) awards[id] = true;
        return EventSystem.Give(data, player, With(player, Of(player) with { Awards = awards }), rewards, $"tycoon ranking: {string.Join(", ", ready)}", after => [AwardList(after)]);
    }

    static Outcome StartQuests(GameDataManager data, Outcome outcome, PlayerProfile player, TycoonLevel level)
    {
        var messages = outcome.Messages.ToList();
        foreach (string id in level.Quests) player = QuestSystem.StartNow(data, player, id, messages);
        return outcome with { Player = player, Messages = messages };
    }
}
