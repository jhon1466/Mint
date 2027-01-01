using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Offerings, deliveries, the new name and taking off a weapon, with the bits that the client writes (E-112).</summary>
internal static class HandOverCheck
{
    public static void Run(GameDataManager data, PlayerProfile player, Action<bool, string> expect)
    {
        var random = new Random(1);
        static RpcReader Args(Action<BitWriter> write) { var w = new BitWriter(); write(w); return new RpcReader(new BitReader(w.ToRawBytes()), w.Position); }
        static RpcReader Offering(string id, params (string Id, int Num)[] items) => Args(w =>
        {
            new RpcWriter(w).Name(id);
            w.WriteBit(true);
            w.WriteUInt16((ushort)items.Length);
            foreach (var (item, num) in items) { RpcWriter.RawName(w, item); w.WriteInt32(num); }
        });
        static long Have(PlayerProfile p, string id) => (p.Items ?? []).Where(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
        PlayerProfile With(params (string Id, long Amount)[] items) => RewardSystem.Apply(data, player with { Items = [] }, [.. items.Select(i => new RewardSystem.Reward(i.Id, i.Amount))]);
        Outcome Offer(PlayerProfile who, string id, params (string, int)[] items) => HandOverSystem.Handle(data, who, 4, HandOverSystem.OfferFn, Offering(id, items), random)!;
        static int Effect(Outcome o)
        {
            var reply = o.Messages.OfType<StateRpc>().Single(m => m.Function == HandOverSystem.OfferReply);
            var r = Args(w => reply.Args(new RpcWriter(w)));
            r.Name();
            return r.Int32();
        }

        expect(data.World.Offers.Count == 45 && data.World.Submits.Count == 4, $"{data.World.Offers.Count} offerings, {data.World.Submits.Count} deliveries");
        // Every result of every offering whose items exist: it is taken or kept, and answers with its effect.
        int seen = 0;
        foreach (var (id, results) in data.World.Offers)
            foreach (var result in results.Where(r => r.Items.All(i => data.Progression.Items.ContainsKey(i.ItemId))))
            {
                var bag = With([.. result.Items.Select(i => (i.ItemId, (long)i.Amount))]);
                if (result.Items.Any(i => Have(bag, i.ItemId) < i.Amount)) continue;
                var done = Offer(bag, id, [.. result.Items.Select(i => (i.ItemId, (int)i.Amount))]);
                expect(done.Player is not null && Effect(done) == result.Effect && result.Items.All(i => Have(done.Player, i.ItemId) == (result.Taken ? 0 : i.Amount)), $"offering {id}: {done.Description}");
                expect(Offer(With(), id, [.. result.Items.Select(i => (i.ItemId, (int)i.Amount))]).Player is null, $"offering {id} without the items");
                seen++;
            }
        expect(seen >= 20, $"only {seen} offerings could be tried");
        expect(Offer(With(("WishingItem_01", 1)), "nothing", ("WishingItem_01", 1)).Player is null && Offer(With(("WishingItem_01", 1)), "WishingTree", ("WishingItem_01", -1)).Player is null, "an unknown offering or a negative amount");

        foreach (var (id, row) in data.World.Submits)
        {
            RpcReader Ask() => Args(w => OpActivitySystem.HottaMessage(HandOverSystem.SubmitFn, 0x70, Wrapper.Name(id)).Args(new RpcWriter(w)));
            expect(data.Progression.Items.ContainsKey(row.Award), $"award of {id}");
            var bag = With([.. row.Cost.Select(c => (c.ItemId, (long)c.Amount))]);
            var paid = HandOverSystem.Handle(data, bag, 4, HandOverSystem.SubmitFn, Ask(), random)!;
            expect(paid.Player is not null && row.Cost.All(c => Have(paid.Player, c.ItemId) == 0) && Have(paid.Player, row.Award) == 1, $"{id}: {paid.Description}");
            expect(HandOverSystem.Handle(data, paid.Player!, 4, HandOverSystem.SubmitFn, Ask(), random)!.Player is null, $"{id} twice");
        }

        Outcome Rename(PlayerProfile who, string name) => HandOverSystem.Handle(data, who, 4, HandOverSystem.RenameFn, Args(w => new RpcWriter(w).Text(name)), random)!;
        var renamed = Rename(player, "Ñandú 21");
        expect(renamed.Player?.Name == "Ñandú 21" && renamed.Messages is [StateField { Handle: 29 }] && Rename(renamed.Player, "Ñandú 21").Player is null && Rename(player, "  ").Player is null, "a new name");

        var armed = player with { Characters = [new PlayerCharacter("1003")], Forks = [new PlayerFork("fork_Rose", 77, "1003")] };
        var owner = armed.Forks[0];
        var bare = ProgressionSystem.TakeOffFork(armed, owner.CharacterId!, owner.Serial);
        expect(bare.Player is not null && bare.Player.Forks!.Single(f => f.Serial == owner.Serial).CharacterId is null && bare.Messages.Count == 2, "a weapon is taken off");
        expect(ProgressionSystem.TakeOffFork(bare.Player!, owner.CharacterId!, owner.Serial).Player is null, "and only once");
    }
}
