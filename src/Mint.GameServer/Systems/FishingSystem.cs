using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Fishing (F-243): enter the place, throw the rod, a bite after a while, pull, and the result that the client reports. The client shows
/// the catch with the data it got at the throw, so the fish is chosen then and given only if the player wins.
/// </summary>
internal static class FishingSystem
{
    public const int EnterFn = 545, ExitFn = 547, ThrowFn = 548, ResultFn = 549, PullFn = 730, EquipBaitFn = 639, EquipRodFn = 640, SellAllFn = 719, SellFn = 798,
        SellRisenFn = 800, LockFn = 823, AwardFn = 865, UnequipBaitFn = 884, UnequipRodFn = 885;
    const int EnterReply = 163, BiteReply = 168, InfoReply = 184, PullReply = 373, SoldReply = 494, BookReply = 500;
    const int RodNotice = 44, BaitNotice = 45, LockNotice = 65, Reason = 101;

    internal enum Phase { None, Ready, Waiting, Bite, Pulling }

    /// <summary>What the player is doing at a fishing place: it lasts as long as the connection.</summary>
    internal sealed record Line(Phase Phase = Phase.None, string Place = "None", string Fish = "None", float Weight = 0, int Number = 0);

    internal static PlayerFishing Of(PlayerProfile player) => EventSystem.Of(player).Fishing ?? PlayerFishing.Empty;
    static PlayerProfile With(PlayerProfile player, PlayerFishing fishing) => player with { Events = EventSystem.Of(player) with { Fishing = fishing } };
    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    static bool IsFish(GameDataManager data, PlayerItem item) => data.Fishing.Fish.ContainsKey(item.ItemId);

    // --- state of the login (F-240)
    public static (string, Action<BitWriter>)[] Properties(PlayerProfile player)
    {
        var f = Of(player);
        return
        [
            ("FishingLevel", w => w.WriteInt32(f.Level)),
            ("FishingExp", w => w.WriteInt32(f.Exp)),
            ("FishSellRecordArray", w =>
            {
                w.WriteUInt16((ushort)f.Rises.Count);
                foreach (var r in f.Rises) { RpcWriter.RawName(w, r.Id); w.WriteInt32(r.Sold); }
            }),
            ("FishSellListNextRefreshTime", w => w.WriteUInt64((ulong)DateTimeOffset.FromUnixTimeSeconds(f.Day + 86400).UtcTicks)),
            ("RecommendFishInteract", w => RpcWriter.RawName(w, f.Recommended)),
        ];
    }

    static T Weighted<T>(IReadOnlyList<T> options, Func<T, int> weight, Random random)
    {
        int roll = random.Next(Math.Max(1, options.Sum(weight)));
        foreach (var option in options)
            if ((roll -= weight(option)) < 0) return option;
        return options[^1];
    }

    /// <summary>Every day three fish are bought dearer: the group says of which level, and the table which fish.</summary>
    public static PlayerProfile Refresh(GameDataManager data, PlayerProfile player, DateTimeOffset now, Random random)
    {
        long day = ShopSystem.PeriodStart("Daily", now);
        if (data.Fishing.Groups.Count == 0 || Of(player).Day == day) return player;
        var rises = new List<PlayerFishRise>();
        var levels = Weighted(data.Fishing.Groups, g => g.Weight, random).Levels;
        for (int level = 1; level <= levels.Length; level++)
            for (int i = 0; i < levels[level - 1]; i++)
                if (data.Fishing.Rises.Where(r => r.Level == level && rises.All(x => x.Id != r.Id)).ToList() is { Count: > 0 } options)
                    rises.Add(new PlayerFishRise(Weighted(options, r => r.Weight, random).Id, 0));
        string place = data.Fishing.Recommended.Count == 0 ? "None" : data.Fishing.Recommended[random.Next(data.Fishing.Recommended.Count)];
        return With(player, Of(player) with { Day = day, Rises = rises, Recommended = place });
    }

