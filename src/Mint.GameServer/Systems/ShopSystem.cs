using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>Purchases with in-game currency (F-157): price, limit and balance always come from the server's tables.</summary>
internal static class ShopSystem
{
    public const int BuyFn = 849, QueryLimitsFn = 738, CommonFn = 614;
    const int ShopReason = 17, ForkListRequest = 175, ForkListReply = 172;
    /// <summary>Items that are not plain stacks of the bag.</summary>
    internal static readonly HashSet<string> Unsupported = ["FASHION", "VEHICLE_SKIN", "GLIDE", "GUN_SKIN", "CHARACTER"];

    /// <summary>Items of systems Mint does not have yet: selling them would only take the money.</summary>
    static readonly HashSet<string> Unusable = ["VEHICLE_SKIN", "GUN_SKIN", "CHARACTER"];
    const int ChargeFn = 600, ChargeReply = 244, GiftsFn = 736, GiftsReply = 462, SeenShopFn = 751, SeenGoodFn = 755;

    /// <summary>Why a good cannot be bought now, or null.</summary>
    internal static string? Unavailable(GameDataManager data, PlayerProfile player, GoodsInfo good, DateTimeOffset now)
    {
        if (good.RealMoney) return "it is sold for real money";
        if (!good.Sale.Contains(now)) return "it is not on sale on this date";
        if (good.UnlockId.Length > 0 && !FunctionUnlockSystem.UnlockedFunctions(data, player).Contains(good.UnlockId)) return $"{good.UnlockId} is not unlocked";
        foreach (var c in good.Conditions)
        {
            bool met = c.Type switch
            {
                "INVENTORY_ADD" => (player.Forks ?? []).Count(f => Same(f.ForkId, c.TargetId)) +
                    (player.Items ?? []).Where(i => Same(i.ItemId, c.TargetId)).Sum(i => i.Amount) >= Math.Max(1, c.Amount),
                "LimitBuyGoods" => data.Progression.Goods.TryGetValue(c.TargetId, out var other) && other.Limit > 0 && Bought(player, other, now) >= other.Limit,
                "TYCOON_LEVEL" => TycoonSystem.Level(player) >= c.Amount,
                "FISH_LEVEL" => FishingSystem.Of(player).Level >= c.Amount,
                _ => false, // tower
            };
            if (!met) return $"condition {c.Type} {c.TargetId} {c.Amount}";
        }
        return null;
    }

    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    static long Bought(PlayerProfile player, GoodsInfo good, DateTimeOffset now) => (player.Purchases ?? [])
        .FirstOrDefault(p => Same(p.GoodsId, good.Id) && p.PeriodStartUnixSeconds == PeriodStart(good.Refresh, now))?.Amount ?? 0;

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int function, RpcReader args, DateTimeOffset now, Random random)
    {
        if (function == QueryLimitsFn) return Limits(data, player, now);
        // First recharge and gifts of the web store: nobody pays in Mint. Without an answer those pages stay empty (F-232).
        if (function == ChargeFn) return new Outcome(player, "store: recharge page", [new StateRpc(ChargeReply, w => w.Default().Wrappers(new Wrapper(36, new byte[4], "FName")))]);
        if (function == GiftsFn) return new Outcome(player, "store: gift page", [new StateRpc(GiftsReply, w => w.EmptyArray())]);
        if (function is SeenShopFn or SeenGoodFn) return new Outcome(player, "store: news seen", []);
        if (function == CommonFn)
            // Fork list of the store: the official answer to both captured requests is an empty list (F-162).
            return args.HottaMessageType() == ForkListRequest ? new Outcome(player, "store Fork list", [new StateRpc(257, w => w.HottaNoNames(ForkListReply).Default())]) : null;
        if (function != BuyFn) return null;
        string shop = args.Name(), good = args.Name();
        long amount = args.Int64();
        bool popup = args.Bool(); // the city shop parameter that follows does not affect the price
        return Buy(data, player, shop, good, amount, popup, now, random);
    }

    static Outcome Buy(GameDataManager data, PlayerProfile player, string shop, string id, long amount, bool popup, DateTimeOffset now, Random random)
    {
        var t = data.Progression;
        if (!t.Goods.TryGetValue(id, out var good) || !good.ShopId.Equals(shop, StringComparison.OrdinalIgnoreCase))
            return Outcome.Refuse($"{id} is not sold in {shop}");
        if (Unavailable(data, player, good, now) is { } why) return Outcome.Refuse($"{id}: {why}");
        long price = good.PriceAt(now);
        if (amount < 1 || good.MaxPerPurchase > 0 && amount > good.MaxPerPurchase) return Outcome.Refuse($"amount {amount}");
        if (price < 0 || good.ItemAmount < 1 || !t.Items.TryGetValue(good.ItemId, out var item) || Unusable.Contains(item.Type) && !t.VehiclePaints.Contains(good.ItemId))
            return Outcome.Refuse($"{good.ItemId} is not supported yet");

        long period = PeriodStart(good.Refresh, now);
        var purchases = (player.Purchases ?? []).ToList();
        int index = purchases.FindIndex(p => p.GoodsId.Equals(good.Id, StringComparison.OrdinalIgnoreCase));
        long bought = index >= 0 && purchases[index].PeriodStartUnixSeconds == period ? purchases[index].Amount : 0;
        if (good.Limit > 0)
        {
            if (bought + amount > good.Limit) return Outcome.Refuse($"limit {bought}/{good.Limit}");
            var row = new PlayerPurchase(good.Id, bought + amount, period);
            if (index >= 0) purchases[index] = row; else purchases.Add(row);
        }

        var paid = player;
        if (price > 0 && (paid = RewardSystem.Spend(player, [new(good.CurrencyId, checked(price * amount))])) is null)
            return Outcome.Poor($"not enough {good.CurrencyId}");

        long units = checked(good.ItemAmount * amount);
        var shown = new RewardSystem.Reward(good.ItemId, units);
        var gained = new List<RewardSystem.Reward>();
        if (item.AutoUseDropId is { } drop)
        {
            for (long i = 0; i < units; i++)
            {
                if (RewardSystem.Resolve(data, drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } content)
                    return Outcome.Refuse($"{good.ItemId}: unknown content {drop}");
                gained.AddRange(content);
            }
        }
        else
        {
            if (CosmeticSystem.Hidden(data, good.ItemId) && (units > 1 || (player.Items ?? []).Any(i => Same(i.ItemId, good.ItemId))))
                return Outcome.Refuse($"{good.ItemId} is already owned");
            long owned = player.Items?.FirstOrDefault(i => i.ItemId.Equals(good.ItemId, StringComparison.OrdinalIgnoreCase))?.Amount ?? 0;
            if (item.Type != "FORK" && item.MaxAmount > 0 && owned + units > item.MaxAmount) return Outcome.Refuse($"{good.ItemId}: the bag is full");
            gained.Add(shown);
        }
        var after = RewardSystem.Apply(data, paid, gained) with { Purchases = purchases };

        if (t.Vehicles.TryGetValue(good.ItemId, out var key)) after = VehicleSystem.Bought(after, key.VehicleId);

        var messages = new List<Outgoing>();
        if (popup) messages.Add(ProgressionSystem.Popup([shown]));
        messages.Add(new StateRpc(436, w => w.Name(shop).Name(id).Int64(amount).Bool(popup)));
        ProgressionSystem.AddStacks(messages, player, after, ShopReason);
        var kinds = data.Progression.Vehicles.TryGetValue(good.ItemId, out var vehicle) ? new[] { vehicle.VehicleId, data.Tycoon.VehicleKinds.GetValueOrDefault(vehicle.VehicleId) ?? "" } : null;
        if (kinds is not null && good.CurrencyId.Equals("fons", StringComparison.OrdinalIgnoreCase) && price > 0) after = TycoonSystem.Add(after, HomeSystem.VehicleMoney, price * amount);
        after = Tell(data, after, good.ItemId, amount, messages, random, shop);
        return new Outcome(after, $"bought {units} x {good.ItemId} for {price * amount} {good.CurrencyId}", messages);
    }

    /// <summary>Tells the missions that ask to buy something; what the GM tool gives counts as bought too (E-95).</summary>
    public static PlayerProfile Tell(GameDataManager data, PlayerProfile player, string itemId, long amount, List<Outgoing> messages, Random random, string? shop = null)
    {
        string[]? kinds = data.Progression.Vehicles.TryGetValue(itemId, out var vehicle) ? [vehicle.VehicleId, data.Tycoon.VehicleKinds.GetValueOrDefault(vehicle.VehicleId) ?? ""] : null;
        foreach (var (type, what) in new[] { ("SHOP_BUY", shop is null ? new[] { itemId } : [itemId, shop]), ("VEHICLE_BUY", kinds) })
            if (what is not null && QuestSystem.Report(data, player, type, (int)Math.Min(amount, int.MaxValue), random, what: what) is { Player: { } reported } step)
            {
                player = reported;
                messages.AddRange(step.Messages);
            }
        return player;
    }

    /// <summary>ClientNortifyShopGoodsLimitBuyed: units already bought of each limited good (FGoodsNetData).</summary>
    static Outcome Limits(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        var bought = (player.Purchases ?? []).Where(p => data.Progression.Goods.TryGetValue(p.GoodsId, out var g) &&
            p.PeriodStartUnixSeconds == PeriodStart(g.Refresh, now)).ToList();
        var list = bought.Select(p => (p.GoodsId, p.Amount)).ToList();
        // The store draws its goods only after this answer, and asks again while its list is empty
        // (HTGame.exe RVA 0x9C58C7E): an account without purchases gets one limited good with 0 units bought.
        if (list.Count == 0 && data.Progression.Goods.Values.FirstOrDefault(g => g.Limit > 0) is { } none) list.Add((none.Id, 0));
        // One reliable message holds about 8000 bits: 20 goods of ~300 bits.
        var messages = list.Chunk(20).Select(Outgoing (batch) => new StateRpc(344, w => w.Goods(batch))).ToList();
        return new Outcome(player, $"{bought.Count} limited goods", messages);
    }

    /// <summary>Start of the limit period. The official reset hour is not in the tables: Mint uses midnight UTC.</summary>
    /// <summary>Hour of DailyReset, WeeklyReset (Monday) and MonthlyReset in DT_TimerClock, in the time of the server (F-356).</summary>
    public const int ResetHour = 5;

    internal static long PeriodStart(string refresh, DateTimeOffset now, int hour = ResetHour)
    {
        var day = (now.UtcDateTime + ServerTime.Offset(now.UtcDateTime)).AddHours(-hour).Date;
        long Start(DateTime date) => new DateTimeOffset(DateTime.SpecifyKind(date.AddHours(hour), DateTimeKind.Unspecified), ServerTime.Zone.GetUtcOffset(date.AddHours(hour))).ToUnixTimeSeconds();
        return refresh switch
        {
            "Daily" => Start(day),
            "Weekly" => Start(day.AddDays(-(((int)day.DayOfWeek + 6) % 7))),
            "Monthly" => Start(day.AddDays(1 - day.Day)),
            _ => 0,
        };
    }
}
