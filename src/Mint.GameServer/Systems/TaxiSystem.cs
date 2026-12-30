using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Taxi (F-239). The client only handles message 8 (drop the quests of an order); everything else reaches it as two properties of the
/// player. The amount is the sum that the client itself shows (RVA 0x85D99E0), in points of city stamina, which pays the fons.
/// </summary>
internal static class TaxiSystem
{
    public const int RequestFn = 876, ReplyFn = 468;
    const int Start = 0, End = 1, SetState = 2, Record = 3, Settle = 4, Reset = 5, Passenger = 6, ClearQuests = 8, Reason = 101;
    /// <summary>It falls 7.575758 every 2 s in the settings of the game: exactly 1000 / 132.</summary>
    internal const float FullPatience = 1000;
    const string ToGuestQuest = "tq110001", ToTargetQuest = "tq110002";

    internal enum Phase { None, Waiting, ToGuest, ToTarget, Special, Settling }

    /// <summary>The order in progress: it lasts as long as the connection.</summary>
    internal sealed record Ride(Phase Phase = Phase.None, string Order = "None", string Guest = "None", string Target = "None", string Character = "None", float Satisfaction = 0)
    {
        public int Number { get; init; }
    }

    static PlayerTaxi Of(GameDataManager data, PlayerProfile player) => EventSystem.Of(player).Taxi ?? new PlayerTaxi(data.Taxi.FirstCount, data.Taxi.FirstRating);

    static (string, Action<BitWriter>) RideProperty(Ride r) => ("TaxiGamePlaySaveData", w =>
    {
        RpcWriter.RawName(w, r.Order);
        RpcWriter.RawName(w, r.Guest);
        RpcWriter.RawName(w, r.Target);
        w.WriteBits((uint)r.Phase, 3);
        RpcWriter.RawName(w, r.Character);
        w.WriteUInt32(BitConverter.SingleToUInt32Bits(r.Satisfaction));
    });

    /// <summary>Trips and stars of the driver.</summary>
    public static (string, Action<BitWriter>) DriverProperty(GameDataManager data, PlayerProfile player) => ("TaxiGameplayPlayerSaveData", w =>
    {
        w.WriteInt32(Of(data, player).Finished);
        w.WriteUInt32(BitConverter.SingleToUInt32Bits((float)Of(data, player).Rating));
        for (int i = 0; i < 4; i++) w.WriteInt32(0); // added by city abilities
        w.WriteBit(true);
    });

    static StateRpc Clear(string quest) => new(ReplyFn, w => w.Int32(ClearQuests).VarList(quest));

    static double Distance(TaxiPlace a, double x, double y) => Math.Sqrt((a.X - x) * (a.X - x) + (a.Y - y) * (a.Y - y));

    /// <summary>One place inside a range chosen by weight; if no range has any, the nearest that is not where the car is.</summary>
    static TaxiPlace Pick(TaxiTables tables, IReadOnlyList<TaxiRange> ranges, double x, double y, Random random)
    {
        var options = ranges.Select(r => (r.Weight, Places: tables.Places.Where(p => Distance(p, x, y) is var d && d >= r.From && d <= r.To).ToList())).Where(o => o.Places.Count > 0).ToList();
        int total = options.Sum(o => o.Weight);
        if (total > 0)
        {
            int roll = random.Next(total);
            foreach (var (weight, places) in options)
                if ((roll -= weight) < 0) return places[random.Next(places.Count)];
        }
        return tables.Places.OrderBy(p => Distance(p, x, y)).First(p => Distance(p, x, y) > 5000);
    }

    /// <summary>Gives an order to a driver who is waiting.</summary>
    public static (Ride Ride, Outcome Outcome)? Match(GameDataManager data, PlayerProfile player, Ride ride, (double X, double Y) at, Random random)
    {
        if (ride.Phase != Phase.Waiting || data.Taxi.Places.Count < 2 || data.Taxi.Orders.Count == 0) return null;
        var guest = Pick(data.Taxi, data.Taxi.GuestRanges, at.X, at.Y, random);
        var target = Pick(data.Taxi, data.Taxi.TargetRanges, guest.X, guest.Y, random);
        var next = ride with { Phase = Phase.ToGuest, Order = data.Taxi.Orders.Keys.First(), Guest = guest.Id, Target = target.Id, Satisfaction = FullPatience };
        return (next, new Outcome(player, $"taxi order from {guest.Id} to {target.Id}", [EventSystem.Property(RideProperty(next)), QuestSystem.ShowAccepted(ToGuestQuest)]));
    }