    static PlayerItem? Equipped(PlayerProfile player, IReadOnlyCollection<string> kind) => (player.Items ?? []).FirstOrDefault(i => i.Equipped > 0 && kind.Contains(i.ItemId, StringComparer.OrdinalIgnoreCase));

    /// <summary>The fish of a throw. The bait adds to its own chances and the rod to the weight.</summary>
    internal static (string Fish, float Weight) Pick(FishTables tables, string place, string bait, string rod, Random random)
    {
        var adds = tables.Baits.GetValueOrDefault(bait);
        var fish = tables.Fish[Weighted(tables.Places[place], id => tables.Fish[id].Chance + (adds?.GetValueOrDefault(id) ?? 0), random)];
        var size = Weighted(fish.Sizes, s => s.Weight, random);
        double weight = size.Min + random.NextDouble() * (size.Max - size.Min);
        if (tables.Rods.TryGetValue(rod, out var r) && (fish.King ? r.Kings : r.Adds).TryGetValue(fish.Quality, out var add)) weight += add.Min + random.NextDouble() * (add.Max - add.Min);
        return (fish.Id, (float)Math.Round(weight));
    }

    /// <summary>The table gives the experience of each level apart; the last level keeps what is left at its top.</summary>
    static PlayerFishing Learn(FishTables tables, PlayerFishing fishing, int exp)
    {
        int level = fishing.Level, now = fishing.Exp + exp;
        while (tables.LevelExp.TryGetValue(level + 1, out int need) && now >= need) { now -= need; level++; }
        if (!tables.LevelExp.ContainsKey(level + 1)) now = 0;
        return fishing with { Level = level, Exp = now };
    }

    static int ExpOf(FishInfo fish, float weight) => (int)(fish.ExpBase + fish.Exp * weight);
    internal static long PriceOf(FishInfo fish, float weight) => (long)(fish.PriceBase + fish.Price * weight);
    static int EnergyOf(FishInfo fish, float weight) => (int)(fish.EnergyBase + fish.Energy * weight);

    /// <summary>Counter of the fish caught with the rod.</summary>
    public const string Caught = "FishCaught";

    /// <summary>A fish goes to the bag, with its experience and its page of the book, no matter what caught it.</summary>
    internal static (PlayerProfile Player, int Exp) Catch(GameDataManager data, PlayerProfile player, string id, float weight, DateTimeOffset now, List<Outgoing> messages)
    {
        var fish = data.Fishing.Fish[id];
        int exp = ExpOf(fish, weight);
        var fishing = Learn(data.Fishing, Of(player), exp);
        long time = now.ToUnixTimeSeconds();
        var old = fishing.Book.FirstOrDefault(b => Same(b.Fish, fish.Id));
        var entry = new PlayerCatch(fish.Id, Math.Max(old?.Weight ?? 0, weight), old?.Time ?? time);
        fishing = fishing with { Book = [.. fishing.Book.Where(b => !Same(b.Fish, fish.Id)), entry] };
        var after = With(player, fishing) with
        {
            Items = [.. player.Items ?? [], new PlayerItem(fish.Id, 1, player.NextItemSerial, time, weight, Life: AquariumSystem.Fresh(fish, weight))],
            NextItemSerial = player.NextItemSerial + 1,
        };
        ProgressionSystem.AddStacks(messages, player, after, Reason);
        messages.Add(new StateRpc(BookReply, w =>
        {
            w.Raw.WriteBit(true);
            RpcWriter.RawName(w.Raw, entry.Fish);
            w.Raw.WriteUInt32(BitConverter.SingleToUInt32Bits(entry.Weight));
            w.Raw.WriteInt32((int)entry.Time);
        }));
        // City tasks and the tycoon look at the level.
        return (TycoonSystem.Add(after, "FishLevel", fishing.Level - TycoonSystem.Count(after, "FishLevel")), exp);
    }

