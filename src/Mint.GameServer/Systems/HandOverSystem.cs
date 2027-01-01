using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Things that the player hands over, and the name (F-344). The client still has the code that the official server runs
/// for them: an offering to a character or a mechanism (RVA 0x852DCC0) and a delivery that pays an item (0x85E0FB0).
/// </summary>
internal static class HandOverSystem
{
    public const int OfferFn = 718, OfferReply = 355, SubmitFn = 866, SubmitReply = 454, RenameFn = 728;
    const int SubmitMessage = 0x70, SubmitDone = 0x7B, OfferReason = 0x7DF, SubmitReason = 0x801, MaxName = 64;
    const uint NameHandle = 29;

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Random random) => (channel, function) switch
    {
        (4, OfferFn) => Offer(data, player, args.Name(), args.Props(16)),
        (4, SubmitFn) => Submit(data, player, args, random),
        (4, RenameFn) => Rename(player, args.Text().Trim()),
        _ => null,
    };

    /// <summary>
    /// The items must be there. The set that matches exactly decides the effect and whether they are kept; with none, they
    /// are taken and the effect is 0, as the official code does.
    /// </summary>
    static Outcome Offer(GameDataManager data, PlayerProfile player, string id, IReadOnlyList<ItemCost> given)
    {
        if (!data.World.Offers.TryGetValue(id, out var offer)) return Outcome.Refuse($"unknown offering {id}");
        if (given.Count == 0 || given.Any(g => g.Amount <= 0)) return Outcome.Refuse($"offering {id} without items");
        var total = ProgressionSystem.Merge(given);
        if (RewardSystem.Spend(player, total) is not { } paid) return Outcome.Refuse($"offering {id}: the items are not in the bag");
        var match = offer.FirstOrDefault(r => r.Items.Count == given.Count && r.Items.All(i => given.Any(g => g.ItemId.Equals(i.ItemId, StringComparison.OrdinalIgnoreCase) && g.Amount == i.Amount)));
        var after = match is { Taken: false } ? player : paid;
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, OfferReason);
        int effect = match?.Effect ?? 0;
        messages.Add(new StateRpc(OfferReply, w => w.Name(id).Int32(effect)));
        return new Outcome(after, $"offering {id}: {string.Join(", ", total.Select(g => $"{g.ItemId} x{g.Amount}"))}, effect {effect}", messages);
    }

    /// <summary>[name of the delivery, items]: takes what its row asks for and gives its item.</summary>
    static Outcome Submit(GameDataManager data, PlayerProfile player, RpcReader args, Random random)
    {
        var (type, values) = args.HottaMessage();
        if (type != SubmitMessage) return Outcome.Refuse($"delivery message {type} is not known");
        string id = values.FirstOrDefault(v => v.Type == 15)?.Word ?? "";
        if (!data.World.Submits.TryGetValue(id, out var row)) return Outcome.Refuse($"unknown delivery {id}");
        if (RewardSystem.Spend(player, ProgressionSystem.Merge(row.Cost)) is not { } paid) return Outcome.Refuse($"delivery {id}: the items are not in the bag");
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, paid, SubmitReason);
        var given = EventSystem.Give(data, paid, paid, [new RewardSystem.Reward(row.Award, 1)], $"delivery {id}: {row.Award}", _ => [new StateRpc(SubmitReply, w => w.HottaNone(SubmitDone))]);
        return given with { Messages = [.. messages, .. given.Messages] };
    }

    /// <summary>A new name from the profile. The client reads it from its property; the official code has no other answer.</summary>
    static Outcome Rename(PlayerProfile player, string name)
    {
        if (name.Length is 0 or > MaxName || name.Any(char.IsControl)) return Outcome.Refuse("empty or too long name");
        if (name == player.Name) return Outcome.Refuse("it is already the name");
        return new Outcome(player with { Name = name }, "player renamed", [new StateField(NameHandle, w => WriteText(w, name))]);
    }

    internal static void WriteText(BitWriter w, string text)
    {
        bool ascii = text.All(char.IsAscii);
        byte[] raw = (ascii ? System.Text.Encoding.UTF8 : System.Text.Encoding.Unicode).GetBytes(text + "\0");
        w.WriteInt32(ascii ? raw.Length : -raw.Length / 2);
        w.WriteBytes(raw);
    }
}
