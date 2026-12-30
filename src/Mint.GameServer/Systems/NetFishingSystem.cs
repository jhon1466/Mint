using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>
/// Net fishing (F-250): one minute with harpoon, net and bomb at a place full of fish. The rules are those of the game: each day of the
/// event adds fish of each quality to what is left, the ones that swim are drawn among those left, and each caught one gives the same
/// experience as with the rod, for the fishing level and for the level of the event. No capture has it.
/// </summary>
internal static class NetFishingSystem
{
    public const int EnterFn = 546, HitFn = 511, GiftsFn = 609;
    const int EnteredReply = 164, LandedReply = 167, HitReply = 176, StateReply = 190, FishReply = 201;
    const int Reason = 101, GiftReason = 0xC1, FirstEvent = 900000;
    public const int FirstInput = 54;
    static readonly DateTime FirstTurn = new(2026, 12, 22, 22, 30, 0, DateTimeKind.Utc);
    static readonly TimeSpan Turn = TimeSpan.FromDays(21), Gap = TimeSpan.FromMinutes(30);
    /// <summary>Seconds until the hand lets go (event of each montage) and speed of what flies.</summary>
    static readonly (double Windup, double Speed)[] Throws = [(0.6233, 5000), (0.7736, 1000), (0.9160, 1500)];
    static readonly string[] Abilities = ["Harpoon", "netfish", "Boom"];

    /// <param name="Id">RuntimeID.</param>
    internal sealed record Swimming(int Id, string Fish, float Weight, int MaxHp, int Hp, double X, double Y, double Z);

    /// <summary>A round at a fishing place; it lasts as long as the connection.</summary>
    internal sealed record Round(string Place, (double X, double Y, double Z) Centre, (double X, double Y) Extent, IReadOnlyList<Swimming> Alive,
        IReadOnlyList<Swimming> Caught, int NextId, DateTimeOffset Ends, IReadOnlyDictionary<int, DateTimeOffset> Ready);

    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    static long TurnOf(DateTimeOffset now) => (long)Math.Floor((now.UtcDateTime - FirstTurn) / Turn);
    static DateTime OpenOf(long turn) => FirstTurn + Turn * turn;
    static int EventId(long turn) => FirstEvent + (int)((turn % 10000 + 10000) % 10000);
    static bool Running(DateTimeOffset now) => now.UtcDateTime < OpenOf(TurnOf(now)) + Turn - Gap;
    internal static PlayerNetFishing Of(PlayerProfile player) => EventSystem.Of(player).NetFishing ?? PlayerNetFishing.Empty;
    /// <summary>A level brings a gift that was not taken.</summary>
    internal static bool HasGifts(GameDataManager data, PlayerProfile player, DateTimeOffset now) => Running(now) && data.NetFishing.Levels.Any(l => l.Value.Gifts.Count > 0 && l.Key <= Of(player).Level && !Of(player).Claimed.Contains(l.Key));
    static PlayerProfile With(PlayerProfile player, PlayerNetFishing fishing) => player with { Events = EventSystem.Of(player) with { NetFishing = fishing } };

    /// <summary>A new turn starts from nothing; each of its days adds fish once.</summary>
    public static PlayerProfile Refresh(GameDataManager data, PlayerProfile player, DateTimeOffset now, Random random)
    {
        var t = data.NetFishing;
        if (t.Fish.Count == 0) return player;
        long turn = TurnOf(now);
        var state = Of(player) is { } was && was.Turn == turn ? was : PlayerNetFishing.Empty with { Turn = turn };
        int today = Math.Min((int)(now.UtcDateTime - OpenOf(turn)).TotalDays + 1, t.Daily.Count == 0 ? 0 : t.Daily.Keys.Max());
        if (state.Days >= today) return ReferenceEquals(state, Of(player)) ? player : With(player, state);
        var left = state.Left.ToDictionary(f => f.Fish, f => f.Amount, StringComparer.OrdinalIgnoreCase);
        for (int day = state.Days + 1; day <= today; day++)
            foreach (var (quality, amount) in t.Daily.GetValueOrDefault(day) ?? [])
                if (t.Fish.Keys.Where(f => data.Fishing.Fish.TryGetValue(f, out var info) && info.Quality == quality).ToList() is { Count: > 0 } options)
                    for (int i = 0; i < amount; i++)
                    {
                        string fish = options[random.Next(options.Count)];
                        left[fish] = left.GetValueOrDefault(fish) + 1;
                    }
        return With(player, state with { Days = today, Left = [.. left.Select(f => new PlayerFishLeft(f.Key, f.Value))] });
    }