    static StateRpc Info(GameDataManager data, PlayerProfile player, Line line)
    {
        var was = Of(player);
        var fish = data.Fishing.Fish[line.Fish];
        var now = Learn(data.Fishing, was, ExpOf(fish, line.Weight));
        float best = was.Book.FirstOrDefault(b => Same(b.Fish, line.Fish))?.Weight ?? 0;
        return new StateRpc(InfoReply, w =>
        {
            w.Raw.WriteBit(true);
            RpcWriter.RawName(w.Raw, line.Fish);
            w.Raw.WriteUInt32(BitConverter.SingleToUInt32Bits(line.Weight));
            foreach (int n in new[] { was.Level, now.Level, was.Exp, now.Exp }) w.Raw.WriteInt32(n);
            w.Raw.WriteBit(best == 0);
            w.Raw.WriteBit(line.Weight > best);
            var others = data.Fishing.Places[line.Place].Where(f => !Same(f, line.Fish)).Take(3).ToList();
            w.Raw.WriteBit(true);
            w.Raw.WriteUInt16((ushort)(others.Count + 1));
            foreach (string id in others.Prepend(line.Fish)) { RpcWriter.RawName(w.Raw, id); w.Raw.WriteInt32(data.Fishing.Fish[id].Chance); }
        });
    }

    static StateRpc Empty(int function) => new(function, _ => { });

    /// <summary>A bite, some seconds after the throw.</summary>
    public static (Line Line, Outcome Outcome)? Bite(PlayerProfile player, Line line, int number) =>
        line.Phase != Phase.Waiting || line.Number != number ? null : (line with { Phase = Phase.Bite }, new Outcome(player, $"fishing: {line.Fish} bites", [Empty(BiteReply)]));