    /// <summary>What a trip is worth in points of city stamina.</summary>
    internal static int Worth(GameDataManager data, PlayerProfile player, Ride ride, string vehicle)
    {
        var t = data.Taxi;
        var guest = t.Places.FirstOrDefault(p => p.Id == ride.Guest);
        var target = t.Places.FirstOrDefault(p => p.Id == ride.Target);
        if (guest is null || target is null) return 0;
        double distance = Distance(guest, target.X, target.Y), rating = t.RatingOf((int)ride.Satisfaction), stars = Math.Truncate(Of(data, player).Rating * 10) / 10;
        // The longest range is written with a top below its bottom: the bottom decides.
        int fare = t.Fares.Where(f => distance >= f.From).OrderByDescending(f => f.From).FirstOrDefault()?.Weight ?? 0;
        int tip = t.Ratings.Where(r => rating >= r.From).OrderByDescending(r => r.From).FirstOrDefault()?.Weight ?? 0;
        var driver = t.Drivers.Where(d => stars >= d.From).OrderByDescending(d => d.From).FirstOrDefault();
        return Math.Max(0, fare + tip + driver.Stamina + driver.Tips + t.Orders.GetValueOrDefault(ride.Order) + t.Vehicles.GetValueOrDefault(vehicle));
    }

    /// <returns>Null if the request is not of the taxi.</returns>
    public static (Ride Ride, Outcome Outcome)? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Ride ride, DateTimeOffset now)
    {
        if (channel != 4 || function != RequestFn) return null;
        int type = args.Int32();
        var values = args.VarList();
        int Number(int i) => i < values.Count ? Convert.ToInt32(values[i], System.Globalization.CultureInfo.InvariantCulture) : 0;
        (Ride, Outcome) Refuse(string why) => (ride, Outcome.Refuse(why));
        List<Outgoing> Quests() => ride.Phase switch
        {
            Phase.ToGuest => [Clear(ToGuestQuest)],
            Phase.ToTarget or Phase.Special => [Clear(ToTargetQuest)],
            _ => [],
        };
        (Ride, Outcome) Move(Ride next, string what, params Outgoing[] more) =>
            (next, new Outcome(player, what, [.. Quests(), EventSystem.Property(RideProperty(next), DriverProperty(data, player)), .. more]));
        (Ride, Outcome) Wait() => Move(new Ride(Phase.Waiting) { Number = ride.Number + 1 }, "taxi: waiting for an order");
        (Ride, Outcome) Stop() => Move(new Ride { Number = ride.Number + 1 }, "taxi: end");
        switch (type)
        {
            case Start:
                return ride.Phase is Phase.None ? Wait() : Refuse("the taxi is already working");
            case End: return Stop();
            case SetState:
                return (Phase)Number(0) switch
                {
                    Phase.None => Stop(),
                    Phase.Waiting when ride.Phase is Phase.None or Phase.Settling => Wait(),
                    Phase.ToTarget when ride.Phase == Phase.ToGuest => Move(ride with { Phase = Phase.ToTarget }, "taxi: passenger on board", QuestSystem.ShowAccepted(ToTargetQuest)),
                    Phase.Settling when ride.Phase is Phase.ToTarget or Phase.Special => Move(ride with { Phase = Phase.Settling }, "taxi: arrived"),
                    var other => Refuse($"taxi from {ride.Phase} to {other}"),
                };
            case Record:
                if (ride.Phase is Phase.None or Phase.Waiting) return Refuse("no taxi order");
                var kept = ride with { Satisfaction = Math.Clamp(Number(0), 0, ride.Satisfaction) }; // it can only go down
                return (kept, new Outcome(player, $"taxi: patience {kept.Satisfaction}", []));
            case Settle:
            {
                if (ride.Phase != Phase.Settling) return Refuse("the trip has not ended");
                string vehicle = values.Count > 1 ? values[1] as string ?? "" : "";
                int worth = CityStaminaSystem.CostOf(data, player, Worth(data, player, ride, vehicle));
                var messages = new List<Outgoing>();
                var (after, spent, rewards) = CityStaminaSystem.Consume(data, player, CityStaminaSystem.City, worth, now, messages);
                var paid = rewards.Count == 0 ? after : RewardSystem.Apply(data, after, rewards);
                var was = Of(data, player);
                double rating = Math.Clamp(was.Rating + (data.Taxi.RatingOf((int)ride.Satisfaction) - was.Rating) * data.Taxi.Share, 0, 5);
                paid = TycoonSystem.Add(paid, "TaxiGameplayFinishedCnt");
                paid = paid with { Events = EventSystem.Of(paid) with { Taxi = new PlayerTaxi(was.Finished + 1, rating) } };
                ProgressionSystem.AddStacks(messages, player, paid, Reason, toast: true);
                var next = Number(0) != 0 ? new Ride(Phase.Waiting) { Number = ride.Number + 1 } : new Ride { Number = ride.Number + 1 };
                messages.Add(EventSystem.Property(RideProperty(next), DriverProperty(data, paid)));
                return (next, new Outcome(paid, $"taxi: {spent} points of city stamina, rating {rating:F2}", messages));
            }
            case Reset:
                var fresh = player with { Events = EventSystem.Of(player) with { Taxi = Of(data, player) with { Rating = data.Taxi.FirstRating } } };
                return (ride, new Outcome(fresh, "taxi: rating reset", [EventSystem.Property(DriverProperty(data, fresh))]));
            case Passenger:
                string who = values.OfType<string>().LastOrDefault() ?? "None";
                return (ride with { Character = who }, new Outcome(player, $"taxi: passenger {who}", []));
            default: return Refuse($"taxi request {type} is not known");
        }
    }
}
