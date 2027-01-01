using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using static Mint.GameServer.Systems.RewardSystem;

namespace Mint.GameServer.Systems;

/// <summary>
/// Goods taken from a shelf (F-330). The client decides if a shop assistant saw it: then it says "start", picks the item up and says "end".
/// What was taken in between has to be paid if the assistant reaches the player; leaving the shop before that keeps it for free.
/// The list carries the shop, whose prices the window shows. Unseen, there is no "start" and nothing to pay.
/// </summary>
internal static class ShopTheft
{
    /// <summary>ECommonRPCMsgCToS and ECommonRPCMsgSToC, in the order of the enums.</summary>
    internal const int Start = 126, List = 127, Pay = 128, End = 129, Clear = 131, ListReply = 137, PayReply = 138;
    /// <summary>HTPlayerState: RandomItemStealing and ClientStealingItemPicked.</summary>
    internal const uint StealingHandle = 118;
    internal const int PickedFn = 449;
    const int PayReason = 2054; // Cost_StealItemPay
    const string Open = "theft/open", Taken = "theft/taken";
    /// <summary>VALOR DE MINT: after this long nobody asks for the money, if the client never said that the player left.</summary>
    const long OpenSeconds = 30, TakenSeconds = 600;

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int type, DateTimeOffset at)
    {
        long now = at.ToUnixTimeSeconds();
        switch (type)
        {
            case Start:
                return new Outcome(WorldFlagSystem.With(player, f => f[Open] = new WorldFlag(now + OpenSeconds)), "seen taking something from a shop", [Stealing(true)]);
            case End:
                return new Outcome(WorldFlagSystem.With(player, f => f.Remove(Open)), "nothing else is taken", WorldFlagSystem.Active(player, Open, now) ? [Stealing(false)] : []);
            case List:
                var (shop, items, price) = Debt(data, player, now);
                return new Outcome(player, $"to pay in {shop}: {items.Count} items, {price} Fons", [Reply(ListReply, Wrapper.Name(shop),
                    new Wrapper(36, GachaSystem.Join(items, i => new VehicleSystem.Bytes().Text(i.ItemId).Raw(BitConverter.GetBytes(i.Amount))), "FHTItemInfo"))]);
            case Pay:
                long cost = Debt(data, player, now).Price;
                if ((cost == 0 ? player : Spend(player, [new Reward("Fons", cost)])) is not { } paid) return new Outcome(player, $"cannot pay {cost} Fons for what was taken", [Paid(false)]);
                var messages = new List<Outgoing>();
                ProgressionSystem.AddStacks(messages, player, paid, PayReason);
                messages.Add(Paid(true));
                return new Outcome(Forget(paid), $"paid {cost} Fons for what was taken", messages);
            case Clear:
                return new Outcome(Forget(player), "left the shop with what was taken", []);
            default: return null;
        }
    }

    static StateField Stealing(bool on) => new(StealingHandle, w => w.WriteBit(on));
    static StateRpc Paid(bool done) => Reply(PayReply, Wrapper.Bool(done));
    /// <summary>The message names an actor after its values; here there is none.</summary>
    static StateRpc Reply(int type, params Wrapper[] values) => new(ExplorationSystem.CommonToClientFn, w =>
    {
        OpActivitySystem.HottaMessage(ExplorationSystem.CommonToClientFn, type, values).Args(w);
        w.Default();
    });
    static PlayerProfile Forget(PlayerProfile player) => WorldFlagSystem.With(player, f => { f.Remove(Open); f.Remove(Taken); });

    /// <summary>Notes what was picked up while an assistant was looking.</summary>
    public static PlayerProfile Took(PlayerProfile player, string shop, IReadOnlyList<Reward> items, DateTimeOffset at, List<Outgoing> messages)
    {
        long now = at.ToUnixTimeSeconds();
        if (shop.Length == 0 || !WorldFlagSystem.Active(player, Open, now)) return player;
        messages.Add(new StateRpc(PickedFn, _ => { }));
        // Another shop: the one before was left behind.
        string before = WorldFlagSystem.Active(player, Taken, now) && player.WorldFlags![Taken].Detail is { } kept && kept.StartsWith(shop + ":", StringComparison.Ordinal) ? kept : shop + ":";
        return WorldFlagSystem.With(player, f => f[Taken] = new WorldFlag(now + TakenSeconds, before + string.Concat(items.Select(i => $"{i.ItemId}*{i.Amount},"))));
    }

    /// <summary>What is not paid, with the shop whose prices apply: a branch that does not sell one of them uses another one of its chain.</summary>
    internal static (string Shop, IReadOnlyList<Reward> Items, long Price) Debt(GameDataManager data, PlayerProfile player, long now)
    {
        if (!WorldFlagSystem.Active(player, Taken, now) || player.WorldFlags![Taken].Detail is not { } detail) return ("None", [], 0);
        int colon = detail.IndexOf(':');
        string shop = detail[..colon];
        var items = detail[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Split('*')).GroupBy(t => t[0], StringComparer.OrdinalIgnoreCase)
            .Select(g => new Reward(g.Key, g.Sum(t => long.Parse(t[1])))).ToList();
        long? PriceIn(string id, string item) => data.Progression.Goods.Values.FirstOrDefault(g => g.ShopId.Equals(id, StringComparison.OrdinalIgnoreCase)
            && g.ItemId.Equals(item, StringComparison.OrdinalIgnoreCase) && g.CurrencyId == "Fons" && !g.RealMoney)?.BasePrice;
        string chain = string.Join('_', shop.Split('_').Take(2)) + "_";
        string priced = data.Progression.Goods.Values.Select(g => g.ShopId).Where(s => s.StartsWith(chain, StringComparison.OrdinalIgnoreCase)).Distinct().Order(StringComparer.Ordinal)
            .Prepend(shop).FirstOrDefault(s => items.All(i => PriceIn(s, i.ItemId) is not null)) ?? shop;
        return (priced, items, items.Sum(i => (PriceIn(priced, i.ItemId) ?? 0) * i.Amount));
    }
}