    /// <returns>Null if the request is not of fishing.</returns>
    public static (Line Line, Outcome Outcome)? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Line line, DateTimeOffset now, Random random)
    {
        if (channel != 4 || function is not (EnterFn or ExitFn or ThrowFn or ResultFn or PullFn or EquipBaitFn or EquipRodFn or UnequipBaitFn or UnequipRodFn or SellAllFn or SellFn or SellRisenFn or LockFn or AwardFn)) return null;
        var tables = data.Fishing;
        (Line, Outcome) Refuse(string why) => (line, Outcome.Refuse(why));
        PlayerItem? Item((uint Solt, uint Serial) id) => (player.Items ?? []).FirstOrDefault(i => i.Serial == id.Serial);
        PlayerProfile Change(PlayerProfile who, PlayerItem was, PlayerItem next) => who with { Items = [.. (who.Items ?? []).Select(i => i.Serial == was.Serial ? next : i)] };
        switch (function)
        {
            case EnterFn:
            {
                string place = args.Name();
                if (!tables.Places.ContainsKey(place)) return Refuse($"no fish at {place}");
                // The rod and the bait that the player has are taken in hand if none is.
                var ready = Equip(data, player);
                var taken = (ready.Items ?? []).Where(i => i.Equipped > 0 && (player.Items ?? []).Any(b => b.Serial == i.Serial && b.Equipped == 0))
                    .Select(i => new ItemNotice(tables.Rods.ContainsKey(i.ItemId) ? RodNotice : BaitNotice, i, Wrapper.Int32(1)));
                return (new Line(Phase.Ready, place, Number: line.Number + 1), new Outcome(ready, $"fishing at {place}", [.. taken, new StateRpc(EnterReply, w => w.Name(place))]));
            }
            case ExitFn: return (new Line(Number: line.Number + 1), new Outcome(player, "fishing: end", []));
            case ThrowFn:
            {
                if (line.Phase == Phase.None) return Refuse("not at a fishing place");
                if (Equipped(player, tables.Rods.Keys) is not { } rod) return Refuse("no rod");
                if (Equipped(player, tables.Baits.Keys) is not { Amount: > 0 } bait) return Refuse("no bait");
                var (fish, weight) = Pick(tables, line.Place, bait.ItemId, rod.ItemId, random);
                var next = new Line(Phase.Waiting, line.Place, fish, weight, line.Number + 1);
                // One bait is used by each throw.
                var after = bait.Amount > 1 ? Change(player, bait, bait with { Amount = bait.Amount - 1 }) : player with { Items = [.. player.Items!.Where(i => i.Serial != bait.Serial)] };
                var messages = new List<Outgoing> { Info(data, player, next) };
                ProgressionSystem.AddStacks(messages, player, after, Reason);
                return (next, new Outcome(after, $"fishing: rod thrown with {bait.ItemId}", messages));
            }
            case PullFn:
                return line.Phase != Phase.Bite ? Refuse("nothing bites") : (line with { Phase = Phase.Pulling }, new Outcome(player, "fishing: pull", [Empty(PullReply)]));
            case ResultFn:
            {
                bool won = args.Bool();
                if (line.Phase != Phase.Pulling) return Refuse("no fish on the line");
                var again = new Line(Phase.Ready, line.Place, Number: line.Number + 1);
                if (!won) return (again, new Outcome(player, $"fishing: {line.Fish} got away", []));
                var messages = new List<Outgoing>();
                var (after, _) = Catch(data, player, line.Fish, line.Weight, now, messages);
                after = TycoonSystem.Add(after, Caught);
                messages.Add(EventSystem.Property(Properties(after)));
                return (again, new Outcome(after, $"fishing: {line.Fish} of {line.Weight} g, level {Of(after).Level}", messages));
            }
            case EquipBaitFn or EquipRodFn or UnequipBaitFn or UnequipRodFn:
            {
                bool rod = function is EquipRodFn or UnequipRodFn, on = function is EquipBaitFn or EquipRodFn;
                IReadOnlyCollection<string> kind = rod ? tables.Rods.Keys : tables.Baits.Keys;
                if (Item(args.ItemId()) is not { } item || !kind.Contains(item.ItemId, StringComparer.OrdinalIgnoreCase)) return Refuse("not a rod or a bait");
                var messages = new List<Outgoing>();
                var after = player with
                {
                    Items = [.. player.Items!.Select(i =>
                    {
                        if (!kind.Contains(i.ItemId, StringComparer.OrdinalIgnoreCase)) return i;
                        int wanted = on && i.Serial == item.Serial ? 1 : i.Serial == item.Serial || on ? 0 : i.Equipped;
                        if (wanted == i.Equipped) return i;
                        var next = i with { Equipped = wanted };
                        messages.Add(new ItemNotice(rod ? RodNotice : BaitNotice, next, Wrapper.Int32(wanted)));
                        return next;
                    })],
                };
                return (line, new Outcome(after, $"{item.ItemId} {(on ? "equipped" : "put away")}", messages));
            }
            case LockFn:
            {
                var item = Item(args.ItemId());
                bool locked = args.Bool();
                if (item is null || !IsFish(data, item)) return Refuse("not a fish");
                if (locked && player.Items!.Count(i => i.Locked) >= tables.LockMax) return Refuse("too many locked fish");
                var next = item with { Locked = locked };
                return (line, new Outcome(Change(player, item, next), $"{item.ItemId} {(locked ? "locked" : "unlocked")}", [new ItemNotice(LockNotice, next, Wrapper.Bool(locked))]));
            }
            case SellFn: return (line, Sell(data, player, Item(args.ItemId()) is { } one && IsFish(data, one) && !one.Locked && !AquariumSystem.Swims(one) ? [one] : [], null, now));
            case SellAllFn: return (line, Sell(data, player, [.. (player.Items ?? []).Where(i => IsFish(data, i) && !i.Locked && !AquariumSystem.Swims(i))], null, now));
            case SellRisenFn:
            {
                int index = args.Int32();
                if (Of(player).Rises.ElementAtOrDefault(index) is not { } risen || tables.Rises.FirstOrDefault(r => r.Id == risen.Id) is not { } rise) return Refuse($"no price rise {index}");
                var fish = (player.Items ?? []).Where(i => Same(i.ItemId, rise.Fish) && !i.Locked && !AquariumSystem.Swims(i)).OrderByDescending(i => i.Weight).Take(Math.Max(0, rise.Max - risen.Sold)).ToList();
                return (line, Sell(data, player, fish, rise, now));
            }
            default:
            {
                string id = args.Name();
                if (tables.Awards.FirstOrDefault(a => Same(a.Id, id)) is not { } award || Of(player).Awards.Contains(award.Id)) return Refuse($"no fishing award {id}");
                if ((award.Kind == "FishLevel" ? Of(player).Level : Of(player).Book.Count) < award.Amount) return Refuse($"fishing award {id} is not ready");
                var rewards = award.Awards.Where(a => a.Amount > 0).Select(a => new RewardSystem.Reward(a.Item, a.Amount)).ToList();
                var paid = RewardSystem.Apply(data, With(player, Of(player) with { Awards = [.. Of(player).Awards, award.Id] }), rewards);
                var messages = new List<Outgoing>();
                ProgressionSystem.AddStacks(messages, player, paid, Reason);
                messages.Add(ProgressionSystem.Popup(rewards));
                return (line, new Outcome(paid, $"fishing award {award.Id}", messages));
            }
        }
    }

    /// <summary>The market pays each fish by its weight, and the energy of the city that it takes gives fons.</summary>
    static Outcome Sell(GameDataManager data, PlayerProfile player, IReadOnlyList<PlayerItem> sold, FishRise? rise, DateTimeOffset now)
    {
        if (sold.Count == 0) return Outcome.Refuse("no fish to sell");
        var messages = new List<Outgoing>();
        var serials = sold.Select(i => i.Serial).ToHashSet();
        var after = player with { Items = [.. player.Items!.Where(i => !serials.Contains(i.Serial))] };
        var info = sold.Select(i => (Fish: data.Fishing.Fish[i.ItemId], i.Weight)).ToList();
        var rewards = info.GroupBy(i => i.Fish.Coin).Select(g => new RewardSystem.Reward(g.Key, g.Sum(i => PriceOf(i.Fish, i.Weight) * (100 + (rise?.Percent ?? 0)) / 100))).Where(r => r.Amount > 0).ToList();
        int energy = CityStaminaSystem.CostOf(data, player, info.Sum(i => EnergyOf(i.Fish, i.Weight)));
        var (rested, spent, fons) = CityStaminaSystem.Consume(data, after, CityStaminaSystem.City, energy, now, messages);
        rewards.AddRange(fons);
        var paid = RewardSystem.Apply(data, rested, rewards);
        if (rise is not null)
            paid = With(paid, Of(paid) with { Rises = [.. Of(paid).Rises.Select(r => r.Id == rise.Id ? r with { Sold = r.Sold + sold.Count } : r)] });
        ProgressionSystem.AddStacks(messages, player, paid, Reason);
        messages.Add(new StateRpc(SoldReply, w => w.Awards([.. rewards.Select(r => (r.ItemId, r.Amount))]).Int32(spent).Bool(false)));
        messages.Add(EventSystem.Property(Properties(paid)));
        return new Outcome(paid, $"{sold.Count} fish sold for {string.Join(", ", rewards.Select(r => $"{r.Amount} {r.ItemId}"))}", messages);
    }

    /// <summary>Takes in hand the first rod and bait of the bag, if the player has none.</summary>
    public static PlayerProfile Equip(GameDataManager data, PlayerProfile player)
    {
        foreach (IReadOnlyCollection<string> kind in new IReadOnlyCollection<string>[] { data.Fishing.Rods.Keys, data.Fishing.Baits.Keys })
        {
            if (Equipped(player, kind) is not null || (player.Items ?? []).FirstOrDefault(i => kind.Contains(i.ItemId, StringComparer.OrdinalIgnoreCase)) is not { } first) continue;
            player = player with { Items = [.. player.Items!.Select(i => i.Serial == first.Serial ? i with { Equipped = 1 } : i)] };
        }
        return player;
    }
}