    // --- the event of the limited tab

    public static OpActivitySystem.Event? Event(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        if (data.NetFishing.Fish.Count == 0 || !Running(now)) return null;
        long turn = TurnOf(now);
        var open = OpenOf(turn);
        long close = (open + Turn - Gap).Ticks;
        var state = Of(player) is { } s && s.Turn == turn ? s : PlayerNetFishing.Empty;
        return new(EventId(turn), 2, "NetFishing", "Pesca con red", "Pesca con red", "Además de la caña hay otras formas de pescar.", 20, open.Ticks, close, close, "NetFishing", "", Save(data, state));
    }

    internal static byte[] Save(GameDataManager data, PlayerNetFishing state)
    {
        const string package = "/Script/HTGame", gift = "ENetFishingGiftStateType";
        var gifts = new Bytes().Int(data.NetFishing.Levels.Count);
        foreach (int level in data.NetFishing.Levels.Keys)
            gifts.Tag("Level", new Bytes().Int(level), "IntProperty", 0)
                .Tag("GiftStateType", new Bytes().Text($"{gift}::{(state.Claimed.Contains(level) ? "Claimed" : level <= state.Level ? "Completed" : "NotAchieved")}"),
                    "EnumProperty", 2, gift, 1, package, 0, "ByteProperty", 0).Text("None");
        var left = new Bytes().Int(state.Left.Count);
        foreach (var fish in state.Left)
            left.Tag("ID", new Bytes().Text(fish.Fish), "NameProperty", 0).Tag("Amount", new Bytes().Int(fish.Amount), "IntProperty", 0).Text("None");
        return OpActivitySystem.Saved("OpActivitySaveData_NetFishing", new Bytes()
            .Tag("NetFishingLevel", new Bytes().Int(state.Level), "IntProperty", 0)
            .Tag("NetFishingExp", new Bytes().Int(state.Exp), "IntProperty", 0)
            .Tag("GiftState", gifts, "ArrayProperty", 1, "StructProperty", 1, "NetFishingLevelGift", 1, package, 0)
            .Tag("DailyAdd", new Bytes().Int(state.Days), "IntProperty", 0)
            .Tag("NetFishingList", left, "ArrayProperty", 1, "StructProperty", 1, "NetFishingInfo", 1, package, 0));
    }

    // --- a round

    /// <summary>The fish that are left and do not swim already.</summary>
    static List<(string Fish, int Amount)> Free(PlayerNetFishing state, IReadOnlyList<Swimming> alive) =>
        [.. state.Left.Select(f => (f.Fish, Amount: f.Amount - alive.Count(a => Same(a.Fish, f.Fish)))).Where(f => f.Amount > 0)];

    /// <summary>Between three and five more fish, while there is room and any is left.</summary>
    internal static Round Spawn(GameDataManager data, PlayerNetFishing state, Round round, Random random)
    {
        var t = data.NetFishing;
        int count = Math.Min(random.Next(t.SpawnMin, t.SpawnMax + 1), t.MaxAlive - round.Alive.Count);
        var alive = round.Alive.ToList();
        int id = round.NextId;
        for (; count > 0; count--)
        {
            var free = Free(state, alive);
            if (free.Count == 0) break;
            int roll = random.Next(free.Sum(f => f.Amount));
            string fish = free.First(f => (roll -= f.Amount) < 0).Fish;
            var (min, max, hp) = t.Fish[fish];
            double Around(double centre, double extent) => centre + (random.NextDouble() * 2 - 1) * extent;
            alive.Add(new Swimming(id++, fish, random.Next(min, Math.Max(min, max) + 1), Math.Max(1, hp), Math.Max(1, hp),
                Around(round.Centre.X, round.Extent.X), Around(round.Centre.Y, round.Extent.Y), round.Centre.Z));
        }
        return round with { Alive = alive, NextId = id };
    }

