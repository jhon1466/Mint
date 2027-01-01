using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.Gate;
using Mint.Protocol.World;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>
/// Own stores (F-251): up to five, each with two employees, one dish and its furniture. They sell by themselves every minute, also while
/// the player is away, up to three days. The formats come from the capture of 27/12 and the rules from the code of the game.
/// </summary>
internal static class StoreSystem
{
    public const int RequestFn = 858, ReplyFn = 450, GuideFn = 689, GuideReply = 317;
    const int Opened = 6, EmployeesChanged = 7, Collected = 8, ItemRaised = 9, Missing = 0xA, Cost = 0xB, Unlocked = 0xC, Stored = 0xD, Cleared = 0xE;
    const int OpenReason = 0x813, FurnitureBack = 0x814, StoredOrder = 0x815, DeliveryPaid = 0x816, GoodsPaid = 0x817, RaiseReason = 0x818, StoredReason = 0x819, IncomeReason = 0x19;
    const int ChapterReason = 0x4F, TaskReason = 0x54;
    const string Coin = "Fons";
    const int PriceBase = 2, PriceExtra = 3, PriceRate = 4, FlowBase = 5, FlowExtra = 6, FlowRate = 7, WillBase = 8, WillExtra = 9, WillRate = 10, WillLeast = 11, Saving = 12, Income = 14, Experience = 16;

    public const string BrandsTable = "StoreBrandRecord", IncomeTable = "StoreBrandIncomeRecord", StockTable = "StoreBrandRepertoryItemRecord", ItemsTable = "StoreBrandItemRecord",
        PropertyTable = "StorePropertyRecord", SalesTable = "StoreBrandItemSalesVolumeRecord", EventsTable = "StoreBrandEventRecord", FitmentsTable = "StoreBrandFitmentRecord";
    public static readonly IReadOnlySet<string> Tables = new HashSet<string> { BrandsTable, IncomeTable, StockTable, ItemsTable, PropertyTable, SalesTable, EventsTable, FitmentsTable };

