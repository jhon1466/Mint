using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Deliveries (F-241). The requests are named by ETakeOrdersRPCMessageType of the game. The replies carry no data: any of them only makes
/// the client redraw what the properties of the player say. The steps are three quests: load the van, drive to the place, hand over.
/// </summary>
internal static class OrderSystem
{
    public const int RequestFn = 873, ReplyFn = 466, BoardedFn = 168;
    const int PointInfo = 0, Award = 2, Restore = 4, SetSatisfaction = 5, NotifyAwardUp = 6, AddSatisfaction = 7, Emergency = 8, RestoreTarget = 11,
        Login = 13, PreExecuting = 14, OffVehicle = 15, Cancel = 16, AutoDelivery = 17;
    const int PointInfoReply = 19, AwardReply = 21, RestoreReply = 22, CancelReply = 28, Reason = 101;
    const string Counter = "TakeOrders";
    /// <summary>Distance to the place at which the cargo counts as arrived. The game does not say it: this one is Mint's.</summary>
    const double ArrivalRadius = 3000;
    /// <summary>At most 10 for one answer and 20 in all (DA_TakeOrdersDataAsset).</summary>
    const int OneAnswer = 10, AllAnswers = 20;

    internal enum Phase { None, Loading, Driving, Settling }

    /// <summary>The delivery in progress: it lasts as long as the connection.</summary>
    internal sealed record Job(Phase Phase = Phase.None, string Point = "None", DateTimeOffset Since = default, double Used = 0, double Damage = 0, int Talk = 0);

    static PlayerOrders Of(PlayerProfile player) => EventSystem.Of(player).Orders ?? PlayerOrders.Empty;
    static PlayerProfile With(PlayerProfile player, PlayerOrders orders) => player with { Events = EventSystem.Of(player) with { Orders = orders } };
    static PlayerOrderPoint? PointOf(PlayerProfile player, string id) => Of(player).Points.FirstOrDefault(p => p.Point.Equals(id, StringComparison.OrdinalIgnoreCase));

    static T Weighted<T>(IReadOnlyList<T> options, Func<T, int> weight, Random random)
    {
        int roll = random.Next(Math.Max(1, options.Sum(weight)));
        foreach (var option in options)
            if ((roll -= weight(option)) < 0) return option;
        return options[^1];
    }