    static void Write(BitWriter w, IReadOnlyList<Swimming> fish)
    {
        w.WriteBit(true);
        w.WriteUInt16((ushort)fish.Count);
        foreach (var f in fish)
        {
            w.WriteInt32(f.Id);
            RpcWriter.RawName(w, f.Fish);
            w.WriteUInt32(BitConverter.SingleToUInt32Bits(f.Weight));
            w.WriteInt32(f.MaxHp);
            w.WriteInt32(f.Hp);
            Write(w, f.X, f.Y, f.Z);
        }
    }
    static void Write(BitWriter w, double x, double y, double z) { w.WriteDouble(x); w.WriteDouble(y); w.WriteDouble(z); }

    static StateRpc State(bool on) => new(StateReply, w => w.Bool(on));
    /// <summary>More fish came: the list of all.</summary>
    public static StateRpc Fish(Round round) => new(FishReply, w => Write(w.Raw, round.Alive));
    /// <summary>Where the thrown tool fell; the client looks for the fish around and reports them.</summary>
    public static StateRpc Landed((double X, double Y, double Z) at) => new(LandedReply, w => { w.Raw.WriteBit(true); Write(w.Raw, at.X, at.Y, at.Z); });
    static StateRpc Hit(int tool, Round round, IReadOnlyList<Swimming> now) => new(HitReply, w =>
    {
        w.Raw.WriteBit(true);
        w.Raw.WriteBits((ulong)tool, 2);
        Write(w.Raw, round.Caught);
        Write(w.Raw, now);
        Write(w.Raw, round.Alive);
    });

    /// <summary>
    /// The server throws the tool to what the camera looks at and tells where it falls. Deduced: the point is where the view meets the
    /// water, and without a known view it is the centre of the fish.
    /// </summary>
    internal static ((double X, double Y, double Z) At, double Seconds) Throw(Round round, int tool, (double X, double Y, double Z, double Pitch, double Yaw)? view, (double X, double Y, double Z)? from)
    {
        var at = round.Centre;
        if (view is { } v)
        {
            var (sp, cp) = Math.SinCos(v.Pitch * Math.PI / 180);
            var (sy, cy) = Math.SinCos(v.Yaw * Math.PI / 180);
            double far = sp < -0.01 ? (round.Centre.Z - v.Z) / sp : -1;
            if (far is > 0 and < 5000) at = (v.X + cp * cy * far, v.Y + cp * sy * far, round.Centre.Z);
        }
        var start = from ?? at;
        double distance = Math.Sqrt(Math.Pow(at.X - start.X, 2) + Math.Pow(at.Y - start.Y, 2) + Math.Pow(at.Z - start.Z - 140, 2));
        return (at, Throws[tool].Windup + Math.Min(3, distance / Throws[tool].Speed));
    }

    /// <summary>The three abilities that the effect of the round gives to a pawn, with the buttons 54, 55 and 56.</summary>
    public static IReadOnlyList<(string Package, string Object, int Input)> Tools(GameDataManager data, string character)
    {
        string sex = data.MaleCharacters.Contains(character) ? "Male" : "Female";
        return [.. Abilities.Select((a, i) => ($"/Game/Blueprints/Abilities/Buff/Fish/GA_CatchFishing_{sex}_{a}", $"Default__GA_CatchFishing_{sex}_{a}_C", FirstInput + i))];
    }