    public static PlayerStore Of(PlayerProfile player) => EventSystem.Of(player).Store ?? PlayerStore.Empty;
    internal static PlayerProfile With(PlayerProfile player, PlayerStore store) => player with { Events = EventSystem.Of(player) with { Store = store } };
    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    static Dictionary<TKey, TValue> Put<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> map, TKey key, TValue value) where TKey : notnull => new(map) { [key] = value };
    internal static PlayerStore Count(PlayerStore store, string key, long amount = 1) => store with { Guide = Put(store.Guide, key, store.Guide.GetValueOrDefault(key) + amount) };
    internal static PlayerStore AtLeast(PlayerStore store, string key, long value) => store.Guide.GetValueOrDefault(key) >= value ? store : store with { Guide = Put(store.Guide, key, value) };

    /// <summary>Times that the money was taken.</summary>
    public static long Collections(PlayerProfile player) => Of(player).Guide.GetValueOrDefault("GetAward");

    // --- the manager and the dishes

    public static int Level(GameDataManager data, PlayerProfile player)
    {
        int level = 1, left = Of(player).Exp;
        while (data.Store.Levels.GetValueOrDefault(level) is > 0 and var need && left >= need) { left -= need; level++; }
        return level;
    }

    /// <summary>Dishes with their level; two are known from the start.</summary>
    public static IReadOnlyDictionary<string, int> Dishes(GameDataManager data, PlayerProfile player)
    {
        var all = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in data.Store.Items.Values.Where(i => i.Default)) all[item.Id] = 1;
        foreach (var (id, level) in Of(player).Levels) all[id] = level;
        return all;
    }

    static bool Met(GameDataManager data, PlayerProfile player, StoreCondition c) => c.Type switch
    {
        "Store_Tycoon_Level" => TycoonSystem.Level(player) >= c.Value,
        "Store_Manager_Level" => Level(data, player) >= c.Value,
        "Store_Item_Level" => Dishes(data, player).GetValueOrDefault(c.Item) >= c.Value,
        "Store_Item_Sales_Volume" => Sold(Of(player), c.Item) >= c.Value,
        _ => false,
    };
    internal static bool Met(GameDataManager data, PlayerProfile player, IReadOnlyList<StoreCondition> all) => all.All(c => Met(data, player, c));
    static long Sold(PlayerStore store, string item) => store.Sales.Where(s => Same(s.Key.Split('#')[0], item)).Sum(s => s.Value);

    /// <summary>Dishes whose conditions are met become known by themselves.</summary>
    static PlayerProfile Unlock(GameDataManager data, PlayerProfile player, List<Outgoing>? messages)
    {
        var known = Dishes(data, player);
        var fresh = data.Store.Items.Values.Where(i => !known.ContainsKey(i.Id) && Met(data, player, i.Unlock)).ToList();
        if (fresh.Count == 0) return player;
        var levels = new Dictionary<string, int>(Of(player).Levels);
        foreach (var item in fresh) levels[item.Id] = 1;
        messages?.Add(OpActivitySystem.HottaMessage(ReplyFn, Unlocked));
        return With(player, Of(player) with { Levels = levels });
    }

    // --- what is sold in a minute

    sealed record Rate(StoreItemInfo Item, int Level, double Units, double Price, double Plain, double Use, double Income);

    static StoreVane? VaneAt(GameDataManager data, PlayerProfile player, DateTime time) =>
        Level(data, player) < data.Store.VaneLevel ? null : data.Store.Vanes.FirstOrDefault(v => time >= v.Start && time < v.End);

    public static string VaneOf(GameDataManager data, PlayerProfile player, DateTimeOffset time) => VaneAt(data, player, time.UtcDateTime)?.Id ?? "";

    static IEnumerable<(PlayerCharacter Who, List<StoreEffect> Effects)> Working(GameDataManager data, PlayerProfile player)
    {
        foreach (string id in Of(player).Brands.SelectMany(b => new[] { b.First, b.Second }).Where(e => e.Length > 0))
            if (player.Characters?.FirstOrDefault(c => c.CharacterId == id) is { } who)
                yield return (who, [.. (who.Abilities ?? []).Where(a => a.Value > 0 && PlayerCharacter.IsCityAbility(a.Key))
                    .SelectMany(a => (data.Store.Effects.GetValueOrDefault(a.Key) ?? []).Where(e => e.Level <= a.Value))]);
    }

    /// <summary>All working employees, the furniture, the stores and the weathervane count for each dish.</summary>
    static List<Rate> Rates(GameDataManager data, PlayerProfile player, StoreVane? vane)
    {
        var t = data.Store;
        var store = Of(player);
        var known = Dishes(data, player);
        var dishes = store.Brands.Where(b => b.Item.Length > 0).Select(b => t.Items.GetValueOrDefault(b.Item)).OfType<StoreItemInfo>().ToList();
        var entries = dishes.SelectMany(d => d.Entries).GroupBy(e => e).ToDictionary(g => g.Key, g => g.Count());
        var effects = Working(data, player).SelectMany(w => w.Effects).ToList();
        var common = store.Brands.SelectMany(b => t.Brands.GetValueOrDefault(b.Id)?.Bonuses ?? [])
            .Concat(store.Fitments.Select(f => t.Pieces.GetValueOrDefault(f.Item).Bonus).OfType<StoreBonus>()).ToList();
        List<Rate> Compute(bool talents) => [.. dishes.Select(item =>
        {
            int level = known.GetValueOrDefault(item.Id, 1);
            var row = item.Levels.FirstOrDefault(l => l.Level == level) ?? item.Levels[^1];
            var sum = new double[17];
            double least = 0;
            void Add(StoreBonus b, double times = 1) { if (b.Property == WillLeast) least = Math.Max(least, b.Value * times); else if (b.Property < sum.Length) sum[b.Property] += b.Value * times; }
            foreach (var bonus in common) Add(bonus);
            if (row.Bonus is { } own) Add(own);
            if (vane is not null && vane.Items.Contains(item.Id, StringComparer.OrdinalIgnoreCase)) foreach (var bonus in vane.Bonuses) Add(bonus);
            foreach (var e in talents ? effects : [])
            {
                int most = entries.Count == 0 ? 0 : entries.Values.Max(), same = entries.GetValueOrDefault(e.Entry);
                double times = e.ItemLevel > 0 ? level >= e.ItemLevel ? 1 : 0 : e.Kind switch
                {
                    "FixedEntry" => item.Entries.Contains(e.Entry) ? 1 : 0,
                    "RandomRepeatEntry" => most >= e.Count ? 1 : 0,
                    "FixedRepeatEntry" => same >= e.Count ? 1 : 0,
                    "NotRepeatEntry" => entries.Count >= e.Count ? entries.Count : 0,
                    "MaxRepeatEntry" => most >= e.Count ? most : 0,
                    "FixedEntry_Single" => same,
                    _ => 1,
                };
                if (times > 0) Add(e.Bonus, times);
            }
            double will = Math.Max(least, (sum[WillBase] + sum[WillExtra]) * (1 + sum[WillRate]));
            double units = (sum[FlowBase] / 60 * (1 + sum[FlowRate]) + sum[FlowExtra]) * 0.01 * will;
            return new Rate(item, level, Math.Max(0, units), Math.Max(0, (row.Price + sum[PriceBase]) * (1 + sum[PriceRate]) + sum[PriceExtra]), row.Price, Math.Max(0, 1 - sum[Saving]), 1 + sum[Income]);
        })];
        return Compute(true);
    }

    /// <summary>Furniture makes the stores known: the highest step reached in each one, all together.</summary>
    internal static double Popularity(GameDataManager data, PlayerStore store) => store.Brands.Sum(b =>
    {
        int points = store.Fitments.Where(f => f.Brand == b.Id).Sum(f => data.Store.Pieces.GetValueOrDefault(f.Item).Popularity);
        return (data.Store.Popularity.GetValueOrDefault(b.Id) ?? []).Where(p => points >= p.Popularity).Select(p => p.Bonus).DefaultIfEmpty(0).Max();
    });

    static double GoodsPrice(GameDataManager data, string item) => Offers(data).GetValueOrDefault(item);
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GameDataManager, Dictionary<string, double>> _offers = [];
    /// <summary>The cheapest price in fons of each good; the materials have one in every shop.</summary>
    static Dictionary<string, double> Offers(GameDataManager data) => _offers.GetValue(data, d => d.Progression.Goods.Values
        .Where(g => Same(g.CurrencyId, Coin) && g.BasePrice > 0 && g.ItemAmount > 0).GroupBy(g => g.ItemId, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.Min(x => (double)x.BasePrice / x.ItemAmount), StringComparer.OrdinalIgnoreCase));

    /// <summary>Every whole minute since the last one sells, until the stores have been without their owner for three days.</summary>
    public static PlayerProfile Advance(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        var store = Of(player);
        if (store.Brands.Count == 0 || store.Last == 0) return player;
        long limit = store.Started + data.Store.MaxMinutes * TimeSpan.TicksPerMinute, last = store.Last;
        if (last + TimeSpan.TicksPerMinute > now.UtcTicks || last >= limit) return player;
        var vane = VaneAt(data, player, new DateTime(last, DateTimeKind.Utc));
        var rates = Rates(data, player, vane);
        double popularity = Popularity(data, store), money = store.Decimals;
        long whole = store.Income;
        bool restock = store.Restock && Level(data, player) >= data.Store.RestockLevel;
        var stock = new Dictionary<string, double>(store.Stock);
        var part = new Dictionary<string, double>(store.Part);
        var sales = new Dictionary<string, long>(store.Sales);
        var sold = new Dictionary<string, double>(store.Log.Sold);
        var used = new Dictionary<string, double>(store.Log.Used);
        double income = store.Log.Income, talent = store.Log.Talent;
        while (last + TimeSpan.TicksPerMinute <= now.UtcTicks && last < limit)
        {
            last += TimeSpan.TicksPerMinute;
            if (VaneAt(data, player, new DateTime(last, DateTimeKind.Utc)) is var today && today?.Id != vane?.Id) rates = Rates(data, player, vane = today);
            double minute = 0;
            foreach (var rate in rates)
            {
                double units = part.GetValueOrDefault(rate.Item.Id) + rate.Units;
                for (; units >= 1; units--)
                {
                    double bought = 0;
                    var need = rate.Item.Materials.Select(m => (m.Item, Amount: m.Amount * rate.Use)).ToList();
                    if (need.Any(n => stock.GetValueOrDefault(n.Item) < n.Amount))
                    {
                        if (!restock) continue; // the customer leaves
                        foreach (var n in need.Where(n => stock.GetValueOrDefault(n.Item) < n.Amount))
                        {
                            bought += GoodsPrice(data, n.Item) * n.Amount * n.Amount; // squared in the game itself, and so in the income of the official account
                            stock[n.Item] = stock.GetValueOrDefault(n.Item) + n.Amount;
                        }
                    }
                    foreach (var n in need)
                    {
                        stock[n.Item] -= n.Amount;
                        used[n.Item] = used.GetValueOrDefault(n.Item) + n.Amount;
                    }
                    double gain = Math.Max(0, rate.Price * rate.Income - bought);
                    minute += gain;
                    income += Math.Min(gain, rate.Plain);
                    talent += Math.Max(0, gain - rate.Plain);
                    sold[rate.Item.Id] = sold.GetValueOrDefault(rate.Item.Id) + 1;
                    string key = $"{rate.Item.Id}#{rate.Level}";
                    sales[key] = sales.GetValueOrDefault(key) + 1;
                }
                part[rate.Item.Id] = units;
            }
            money += minute * (1 + popularity);
            whole += (long)money;
            money -= (long)money;
        }
        return With(player, store with { Last = last, Income = whole, Decimals = money, Stock = stock, Part = part, Sales = sales, Log = new StoreLog(income, talent, sold, used) });
    }

    /// <summary>State at the moment: the money of the last minutes, the weathervane of the day, new dishes and what happens in the stores.</summary>
    /// <param name="login">What was happening goes away once its time is over.</param>
    public static PlayerProfile Refresh(GameDataManager data, PlayerProfile player, DateTimeOffset now, Random random, List<Outgoing>? messages = null, bool login = false)
    {
        if (Of(player).Brands.Count == 0) return player;
        player = Unlock(data, Advance(data, player, now), messages);
        var store = Of(player);
        string vane = VaneAt(data, player, now.UtcDateTime)?.Id ?? "";
        var events = store.Events.Select(e => login && e.Attended == 0 ? e with { Attended = 1 } : e).Where(e => e.Attended == 0 || e.Until > now.UtcTicks).ToList();
        foreach (var brand in store.Brands)
        {
            if (data.Store.Intervals.Count == 0 || events.Any(e => e.Brand == brand.Id)) continue;
            // Deduced: the game draws one of ten timetables for each store; here it depends on the store and the day.
            var hours = data.Store.Intervals[(int)((long.Parse(brand.Id) + now.UtcTicks / TimeSpan.TicksPerDay) % data.Store.Intervals.Count)];
            if (login || !hours.Contains(new TimeSpan(now.UtcDateTime.Hour, now.UtcDateTime.Minute, 0))) continue;
            string id = StoreOnlineSystem.Draw([.. data.Store.Events.Select(e => (e.Key, e.Value.Weight))], random);
            if (id.Length > 0) events.Add(new StoreEvent(brand.Id, id, now.UtcTicks + data.Store.Events[id].Seconds * TimeSpan.TicksPerSecond));
        }
        return vane == store.Vane && events.SequenceEqual(store.Events) ? player : With(player, store with { Vane = vane, Events = events });
    }

    /// <summary>What passes in a minute, for the players in the world.</summary>
    public static Outcome? Tick(GameDataManager data, PlayerProfile player, DateTimeOffset now, Random random)
    {
        var messages = new List<Outgoing>();
        var after = Refresh(data, player, now, random, messages);
        if (ReferenceEquals(after, player)) return null;
        return new Outcome(after, $"stores: {Of(after).Income} fons to take", messages);
    }

    // --- records

    public static List<RecordValue[]>? Rows(string table, PlayerProfile player, GameDataManager? data)
    {
        if (!Tables.Contains(table)) return null;
        var store = Of(player);
        static RecordValue W(string s) => RecordValue.Wide(s);
        static RecordValue F(double v) => RecordValue.Single((float)v);
        return table switch
        {
            BrandsTable => [.. store.Brands.Select(b => new[] { W(b.Id), W(b.First), W(b.Second), W(b.Item) })],
            IncomeTable => store.Brands.Count == 0 ? [] : [[W("StoreBrandIncomeID"), RecordValue.Long(store.Income), F(store.Decimals), RecordValue.Long(ServerTime.Local(store.Collected)), RecordValue.Long(ServerTime.Local(store.Started)), RecordValue.Long(ServerTime.Local(store.Last))]],
            StockTable => [.. store.Stock.Select(s => new[] { W(s.Key), F(s.Value) })],
            ItemsTable => data is null ? [] : [.. Dishes(data, player).Select(i => new[] { W(i.Key), (RecordValue)i.Value })],
            PropertyTable => [[F(0), W("StoreBrandCommonID"), .. Enumerable.Range(PriceBase, 13).Select(p => F(data is null ? 0 : store.Brands.SelectMany(b => data.Store.Brands.GetValueOrDefault(b.Id)?.Bonuses ?? []).Where(b => b.Property == p).Sum(b => b.Value)))]],
            SalesTable => [.. store.Sales.Select(s => new[] { W(s.Key), RecordValue.Long(s.Value), int.Parse(s.Key.Split('#')[1]) })],
            EventsTable => [.. store.Events.Select(e => new[] { W(e.Brand), W(e.Id), RecordValue.Long(ServerTime.Local(e.Until)), e.Attended })],
            _ => [.. store.Fitments.Select(f => new[] { W($"{f.Brand}_{f.Fitment}"), W(f.Brand), W(f.Fitment), W(f.Item) })],
        };
    }

    // --- requests

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, DateTimeOffset now, Random random)
    {
        if (channel != 4) return null;
        if (function == GuideFn) return Guided(data, player, args.Int32(), args.VarList(), random);
        if (function != RequestFn) return null;
        var (type, values) = args.HottaMessage();
        if (type is >= StoreOnlineSystem.FirstRequest and not RestockRequest) return Outcome.Refuse($"store message {type} is only for the open store");
        string Word(int i) => i < values.Count ? values[i].Word is "None" ? "" : values[i].Word : throw new InvalidDataException($"store message {type} without value {i}");
        long Number(int i) => i < values.Count ? values[i].Number : throw new InvalidDataException($"store message {type} without value {i}");
        var messages = new List<Outgoing>();
        player = Refresh(data, player, now, random, messages);
        var store = Of(player);
        var t = data.Store;
        switch (type)
        {
            case 14: return Open(data, player, Word(0), now, random, messages);
            case 15: return Raise(data, player, Word(0), random, messages);
            case 17: return Collect(data, player, now, random, messages);
            case 18: // the first free place
            {
                string id = Word(0);
                if (!t.Employees.Contains(id) || (player.Characters ?? []).All(c => c.CharacterId != id)) return Outcome.Refuse($"employee {id} is not in the account");
                if (store.Brands.Any(b => b.First == id || b.Second == id)) return Outcome.Refuse($"employee {id} works already");
                if (store.Brands.FirstOrDefault(b => b.First.Length == 0 || b.Second.Length == 0) is not { } free) return Outcome.Refuse("no free place for an employee");
                var next = Count(Replace(store, free.First.Length == 0 ? free with { First = id } : free with { Second = id }), "EquipEmployee");
                return Report(data, With(player, next), $"employee {id} in store {free.Id}", messages, random, ("ONBOARD_EMPLOYEE", 1, []));
            }
            case 19:
            {
                string id = Word(0);
                if (id.Length == 0 || store.Brands.FirstOrDefault(b => b.First == id || b.Second == id) is not { } brand) return Outcome.Refuse($"employee {id} does not work");
                messages.Add(OpActivitySystem.HottaMessage(ReplyFn, EmployeesChanged, Wrapper.Bool(false)));
                return new Outcome(With(player, Replace(store, brand.First == id ? brand with { First = "" } : brand with { Second = "" })), $"employee {id} leaves store {brand.Id}", messages);
            }
            case 20:
            {
                string id = Word(0);
                if (!Dishes(data, player).TryGetValue(id, out _) || t.Special.Contains(id, StringComparer.OrdinalIgnoreCase)) return Outcome.Refuse($"dish {id} is locked");
                if (store.Brands.Any(b => Same(b.Item, id))) return Outcome.Refuse($"dish {id} is on the menu already");
                if (store.Brands.FirstOrDefault(b => b.Item.Length == 0) is not { } free) return Outcome.Refuse("no free place for a dish");
                var next = Count(Replace(store, free with { Item = t.Items[id].Id }), "EquipFood");
                return Report(data, With(player, Note(next, "Menu", t.Items[id].Id)), $"dish {id} in store {free.Id}", messages, random, ("SERVE_ORDER", 1, []));
            }
            case 21:
            {
                string id = Word(0);
                if (id.Length == 0 || store.Brands.FirstOrDefault(b => Same(b.Item, id)) is not { } brand) return Outcome.Refuse($"dish {id} is not on the menu");
                return new Outcome(With(player, Replace(store, brand with { Item = "" })), $"dish {id} leaves store {brand.Id}", messages);
            }
            case 22:
            {
                string brand = Word(0), id = Word(1);
                if (store.Events.All(e => e.Brand != brand || e.Id != id)) return Outcome.Refuse($"nothing like {id} happens in store {brand}");
                return new Outcome(With(player, store with { Events = [.. store.Events.Where(e => e.Brand != brand || e.Id != id)] }), $"{id} attended in store {brand}", messages);
            }
            case 24: return Prepare(data, player, (int)Number(0), messages);
            case 25: return Store(data, player, messages);
            case 26:
            {
                if (store.Missing.Count == 0) return Outcome.Refuse("no material is missing");
                var (goods, delivery) = Price(data, player);
                messages.Add(OpActivitySystem.HottaMessage(ReplyFn, Cost, Wrapper.Int32(goods), Wrapper.Int32(delivery)));
                return new Outcome(player, $"missing materials: {goods} and {delivery} fons", messages);
            }
            case 27: return Buy(data, player, messages);
            case 28:
                messages.Add(OpActivitySystem.HottaMessage(ReplyFn, Cleared));
                return new Outcome(With(player, store with { Ready = [], Missing = [] }), "materials not stored", messages);
            case 29: return Decorate(data, player, Word(0), Word(1), Word(2), messages);
            case RestockRequest:
            {
                if (Level(data, player) < t.RestockLevel) return Outcome.Refuse($"restocking opens at manager level {t.RestockLevel}");
                bool on = values.Count > 0 ? values[0].Number != 0 : !store.Restock;
                messages.Add(EventSystem.Property(("IsAutoReplenishment", w => w.WriteBit(on))));
                return new Outcome(With(player, store with { Restock = on }), $"automatic restocking {(on ? "on" : "off")}", messages);
            }
            case 16 or 23: return new Outcome(player, $"store message {type}", messages); // the game does nothing with one, and tells the other to its guests
            default: return Outcome.Refuse($"store message {type} is not known");
        }
    }
    const int RestockRequest = 48;

    static PlayerStore Replace(PlayerStore store, StoreBrand brand) => store with { Brands = [.. store.Brands.Select(b => b.Id == brand.Id ? brand : b)] };
    static PlayerStore Note(PlayerStore store, string kind, string id) => store.Changed.GetValueOrDefault(kind)?.Contains(id) == true ? store
        : store with { Changed = Put(store.Changed, kind, (IReadOnlyList<string>)[.. store.Changed.GetValueOrDefault(kind) ?? [], id]) };

    static Outcome Report(GameDataManager data, PlayerProfile player, string what, List<Outgoing> messages, Random random, (string Type, int Amount, string[] What) done)
    {
        if (done.Type == "ONBOARD_EMPLOYEE") messages.Add(OpActivitySystem.HottaMessage(ReplyFn, EmployeesChanged, Wrapper.Bool(true)));
        if (QuestSystem.Report(data, player, done.Type, done.Amount, random, what: done.What.Length > 0 ? done.What : null) is { Player: { } reported } step)
        {
            player = reported;
            messages.AddRange(step.Messages);
        }
        messages.Add(Guide(data, player));
        return new Outcome(player, what, messages);
    }

    static Outcome Open(GameDataManager data, PlayerProfile player, string id, DateTimeOffset now, Random random, List<Outgoing> messages)
    {
        var store = Of(player);
        if (!data.Store.Brands.TryGetValue(id, out var brand)) return Outcome.Refuse($"no store {id}");
        if (store.Brands.Any(b => b.Id == id)) return Outcome.Refuse($"store {id} is open already");
        if (brand.Unlock is { } unlock && !Met(data, player, unlock)) return Outcome.Refuse($"store {id}: {unlock.Type} {unlock.Value}");
        if (RewardSystem.Spend(player, [new RewardSystem.Reward(Coin, brand.Price)]) is not { } paid) return Outcome.Poor($"store {id} costs {brand.Price} fons");
        var fitments = data.Store.Fitments.Values.Where(f => f.Brands.Contains(id)).Select(f => new StoreFitment(id, f.Id, f.Default));
        store = store with { Brands = [.. store.Brands, new StoreBrand(id)], Fitments = [.. store.Fitments, .. fitments] };
        if (store.Last == 0) store = store with { Last = now.UtcTicks, Started = now.UtcTicks, Collected = now.UtcTicks };
        var after = Unlock(data, With(paid, store), messages);
        ProgressionSystem.AddStacks(messages, player, after, OpenReason);
        messages.Add(OpActivitySystem.HottaMessage(ReplyFn, Opened, Wrapper.Name(id), Wrapper.Bool(true)));
        return Report(data, after, $"store {id} opened for {brand.Price} fons", messages, random, ("STORE_OPEN", 1, [id]));
    }

    static Outcome Raise(GameDataManager data, PlayerProfile player, string id, Random random, List<Outgoing> messages)
    {
        if (!Dishes(data, player).TryGetValue(id, out int level) || !data.Store.Items.TryGetValue(id, out var item)) return Outcome.Refuse($"dish {id} is locked");
        if (level >= item.Levels.Max(l => l.Level)) return Outcome.Refuse($"dish {id} has its last level");
        var row = item.Levels.FirstOrDefault(l => l.Level == level);
        if (row is null || !Met(data, player, row.Conditions)) return Outcome.Refuse($"dish {id}: level {level} asks for more");
        var paid = player;
        if (row.Cost.Count > 0)
        {
            if (RewardSystem.Spend(player, [.. row.Cost.Select(c => new RewardSystem.Reward(c.Item, c.Amount))]) is not { } spent) return Outcome.Refuse($"dish {id}: not enough materials");
            ProgressionSystem.AddStacks(messages, player, paid = spent, RaiseReason);
        }
        var after = With(paid, Of(paid) with { Levels = Put(Of(paid).Levels, item.Id, level + 1) });
        messages.Add(OpActivitySystem.HottaMessage(ReplyFn, ItemRaised, Wrapper.Name(item.Id), Wrapper.Int32(level + 1)));
        messages.Add(Guide(data, after));
        return new Outcome(after, $"dish {id} level {level + 1}", messages);
    }

    static Outcome Collect(GameDataManager data, PlayerProfile player, DateTimeOffset now, Random random, List<Outgoing> messages)
    {
        var store = Of(player);
        long amount = (long)(store.Income * (1 + Popularity(data, store)));
        if (amount <= 0) return Outcome.Refuse("the stores have no money yet");
        int before = Level(data, player), most = data.Store.Levels.Values.Sum();
        double rate = Working(data, player).SelectMany(w => w.Effects).Where(e => e.Bonus.Property == Experience).Sum(e => e.Bonus.Value);
        int exp = (int)Math.Min(most - store.Exp, (long)(amount * (1 + rate)));
        messages.Add(OpActivitySystem.HottaMessage(ReplyFn, Collected, Log(store.Log, exp)));
        store = AtLeast(Count(Count(store, "GetAward"), "Money", amount), "Money", 0) with
        {
            Income = 0, Collected = now.UtcTicks, Started = now.UtcTicks, Last = now.UtcTicks, Exp = store.Exp + exp, Log = StoreLog.Empty,
        };
        var after = Unlock(data, RewardSystem.Apply(data, With(player, store), [new RewardSystem.Reward(Coin, amount)]), messages);
        after = With(after, Of(after) with { Vane = VaneAt(data, after, now.UtcDateTime)?.Id ?? "" });
        ProgressionSystem.AddStacks(messages, player, after, IncomeReason);
        int level = Level(data, after);
        return Report(data, after, $"{amount} fons of the stores, manager level {before}{(level > before ? $" -> {level}" : "")}", messages, random, ("RECEIVE_PROFIT", 1, []));
    }

    internal static Wrapper Log(StoreLog log, int exp)
    {
        static byte[] Amounts(IReadOnlyDictionary<string, double> all) => all.Aggregate(new Bytes().Int(all.Count), (b, a) =>
            b.Name("ItemID", a.Key).Tag("ItemCount", new Bytes().Float((float)a.Value), "FloatProperty", 0).Text("None")).ToArray();
        return new(38, new Bytes().Float((float)log.Income).Float(0).Float((float)log.Talent).Int(exp).Raw(Amounts(log.Sold)).Raw(Amounts(log.Used)).ToArray(), "FStoreBrandSellLog");
    }

    // --- materials

    static long Bag(PlayerProfile player, string item) => (player.Items ?? []).Where(i => Same(i.ItemId, item)).Sum(i => i.Amount);
    static int Whole(double amount) => (int)Math.Ceiling(amount - 1e-4);

    /// <summary>What the dishes on the menu need for some hours and the store lacks: from the bag, and the rest is offered for sale.</summary>
    static Outcome Prepare(GameDataManager data, PlayerProfile player, int key, List<Outgoing> messages)
    {
        if (!data.Store.StorageHours.TryGetValue(key, out int hours)) return Outcome.Refuse($"no storage time {key}");
        var store = Of(player);
        var ready = new List<StoreAmount>();
        var missing = new List<StoreAmount>();
        var needs = Rates(data, player, VaneAt(data, player, DateTime.UtcNow)).SelectMany(r => r.Item.Materials.Select(m => (m.Item, Amount: r.Units * hours * 60 * m.Amount * r.Use)))
            .GroupBy(m => m.Item).Select(g => (Item: g.Key, Amount: g.Sum(x => x.Amount) - store.Stock.GetValueOrDefault(g.Key)));
        foreach (var (item, amount) in needs)
        {
            if (Whole(amount) <= 0) continue;
            long has = Bag(player, item);
            if (has > 0) ready.Add(new StoreAmount(item, Math.Min(has, Whole(amount))));
            if (has < Whole(amount)) missing.Add(new StoreAmount(item, Whole(amount) - has));
        }
        if (ready.Count + missing.Count == 0) return Outcome.Refuse("the stores have enough materials");
        player = With(player, store with { Ready = ready, Missing = missing });
        if (missing.Count == 0) return Store(data, player, messages, StoredReason);
        messages.Add(OpActivitySystem.HottaMessage(ReplyFn, Missing, new Wrapper(36, missing.Aggregate(new Bytes().Int(missing.Count), (b, m) => b.Text(m.Item).Float((float)m.Amount)).ToArray(), "FStoreComplementItemData")));
        return new Outcome(player, $"{missing.Count} materials are missing for {hours} hours", messages);
    }

    /// <summary>Moves what was prepared, as far as the bag has it.</summary>
    static Outcome Store(GameDataManager data, PlayerProfile player, List<Outgoing> messages, int reason = StoredOrder)
    {
        var store = Of(player);
        var move = store.Ready.Concat(store.Missing).GroupBy(m => m.Item).Select(g => new RewardSystem.Reward(g.Key, Math.Min(Bag(player, g.Key), Whole(g.Sum(x => x.Amount))))).Where(m => m.Amount > 0).ToList();
        if (move.Count == 0 && store.Missing.Count + store.Ready.Count == 0) return Outcome.Refuse("no materials were prepared");
        var paid = move.Count == 0 ? player : RewardSystem.Spend(player, move)!;
        var stock = new Dictionary<string, double>(store.Stock);
        foreach (var (item, amount) in move) stock[item] = stock.GetValueOrDefault(item) + amount;
        var after = With(paid, (move.Count > 0 ? Count(store, "Replenishment") : store) with { Stock = stock, Ready = [], Missing = [] });
        ProgressionSystem.AddStacks(messages, player, after, reason);
        messages.Add(OpActivitySystem.HottaMessage(ReplyFn, Stored));
        messages.Add(Guide(data, after));
        return new Outcome(after, $"{move.Count} materials stored", messages);
    }

    static (int Goods, int Delivery) Price(GameDataManager data, PlayerProfile player)
    {
        double goods = Of(player).Missing.Sum(m => Whole(m.Amount) * GoodsPrice(data, m.Item));
        return ((int)Math.Ceiling(goods), (int)Math.Ceiling(goods * data.Store.Delivery.GetValueOrDefault(Level(data, player))));
    }

    static Outcome Buy(GameDataManager data, PlayerProfile player, List<Outgoing> messages)
    {
        var store = Of(player);
        if (store.Missing.Count == 0) return Outcome.Refuse("no material is missing");
        if (store.Missing.FirstOrDefault(m => GoodsPrice(data, m.Item) <= 0) is { } unknown) return Outcome.Refuse($"{unknown.Item} is not for sale");
        var (goods, delivery) = Price(data, player);
        if (RewardSystem.Spend(player, [new RewardSystem.Reward(Coin, goods + delivery)]) is not { } paid) return Outcome.Poor($"the materials cost {goods + delivery} fons");
        ProgressionSystem.AddStacks(messages, player, paid, delivery > 0 ? DeliveryPaid : GoodsPaid);
        var own = store.Ready.Select(m => new RewardSystem.Reward(m.Item, Math.Min(Bag(paid, m.Item), Whole(m.Amount)))).Where(m => m.Amount > 0).ToList();
        var moved = own.Count == 0 ? paid : RewardSystem.Spend(paid, own)!;
        ProgressionSystem.AddStacks(messages, paid, moved, StoredOrder);
        var stock = new Dictionary<string, double>(store.Stock);
        foreach (var (item, amount) in own.Select(m => (m.ItemId, (double)m.Amount)).Concat(store.Missing.Select(m => (m.Item, (double)Whole(m.Amount))))) stock[item] = stock.GetValueOrDefault(item) + amount;
        var after = With(moved, Count(store, "Replenishment") with { Stock = stock, Ready = [], Missing = [] });
        messages.Add(OpActivitySystem.HottaMessage(ReplyFn, Cleared));
        messages.Add(Guide(data, after));
        return new Outcome(after, $"materials bought for {goods} fons and {delivery} of delivery", messages);
    }

    static Outcome Decorate(GameDataManager data, PlayerProfile player, string brand, string fitment, string item, List<Outgoing> messages)
    {
        var store = Of(player);
        if (!data.Store.Fitments.TryGetValue(fitment, out var place) || store.Fitments.FirstOrDefault(f => f.Brand == brand && Same(f.Fitment, fitment)) is not { } now) return Outcome.Refuse($"store {brand} has no place {fitment}");
        if (item.Length == 0) item = "None";
        if (Same(now.Item, item)) return Outcome.Refuse($"{item} is there already");
        if (item != "None" && !place.Items.Contains(item, StringComparer.OrdinalIgnoreCase)) return Outcome.Refuse($"{item} does not go in {fitment}");
        if (item == "None" && place.Default != "None") item = place.Default;
        var after = player;
        if (!Same(item, "None") && !Same(item, place.Default))
        {
            if (RewardSystem.Spend(after, [new RewardSystem.Reward(item, 1)]) is not { } taken) return Outcome.Refuse($"the bag has no {item}");
            after = taken;
        }
        if (!Same(now.Item, "None") && !Same(now.Item, place.Default)) after = RewardSystem.Apply(data, after, [new RewardSystem.Reward(now.Item, 1)]);
        string kind = place.Kind.Contains("Table") ? "Table" : place.Kind.Contains("Draw") || place.Kind.Contains("Mural") ? "Mural" : fitment.StartsWith("Draw", StringComparison.OrdinalIgnoreCase) ? "Mural" : "Ornament";
        store = store with { Fitments = [.. store.Fitments.Select(f => ReferenceEquals(f, now) ? f with { Item = item } : f)] };
        if (item != "None") store = Note(store, kind, item);
        after = With(after, store);
        ProgressionSystem.AddStacks(messages, player, after, FurnitureBack);
        messages.Add(Guide(data, after));
        return new Outcome(after, $"store {brand}: {item} in {fitment}", messages);
    }

    // --- guide

    static List<(string Ability, int Level)> Skills(GameDataManager data, PlayerProfile player) => [.. (player.Characters ?? []).SelectMany(c => c.Abilities ?? [])
        .Where(a => a.Value > 0 && data.Store.Effects.ContainsKey(a.Key)).Select(a => (a.Key, a.Value))];

    static bool Reached(GameDataManager data, PlayerProfile player, StoreGuideTask task)
    {
        var store = Of(player);
        long Counter(string key) => store.Guide.GetValueOrDefault(key);
        int Listed(string kind) => store.Changed.GetValueOrDefault(kind)?.Count ?? 0;
        return task.Count <= task.Type switch
        {
            "GrandTotalMoney" => Counter("Money"),
            "RoleStoreSkillComes" => Skills(data, player).Count(s => s.Level >= task.Level),
            "OpenNewStore" => store.Brands.Count,
            // Deduced: the dish was put on the menu.
            "OfflineStoreBrandItemID" => store.Changed.GetValueOrDefault("Menu")?.Contains(task.Item, StringComparer.OrdinalIgnoreCase) == true || Sold(store, task.Item) > 0 ? 1 : 0,
            "GreengrocerCount" => Sold(store, task.Item),
            "ReqLevelGreengrocerCount" => store.Sales.Where(s => s.Key.Split('#') is [var item, var level] && Same(item, task.Item) && int.Parse(level) >= task.Level).Sum(s => s.Value),
            "ChangeTablesOrChair" => Listed("Table"),
            "ChangeLayoutOrnaments" => Listed("Ornament"),
            "ChangeLayoutMural" => Listed("Mural"),
            "StoreBrandOnlineGrandTotalStar" => StoreOnlineSystem.Stars(data, store),
            "GrandTotalConsumeStamina" => (EventSystem.Of(player).Staminas ?? []).Sum(s => (long)s.Consumed),
            _ => Counter(task.Type),
        };
    }

    /// <summary>ClientGuideStoreBrandRPC: every counter, the chapters whose reward was taken and the tasks.</summary>
    public static StateRpc Guide(GameDataManager data, PlayerProfile player)
    {
        var store = Of(player);
        int Counter(string key) => (int)Math.Min(int.MaxValue, store.Guide.GetValueOrDefault(key));
        var values = new List<object>();
        void Names(string kind) { var all = store.Changed.GetValueOrDefault(kind) ?? []; values.Add(all.Count); values.AddRange(all); }
        void Pairs(IReadOnlyList<(string Name, int Value)> all) { values.Add(all.Count); foreach (var (name, value) in all) { values.Add(name); values.Add(value); } }
        var skills = Skills(data, player);
        var raised = store.Levels.Where(l => l.Value > 1).Select(l => (l.Key, l.Value)).ToList();
        values.AddRange([Counter("EquipFood"), Counter("EquipEmployee"), Counter("GetAward"), Counter("Replenishment"), skills.Sum(s => s.Level),
            store.Levels.Sum(l => l.Value - 1) + store.Levels.Keys.Count(k => data.Store.Items.GetValueOrDefault(k)?.Default != true), 0, Counter("Money"), store.Brands.Count]);
        Names("Table"); Names("Ornament"); Names("Mural");
        values.Add(store.Brands.Count == 0 ? 0 : Dishes(data, player).Count);
        Pairs(skills); Pairs(raised); Pairs([]);
        values.AddRange([Counter("StoreBrandOnlinePassage"), Counter("StoreBrandOnlinePassageWithFullCombo"), Counter("SingleStoreBrandOnlineHighestMoney"), StoreOnlineSystem.Stars(data, store)]);
        Pairs([.. (EventSystem.Of(player).Staminas ?? []).Where(s => s.Consumed > 0).Select(s => (s.Name, s.Consumed))]);
        int chapters = store.Awards.GetValueOrDefault(-1);
        values.AddRange([Counter("EquipEmployeePassage"), chapters, chapters]);
        var tasks = store.Awards.Where(a => a.Key >= 0).OrderBy(a => a.Key).ToList();
        values.Add(tasks.Count);
        foreach (var (chapter, bits) in tasks) { values.Add(chapter); values.Add(bits); }
        return new StateRpc(GuideReply, w => w.Int32(4).VarList([.. values]));
    }

    static Outcome Guided(GameDataManager data, PlayerProfile player, int type, List<object> values, Random random)
    {
        int Value(int i) => i < values.Count && values[i] is int n ? n : throw new InvalidDataException($"guide request {type} without value {i}");
        if (type == 0) return new Outcome(player, "guide of the stores", [Guide(data, player)]);
        if (type is not (1 or 3)) return Outcome.Refuse($"guide request {type} is not for players");
        if (!data.Store.Guide.TryGetValue(Value(0), out var chapter)) return Outcome.Refuse($"no chapter {Value(0)}");
        var store = Of(player);
        int taken = store.Awards.GetValueOrDefault(chapter.Index), chapters = store.Awards.GetValueOrDefault(-1);
        var drops = new List<string>();
        if (type == 1)
        {
            if ((chapters >> chapter.Index & 1) != 0) return Outcome.Refuse($"chapter {chapter.Index} was paid");
            if (!chapter.Tasks.All(t => Reached(data, player, t))) return Outcome.Refuse($"chapter {chapter.Index} is not finished");
            drops.Add(chapter.Drop);
            store = store with { Awards = Put(store.Awards, -1, chapters | 1 << chapter.Index) };
        }
        else
        {
            // One request pays every finished task of the chapter.
            for (int i = 0; i < chapter.Tasks.Count; i++)
                if ((taken >> i & 1) == 0 && Reached(data, player, chapter.Tasks[i])) { drops.Add(chapter.Tasks[i].Drop); taken |= 1 << i; }
            if (drops.Count == 0) return Outcome.Refuse($"chapter {chapter.Index} has nothing to pay");
            store = store with { Awards = Put(store.Awards, chapter.Index, taken) };
        }
        var rewards = new List<RewardSystem.Reward>();
        foreach (string drop in drops)
        {
            if (RewardSystem.Resolve(data, drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } content) return Outcome.Refuse($"unknown content {drop}");
            rewards.AddRange(content);
        }
        rewards = [.. rewards.GroupBy(r => r.ItemId, StringComparer.OrdinalIgnoreCase).Select(g => new RewardSystem.Reward(g.Key, g.Sum(r => r.Amount)))];
        var after = RewardSystem.Apply(data, With(player, store), rewards);
        var messages = new List<Outgoing> { ProgressionSystem.Popup(rewards) };
        ExplorationSystem.AddRoleExp(data, messages, player, after);
        ProgressionSystem.AddStacks(messages, player, after, type == 1 ? ChapterReason : TaskReason);
        messages.Add(Guide(data, after));
        return new Outcome(after, $"guide of the stores: {string.Join(", ", drops)}", messages);
    }

    const int RedPointHours = 24, PlentyOfUnits = 50; // IncomeHourRedpoint and StoreBrandSufficient of the game

    /// <summary>Marks of the store menu (0x8724ba0, 0x8724d70).</summary>
    public static IEnumerable<(string Type, string Message)> Marks(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        var store = Of(player);
        foreach (var brand in data.Store.Brands.Values)
            if (store.Brands.All(b => b.Id != brand.Id) && (brand.Unlock is null || Met(data, player, brand.Unlock))) yield return ("RedPoint.Menu.Tycoon.Store.StoreBrand", brand.Id);
        if (store.Brands.Count == 0) yield break;
        if (store.Income > 0 && now.UtcTicks > store.Collected + RedPointHours * TimeSpan.TicksPerHour) yield return ("RedPoint.Menu.Tycoon.Store.Receive", "Receive");
        if (!store.Restock && store.Brands.Where(b => b.Item.Length > 0).SelectMany(b => data.Store.Items.GetValueOrDefault(b.Item)?.Materials ?? []).Any(m => store.Stock.GetValueOrDefault(m.Item) <= m.Amount * PlentyOfUnits))
            yield return ("RedPoint.Menu.Tycoon.Store.StoreRepertory", "RepertoryNotEnough");
        foreach (var chapter in data.Store.Guide.Values)
        {
            int taken = store.Awards.GetValueOrDefault(chapter.Index);
            for (int i = 0; i < chapter.Tasks.Count; i++)
                if ((taken >> i & 1) == 0 && Reached(data, player, chapter.Tasks[i])) yield return ($"Redpoint.StoreBrand.GuideStoreBrand.{chapter.Index}.SingleAward", i.ToString());
        }
        if (Waits(data, player, true)) yield return ("Redpoint.StoreBrand.GuideStoreBrand.ChapterAward", "None");
    }

    /// <summary>A task or a chapter of the guide waits to be paid.</summary>
    public static bool Waits(GameDataManager data, PlayerProfile player, bool chapters)
    {
        var store = Of(player);
        if (store.Brands.Count == 0) return false;
        return data.Store.Guide.Values.Any(c => chapters
            ? (store.Awards.GetValueOrDefault(-1) >> c.Index & 1) == 0 && c.Tasks.All(t => Reached(data, player, t))
            : c.Tasks.Where((t, i) => (store.Awards.GetValueOrDefault(c.Index) >> i & 1) == 0 && Reached(data, player, t)).Any());
    }

    // --- login

    public static (string, Action<BitWriter>)[] Properties(GameDataManager data, PlayerProfile player)
    {
        var store = Of(player);
        return
        [
            ("ComplementItems", w =>
            {
                w.WriteUInt16((ushort)store.Missing.Count);
                foreach (var m in store.Missing) { RpcWriter.RawName(w, m.Item); w.WriteUInt32(BitConverter.SingleToUInt32Bits((float)m.Amount)); }
            }),
            StoreOnlineSystem.Challenges(store),
            ("IsAutoReplenishment", w => w.WriteBit(store.Restock)),
            StoreOnlineSystem.Received(store),
        ];
    }
}