    /// <summary>New places every day: the fixed ones, the rest by weight, and the special cargo one day out of five.</summary>
    public static PlayerProfile Refresh(GameDataManager data, PlayerProfile player, DateTimeOffset now, Random random)
    {
        long day = ShopSystem.PeriodStart("Daily", now);
        if (data.Orders.Points.Count == 0 || (Of(player).Day == day && Of(player).Points.Count > 0)) return player;
        var free = data.Orders.Points.Values.Where(p => !p.Special && p.Orders.Count > 0).ToList();
        var chosen = free.Where(p => data.Orders.Fixed.Contains(p.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        while (chosen.Count < data.Orders.PointCount && free.Except(chosen).ToList() is { Count: > 0 } rest) chosen.Add(Weighted(rest, p => p.Weight, random));
        if (day / 86400 % data.Orders.SpecialDays == 0) chosen.AddRange(data.Orders.Points.Values.Where(p => p.Special && p.Orders.Count > 0).Take(1));
        var points = chosen.Select(p => Weighted(p.Orders, o => o.Weight, random) is var o ? new PlayerOrderPoint(p.Id, o.Order, o.Journey, false, p.Special) : null!).ToList();
        return With(Forget(data, player, Of(player).Points), new PlayerOrders(points, day, Of(player).Finished));
    }

    static IEnumerable<string> Chain(GameDataManager data, string quest)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (string? id = quest; id is not null && seen.Add(id) && data.World.Quests.TryGetValue(id, out var info); id = info.Next.FirstOrDefault()) yield return info.Id;
    }

    /// <summary>The quests of a delivery can be done again: they are not kept as completed.</summary>
    static PlayerProfile Forget(GameDataManager data, PlayerProfile player, IEnumerable<PlayerOrderPoint> points)
    {
        var ids = points.SelectMany(p => data.Orders.Orders.TryGetValue(p.Order, out var o) ? Chain(data, o.Quest) : []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return player with
        {
            Quests = player.Quests?.Where(q => !ids.Contains(q.QuestId)).ToList(),
            CompletedQuests = player.CompletedQuests?.Where(q => !ids.Contains(q)).ToList(),
            TrackedQuest = player.TrackedQuest is { } t && ids.Contains(t) ? null : player.TrackedQuest,
        };
    }

    static int Durability(GameDataManager data, DeliveryOrder order, int journey, Job job) =>
        data.Orders.Durability.TryGetValue((order.Goods, journey), out var rule) ? (int)Math.Max(0, rule.Full - job.Damage) : 0;

    internal static int Satisfaction(GameDataManager data, DeliveryOrder order, int journey, Job job) =>
        (data.Orders.Durability.TryGetValue((order.Goods, journey), out var goods) ? goods.Of(Math.Max(0, goods.Full - job.Damage)) : 0) +
        (data.Orders.Time.TryGetValue((order.Goods, journey), out var time) ? time.Of(Math.Max(0, time.Full - job.Used)) : 0) + job.Talk;

    /// <summary>All the state of the deliveries, with the layout of the official login (F-240).</summary>
    public static (string, Action<BitWriter>)[] Properties(GameDataManager data, PlayerProfile player, Job job)
    {
        var state = Of(player);
        return
        [
            ("TakeOrdersSaveData", w =>
            {
                w.WriteUInt16((ushort)state.Points.Count);
                foreach (var p in state.Points)
                {
                    RpcWriter.RawName(w, p.Point);
                    RpcWriter.RawName(w, p.Order);
                    w.WriteBits((uint)p.Journey, 2);
                    w.WriteBit(p.Done);
                    w.WriteBit(p.Special);
                    w.WriteBit(false);
                }
                bool settling = job.Phase == Phase.Settling && PointOf(player, job.Point) is not null;
                w.WriteUInt16((ushort)(settling ? 1 : 0));
                if (settling)
                {
                    var point = PointOf(player, job.Point)!;
                    RpcWriter.RawName(w, point.Order);
                    w.WriteInt32(Durability(data, data.Orders.Orders[point.Order], point.Journey, job));
                    w.WriteUInt32(BitConverter.SingleToUInt32Bits((float)job.Used));
                    w.WriteBit(true);
                }
                w.WriteBit(true);
                w.WriteInt32(0);
                w.WriteUInt64((ulong)DateTimeOffset.FromUnixTimeSeconds(state.Day).UtcTicks);
                w.WriteInt32(state.Finished);
            }),
            ("ExecutingPointID", w => RpcWriter.RawName(w, job.Phase is Phase.Driving or Phase.Settling ? job.Point : "None")),
            ("bIsExecutingPointEnd", w => w.WriteBit(job.Phase == Phase.Settling)),
            ("PreExecutingPointID", w => RpcWriter.RawName(w, job.Phase == Phase.Loading ? job.Point : "None")),
            ("TakeOrdersOrderState", w => w.WriteBits((uint)job.Phase, 8)), // padded to a byte: the width of the enum does not matter
        ];
    }

    static StateRpc Reply(int type) => new(ReplyFn, w => w.Int32(type).VarList());

    static (Job, Outcome) Show(GameDataManager data, PlayerProfile player, Job job, string what, int reply, IEnumerable<Outgoing>? before = null) =>
        (job, new Outcome(player, what, [.. before ?? [], EventSystem.Property(Properties(data, player, job)), Reply(reply)]));

    /// <summary>Completes the quest of this step; the next one starts by itself.</summary>
    static PlayerProfile Step(GameDataManager data, PlayerProfile player, DeliveryOrder order, int step, List<Outgoing> messages, Random random)
    {
        if (Chain(data, order.Quest).ElementAtOrDefault(step) is not { } quest || player.Quests?.Any(q => q.QuestId.Equals(quest, StringComparison.OrdinalIgnoreCase)) != true) return player;
        var done = QuestSystem.Skip(data, player, quest, random);
        messages.AddRange(done.Messages);
        return done.Player ?? player;
    }

    /// <returns>Null if the request is not of the deliveries.</returns>
    public static (Job Job, Outcome Outcome)? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Job job, DateTimeOffset now, Random random)
    {
        if (channel == 3 && function == BoardedFn)
        {
            args.Raw.ReadBits(2); // EGetOnPattern
            return Boarded(data, player, args.Name(), job, now, random);
        }
        if (channel != 4 || function != RequestFn) return null;
        int type = args.Int32();
        var values = args.VarList();
        (Job, Outcome) Refuse(string why) => (job, Outcome.Refuse(why));
        int Number() => values.Count > 0 ? Convert.ToInt32(values[0], System.Globalization.CultureInfo.InvariantCulture) : 0;
        string Text() => values.OfType<string>().FirstOrDefault() ?? "None";
        player = Refresh(data, player, now, random);
        switch (type)
        {
            case PointInfo or Login or NotifyAwardUp: return Show(data, player, job, "delivery places", PointInfoReply);
            case PreExecuting:
                if (job.Phase is Phase.Driving or Phase.Settling) return Refuse("a delivery is already in progress");
                if (PointOf(player, Text()) is not { Done: false } point) return Refuse($"no delivery at {Text()}");
                return Show(data, player, new Job(Phase.Loading, point.Point), $"delivery {point.Order} at {point.Point}", PointInfoReply);
            case SetSatisfaction or AddSatisfaction:
                if (job.Phase == Phase.None) return Refuse("no delivery in progress");
                int more = Math.Clamp(Number(), 0, OneAnswer);
                return Show(data, player, job with { Talk = Math.Min(AllAnswers, type == SetSatisfaction ? more : job.Talk + more) }, "delivery: talk", PointInfoReply);
            case Restore:
                if (job.Phase is Phase.None or Phase.Settling || PointOf(player, job.Point) is not { } again) return Refuse("no delivery to repeat");
                var cleared = Forget(data, player, [again]);
                var messages = new List<Outgoing>();
                var restarted = QuestSystem.StartNow(data, cleared, data.Orders.Orders[again.Order].Quest, messages);
                return Show(data, restarted, new Job(Phase.Loading, again.Point), "delivery starts again", RestoreReply, messages);
            case Cancel or OffVehicle or Emergency or RestoreTarget when job.Phase == Phase.None: return Refuse("no delivery in progress");
            case Cancel:
                return Show(data, PointOf(player, job.Point) is { } left ? Forget(data, player, [left]) : player, new Job(), "delivery cancelled", CancelReply);
            case OffVehicle or Emergency or RestoreTarget: return (job, new Outcome(player, $"delivery notice {type}", []));
            case Award: return Settle(data, player, job, Text(), now, random);
            case AutoDelivery: return Refuse("automatic delivery needs a city ability");
            default: return Refuse($"delivery request {type} is not known");
        }
    }

    /// <summary>The player took the wheel of the van.</summary>
    static (Job, Outcome)? Boarded(GameDataManager data, PlayerProfile player, string vehicle, Job job, DateTimeOffset now, Random random)
    {
        if (job.Phase != Phase.Loading || !data.Orders.Vehicles.Contains(vehicle, StringComparer.OrdinalIgnoreCase) || PointOf(player, job.Point) is not { } point) return null;
        var messages = new List<Outgoing>();
        var after = Step(data, player, data.Orders.Orders[point.Order], 0, messages, random);
        return Show(data, after, job with { Phase = Phase.Driving, Since = now }, "delivery on the way", PointInfoReply, messages);
    }

    /// <summary>Is the cargo at its place?</summary>
    public static bool IsThere(GameDataManager data, PlayerProfile player, Job job, (double X, double Y) at) =>
        job.Phase == Phase.Driving && PointOf(player, job.Point) is { } p && data.Orders.Orders.TryGetValue(p.Order, out var o) &&
        (o.X - at.X) * (o.X - at.X) + (o.Y - at.Y) * (o.Y - at.Y) <= ArrivalRadius * ArrivalRadius;

    public static (Job Job, Outcome Outcome)? Arrive(GameDataManager data, PlayerProfile player, Job job, (double X, double Y) at, DateTimeOffset now, Random random)
    {
        if (!IsThere(data, player, job, at)) return null;
        var messages = new List<Outgoing>();
        var after = Step(data, player, data.Orders.Orders[PointOf(player, job.Point)!.Order], 1, messages, random);
        return Show(data, after, job with { Phase = Phase.Settling, Used = (now - job.Since).TotalSeconds }, "delivery arrived", PointInfoReply, messages);
    }

    static (Job, Outcome) Settle(GameDataManager data, PlayerProfile player, Job job, string id, DateTimeOffset now, Random random)
    {
        if (job.Phase != Phase.Settling || PointOf(player, job.Point) is not { Done: false } point) return (job, Outcome.Refuse("the delivery has not arrived"));
        if (id != "None" && !id.Equals(point.Point, StringComparison.OrdinalIgnoreCase) && !id.Equals(point.Order, StringComparison.OrdinalIgnoreCase)) return (job, Outcome.Refuse($"the delivery is not {id}"));
        var order = data.Orders.Orders[point.Order];
        int satisfaction = Satisfaction(data, order, point.Journey, job), grade = data.Orders.GradeOf(satisfaction);
        var messages = new List<Outgoing>();
        var pay = order.Pay.GetValueOrDefault(point.Journey);
        int points = pay is null ? 0 : CityStaminaSystem.CostOf(data, player, pay.Points.ElementAtOrDefault(grade));
        var (after, spent, rewards) = CityStaminaSystem.Consume(data, player, CityStaminaSystem.City, points, now, messages);
        var all = rewards.ToList();
        if (pay?.Drops.ElementAtOrDefault(grade) is { Length: > 0 } drop && drop != "None" &&
            RewardSystem.Resolve(data, drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is { } extra) all.AddRange(extra);
        var paid = all.Count == 0 ? after : RewardSystem.Apply(data, after, all);
        paid = Forget(data, TycoonSystem.Add(paid, Counter), [point]);
        paid = TycoonSystem.Add(paid, HomeSystem.Deliveries);
        paid = With(paid, Of(paid) with { Finished = Of(paid).Finished + 1, Points = [.. Of(paid).Points.Select(p => p == point ? p with { Done = true } : p)] });
        ProgressionSystem.AddStacks(messages, player, paid, Reason, toast: true);
        return Show(data, paid, new Job(), $"delivery {point.Order}: {satisfaction} ({"SABC"[Math.Min(grade, 3)]}), {spent} points of city stamina", AwardReply, messages);
    }
}