    /// <returns>Null if the request is not of net fishing.</returns>
    public static (Round? Round, Outcome Outcome)? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Round? round,
        (double X, double Y, double Z)? position, DateTimeOffset now, Random random)
    {
        if (channel != 4) return null;
        if (function == FishingSystem.ExitFn && round is not null)
            return (null, new Outcome(player, $"net fishing: end, {round.Caught.Count} fish", [State(false)]));
        if (function is not (EnterFn or HitFn or GiftsFn)) return null;
        var t = data.NetFishing;
        (Round?, Outcome) Refuse(string why) => (round, Outcome.Refuse(why));
        if (t.Fish.Count == 0 || !Running(now)) return Refuse("the net fishing event is closed");
        player = Refresh(data, player, now, random);
        switch (function)
        {
            case EnterFn:
            {
                string place = args.Name();
                if (round is not null && now < round.Ends) return Refuse("already net fishing");
                if (!t.Pools.TryGetValue(place, out var pool)) return Refuse($"no place {place}");
                if (position is { } p && Math.Sqrt(Math.Pow(p.X - pool.Place.X, 2) + Math.Pow(p.Y - pool.Place.Y, 2)) > MaxDistance) return Refuse($"too far from {place}");
                if (Free(Of(player), []).Count == 0) return (round, new Outcome(player, "net fishing: no fish left", []));
                var next = Spawn(data, Of(player), new Round(place, pool.Centre, pool.Extent, [], [], 1, now.AddSeconds(t.Seconds), new Dictionary<int, DateTimeOffset>()), random);
                return (next, new Outcome(player, $"net fishing at {place}, {next.Alive.Count} fish",
                [
                    State(true),
                    new StateRpc(EnteredReply, w =>
                    {
                        w.Name(place);
                        Write(w.Raw, next.Alive);
                        w.Raw.WriteBit(true); Write(w.Raw, next.Centre.X, next.Centre.Y, next.Centre.Z);
                        w.Raw.WriteBit(true); Write(w.Raw, next.Extent.X, next.Extent.Y, 0);
                    }),
                ]));
            }
            case HitFn:
            {
                int tool = args.Enum(2);
                var hits = args.Ints(t.MaxAlive).Distinct().ToList();
                // The last throw may still be in the air when the minute ends.
                if (round is null || now > round.Ends.AddSeconds(3)) return Refuse("not net fishing");
                if (tool >= t.Tools.Count) return Refuse($"no tool {tool}");
                var (level, damage, wait) = t.Tools[tool];
                if (level > Of(player).Level) return Refuse($"tool {tool} opens at level {level}");
                if (round.Ready.TryGetValue(tool, out var ready) && now < ready) return Refuse($"tool {tool} is not ready");
                round = round with { Ready = new Dictionary<int, DateTimeOffset>(round.Ready) { [tool] = now.AddSeconds(wait * 0.9) } };
                var alive = new List<Swimming>();
                var caught = new List<Swimming>();
                foreach (var fish in round.Alive)
                    if (!hits.Contains(fish.Id)) alive.Add(fish);
                    else if (fish.Hp > damage) alive.Add(fish with { Hp = fish.Hp - damage });
                    else caught.Add(fish with { Hp = 0 });
                round = round with { Alive = alive, Caught = [.. round.Caught, .. caught] };
                var messages = new List<Outgoing>();
                var after = player;
                foreach (var fish in caught) after = Catch(data, after, fish, now, messages);
                if (caught.Count > 0) messages.Add(EventSystem.Property(FishingSystem.Properties(after)));
                messages.Add(Hit(tool, round, caught));
                return (round, new Outcome(after, $"net fishing: tool {tool} hits {hits.Count}, {caught.Count} caught, level {Of(after).Level}", messages));
            }
            default:
            {
                args.Int32();
                var state = Of(player);
                var levels = t.Levels.Where(l => l.Key <= state.Level && !state.Claimed.Contains(l.Key)).ToList();
                if (levels.Count == 0) return Refuse("no net fishing gift");
                var rewards = levels.SelectMany(l => l.Value.Gifts).GroupBy(g => g.Item).Select(g => new RewardSystem.Reward(g.Key, g.Sum(x => x.Amount))).ToList();
                var paid = RewardSystem.Apply(data, With(player, state with { Claimed = [.. state.Claimed, .. levels.Select(l => l.Key)] }), rewards);
                var messages = new List<Outgoing>();
                ProgressionSystem.AddStacks(messages, player, paid, GiftReason);
                messages.Add(ProgressionSystem.Popup(rewards));
                return (round, new Outcome(paid, $"net fishing gifts of {string.Join(", ", levels.Select(l => l.Key))}", messages));
            }
        }
    }

    /// <summary>Constant of the game: five metres from the fishing place.</summary>
    const double MaxDistance = 500;

    static PlayerProfile Catch(GameDataManager data, PlayerProfile player, Swimming fish, DateTimeOffset now, List<Outgoing> messages)
    {
        var (after, exp) = FishingSystem.Catch(data, player, fish.Fish, fish.Weight, now, messages);
        var state = Of(after);
        int level = state.Level, total = state.Exp + exp;
        while (data.NetFishing.Levels.TryGetValue(level + 1, out var next) && total >= next.Need) { total -= next.Need; level++; }
        return With(after, state with
        {
            Level = level, Exp = total,
            Left = [.. state.Left.Select(f => Same(f.Fish, fish.Fish) ? f with { Amount = f.Amount - 1 } : f).Where(f => f.Amount > 0)],
        });
    }
}
