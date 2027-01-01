using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// The workshop (F-246): make, take apart, convert and exchange materials, and dismantle modules and weapons.
/// Rules, prices and reasons were read in the game itself, which keeps the code of the server. No capture shows it.
/// </summary>
internal static class CraftSystem
{
    public const int RequestFn = 616, ReplyFn = 263;
    // ECommonRPCMsgCToS
    public const int Compose = 97, TakeApart = 98, Convert = 99, Exchange = 100, DismantleModules = 101, DismantleForks = 102;
    // ECommonRPCMsgSToC
    public const int Made = 113, Exchanged = 114;
    const int DismantledNotice = 51;
    /// <summary>CharacterDataAsset.MaxDecomposeCnt.</summary>
    const int MaxDismantled = 100;
    const int MaxAmount = 9999;

    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (channel != 4 || function != RequestFn) return null;
        var (type, values) = args.HottaMessage();
        string Name(int i) => values.ElementAtOrDefault(i) is { Type: 15 } v ? new ValueReader(v.Data).Text() : "";
        int Int(int i) => values.ElementAtOrDefault(i) is { Type: 6, Data.Length: 4 } v ? (int)v.Number : 0;
        switch (type)
        {
            case Compose: return Make(data, player, Name(0), Int(1), data.Crafts.Compose, "made", 0x7F2, 0x40);
            case TakeApart: return Unmake(data, player, Name(0), Int(1));
            case Convert: return Change(data, player, Name(0), Name(1), Int(2));
            case Exchange: return Trade(data, player, values);
            case DismantleModules:
            {
                bool cards = values.FirstOrDefault() is not { Type: 1 } flag || flag.Number != 0;
                return Dismantle(data, player, Serials(values, ModuleSystem.Solt), cards);
            }
            case DismantleForks: return DismantleWeapons(data, player, Serials(values, InventorySystem.ForkSolt));
            default: return Outcome.Refuse($"workshop message {type}");
        }
    }

    /// <summary>Values that the game packs by itself: whole numbers and texts one after another.</summary>
    ref struct ValueReader(byte[] data)
    {
        readonly byte[] _data = data;
        int _at = 0;
        ReadOnlySpan<byte> Take(int n)
        {
            if (n < 0 || _at + n > _data.Length) throw new InvalidDataException("value too short");
            _at += n;
            return _data.AsSpan(_at - n, n);
        }
        public int Int() => BitConverter.ToInt32(Take(4));
        public uint UInt() => BitConverter.ToUInt32(Take(4));
        public long Long() => BitConverter.ToInt64(Take(8));
        public bool Bool() => Take(1)[0] != 0;
        public string Text()
        {
            int length = Int();
            if (length is < 1 or > 256) throw new InvalidDataException($"text of {length}");
            return Encoding.UTF8.GetString(Take(length)[..^1]);
        }
        public int Count() => Int() is >= 0 and <= 256 and var n ? n : throw new InvalidDataException("too many values");
    }

    /// <summary>TArray of FHTItemNetID.</summary>
    static List<uint> Serials(List<Wrapper> values, uint solt)
    {
        if (values.FirstOrDefault(v => v.Type == 36) is not { } list) return [];
        var reader = new ValueReader(list.Data);
        var serials = new List<uint>();
        // An id of another kind of item ends as 0, which nobody has.
        for (int left = reader.Count(); left > 0; left--) serials.Add(reader.UInt() == solt ? reader.UInt() : reader.UInt() * 0);
        return serials;
    }

    static Outcome Finish(GameDataManager data, PlayerProfile player, IReadOnlyList<RewardSystem.Reward> cost, IReadOnlyList<RewardSystem.Reward> gained,
        int answer, int spentReason, int gainedReason, string what)
    {
        if (gained.Count == 0) return Outcome.Refuse("nothing to give");
        if (RewardSystem.Spend(player, cost) is not { } paid) return Outcome.Short(player, cost, "not enough materials or gold");
        if (gained.Any(g => Full(data, paid, g))) return Outcome.Refuse("the bag is full");
        var after = RewardSystem.Apply(data, paid, gained);
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, paid, spentReason);
        ProgressionSystem.AddStacks(messages, paid, after, gainedReason);
        messages.Add(OpActivitySystem.HottaMessage(ReplyFn, answer, ForkLotterySystem.Awards([.. gained.Select(g => (g.ItemId, g.Amount))])));
        return new Outcome(after, what, messages);
    }

    static bool Full(GameDataManager data, PlayerProfile player, RewardSystem.Reward item) =>
        data.Progression.Items.TryGetValue(item.ItemId, out var info) && info.MaxAmount > 0 &&
        (player.Items?.FirstOrDefault(i => Same(i.ItemId, item.ItemId))?.Amount ?? 0) + item.Amount > info.MaxAmount;

    static List<RewardSystem.Reward> Times(IEnumerable<ItemCost> cost, long count) =>
        ProgressionSystem.Merge(cost.Select(c => c with { Amount = checked(c.Amount * count) }));

    static Outcome Make(GameDataManager data, PlayerProfile player, string id, int count, IReadOnlyDictionary<string, CraftInfo> table, string verb, int spent, int gained)
    {
        if (count is < 1 or > MaxAmount || !table.TryGetValue(id, out var recipe) || recipe.Pieces.Count == 0) return Outcome.Refuse($"{id} x{count} cannot be {verb}");
        return Finish(data, player, Times(recipe.Pieces, count), [new(recipe.Id, count)], Made, spent, gained, $"{recipe.Id} x{count} {verb}");
    }

    static Outcome Unmake(GameDataManager data, PlayerProfile player, string id, int count)
    {
        if (count is < 1 or > MaxAmount || !data.Crafts.TakeApart.TryGetValue(id, out var recipe) || recipe.Pieces.Count == 0) return Outcome.Refuse($"{id} x{count} cannot be taken apart");
        return Finish(data, player, [new(recipe.Id, count)], Times(recipe.Pieces, count), Made, 0x7F3, 0x41, $"{recipe.Id} x{count} taken apart");
    }

    /// <summary>Another material of the same kind and quality at the rate of the kind, or a common material at its own.</summary>
    static Outcome Change(GameDataManager data, PlayerProfile player, string target, string source, int count)
    {
        var items = data.Progression.Items;
        if (count is < 1 or > MaxAmount || Same(target, source) || !items.TryGetValue(target, out var wanted) || !items.TryGetValue(source, out var given) ||
            !data.Crafts.Conversions.TryGetValue(target, out var conversion) || !data.Crafts.Rates.TryGetValue(conversion.Kind, out var kind))
            return Outcome.Refuse($"{source} into {target} x{count}");
        int rate = kind.Rate;
        if (conversion.Boxes.FirstOrDefault(b => Same(b.Id, source)) is { Id: not null } common) rate = common.Count;
        else if (!data.Crafts.Conversions.TryGetValue(source, out var other) || other.Kind != conversion.Kind || wanted.Quality != given.Quality)
            return Outcome.Refuse($"{source} and {target} are of different kinds");
        // No material of the game has a kind with a weekly limit; if one appears it is refused instead of given without limit.
        if (rate <= 0 || kind.Weekly > 0) return Outcome.Refuse($"rate of {conversion.Kind}");
        return Finish(data, player, [new(source, (long)rate * count)], [new(target, count)], Made, 0x849, 0x105, $"{source} x{(long)rate * count} into {target} x{count}");
    }

    /// <summary>
    /// Gets the amounts asked for from the other levels of each material: first the lower ones, from the nearest; then the
    /// higher ones, whose change comes back; and last the boxes that the player marked.
    /// </summary>
    static Outcome Trade(GameDataManager data, PlayerProfile player, List<Wrapper> values)
    {
        if (values.FirstOrDefault() is not { Type: 36 } first) return Outcome.Refuse("exchange without a list");
        var wanted = new List<(string Id, long Count)>();
        var reader = new ValueReader(first.Data);
        for (int left = reader.Count(); left > 0; left--) wanted.Add((reader.Text(), reader.Long()));
        var boxes = new List<(string Target, string Box)>();
        if (values.Skip(1).FirstOrDefault(v => v.Type == 36) is { } marks)
        {
            var marked = new ValueReader(marks.Data);
            for (int left = marked.Count(); left > 0; left--)
            {
                string target = marked.Text(), box = marked.Text();
                if (marked.Bool()) boxes.Add((target, box));
            }
        }
        if (wanted.Count == 0) return Outcome.Refuse("nothing to exchange");
        var bag = (player.Items ?? []).ToDictionary(i => i.ItemId, i => i.Amount, StringComparer.OrdinalIgnoreCase);
        var cost = new List<ItemCost>();
        var gained = new List<ItemCost>();
        bool Take(string id, long amount)
        {
            if (amount == 0) return true;
            if (bag.GetValueOrDefault(id) < amount) return false;
            bag[id] -= amount;
            cost.Add(new ItemCost(id, amount));
            return true;
        }
        foreach (var (id, count) in wanted)
        {
            if (count is < 1 or > MaxAmount || !data.Crafts.Compose.TryGetValue(id, out var target)) return Outcome.Refuse($"exchange of {id} x{count}");
            var family = data.Crafts.Compose.Values.Where(c => Same(c.Base, target.Base)).OrderBy(c => c.Level).ToList();
            long missing = count;
            // Whole pieces of the target from what there is of the lower levels, with the price in gold of each step.
            long Lower(string item, long need, CraftInfo recipe)
            {
                long made = 0;
                for (; made < need; made++)
                {
                    var before = new Dictionary<string, long>(bag, StringComparer.OrdinalIgnoreCase);
                    int mark = cost.Count;
                    bool ok = true;
                    foreach (var piece in recipe.Pieces)
                    {
                        if (family.FirstOrDefault(f => Same(f.Id, piece.ItemId)) is not { } step) { ok &= Take(piece.ItemId, piece.Amount); continue; }
                        long own = Math.Min(piece.Amount, bag.GetValueOrDefault(step.Id)), rest = piece.Amount - own;
                        ok &= Take(step.Id, own) && (rest == 0 || step.Pieces.Count > 0 && Lower(step.Id, rest, step) == rest);
                        if (!ok) break;
                    }
                    if (ok) continue;
                    bag = before;
                    cost.RemoveRange(mark, cost.Count - mark);
                    break;
                }
                return made;
            }
            if (target.Pieces.Count > 0) missing -= Lower(target.Id, missing, target);
            foreach (var higher in family.Where(f => f.Level > target.Level))
            {
                if (missing == 0) break;
                long each = higher.Rate / target.Rate, use = Math.Min(bag.GetValueOrDefault(higher.Id), (missing + each - 1) / each);
                if (each <= 0 || use == 0 || !Take(higher.Id, use)) continue;
                long got = use * each;
                if (got > missing) gained.Add(new ItemCost(target.Id, got - missing));
                missing = Math.Max(0, missing - got);
            }
            foreach (var (_, box) in boxes.Where(b => Same(b.Target, id)))
            {
                if (missing == 0 || !data.Crafts.Boxes.TryGetValue(id, out var allowed) || allowed.FirstOrDefault(b => Same(b.Id, box)) is not { Id: not null, Count: > 0 } source) continue;
                long use = Math.Min(bag.GetValueOrDefault(box), (missing + source.Count - 1) / source.Count);
                if (use == 0 || !Take(source.Id, use)) continue;
                long got = use * source.Count;
                if (got > missing) gained.Add(new ItemCost(target.Id, got - missing));
                missing = Math.Max(0, missing - got);
            }
            if (missing > 0) return Outcome.Refuse($"{id}: {missing} missing");
            gained.Add(new ItemCost(target.Id, count));
        }
        return Finish(data, player, ProgressionSystem.Merge(cost), ProgressionSystem.Merge(gained), Exchanged, 0x808, 0x67,
            $"exchange: {string.Join(", ", wanted.Select(w => $"{w.Id} x{w.Count}"))}");
    }

    // ---- Dismantling -----------------------------------------------------------------------------------------------

    /// <summary>Whole cards for some experience, the biggest first. What does not reach the smallest is lost.</summary>
    static List<ItemCost> Cards(GameDataManager data, IReadOnlyList<string> cards, long exp)
    {
        var list = new List<ItemCost>();
        foreach (var (id, each) in cards.Select(id => (id, data.Progression.Items.TryGetValue(id, out var i) ? i.Exp : 0)).Where(c => c.Item2 > 0).OrderByDescending(c => c.Item2))
            if (exp / each is > 0 and var amount) { list.Add(new ItemCost(id, amount)); exp -= amount * each; }
        return list;
    }

    /// <param name="cards">True: everything in experience cards. False: tickets by quality, and cards for the experience that was spent.</param>
    static Outcome Dismantle(GameDataManager data, PlayerProfile player, List<uint> serials, bool cards)
    {
        var t = data.Equipment;
        if (serials.Count is 0 or > MaxDismantled || serials.Distinct().Count() != serials.Count) return Outcome.Refuse($"{serials.Count} modules to dismantle");
        long total = 0, own = 0;
        string currency = "";
        var gained = new List<ItemCost>();
        foreach (uint serial in serials)
        {
            if (player.Modules?.FirstOrDefault(m => m.Serial == serial) is not { Locked: false, CharacterId: null } module || !t.Modules.TryGetValue(module.ItemId, out var info))
                return Outcome.Refuse($"module {serial} cannot be dismantled");
            total += t.Experience(info, 0, module.Level) + module.Exp + info.Exp;
            own += info.Exp;
            if (info.ExpCost.Count > 0) currency = info.ExpCost[^1].ItemId;
            if (!cards && EquipmentTables.Dismantled(info) is { } ticket) gained.Add(ticket);
        }
        long spent = total - own;
        gained.AddRange(Cards(data, EquipmentTables.ExpCards, cards ? total : spent));
        long gold = (long)((int)(spent * EquipmentTables.ExperienceToGold) * EquipmentTables.FedExperience);
        if (gold > 0 && currency.Length > 0) gained.Add(new ItemCost(currency, gold));
        var gone = serials.ToHashSet();
        return Broken(data, player, player with { Modules = [.. player.Modules!.Where(m => !gone.Contains(m.Serial))] }, gained, 0x80B, 0x6E, $"{serials.Count} modules dismantled");
    }

    static Outcome DismantleWeapons(GameDataManager data, PlayerProfile player, List<uint> serials)
    {
        var t = data.Progression;
        if (serials.Count is 0 or > MaxDismantled || serials.Distinct().Count() != serials.Count) return Outcome.Refuse($"{serials.Count} weapons to dismantle");
        long total = 0;
        foreach (uint serial in serials)
        {
            if (player.Forks?.FirstOrDefault(f => f.Serial == serial) is not { CharacterId: null } fork || !t.Forks.TryGetValue(fork.ForkId, out var info) || !t.Items.TryGetValue(fork.ForkId, out var item))
                return Outcome.Refuse($"weapon {serial} cannot be dismantled");
            total += item.Exp + fork.Exp;
            for (int level = 1; level <= fork.Level; level++) total += t.NeedExp.GetValueOrDefault($"{info.UpgradePack}_{level}");
        }
        var gone = serials.ToHashSet();
        return Broken(data, player, player with { Forks = [.. player.Forks!.Where(f => !gone.Contains(f.Serial))] }, Cards(data, WeaponCards, total), 0x80C, 0x6F, $"{serials.Count} weapons dismantled");
    }
    static readonly string[] WeaponCards = ["WeaponUpMaterial_lv1", "WeaponUpMaterial_lv2", "WeaponUpMaterial_lv3"];

    static Outcome Broken(GameDataManager data, PlayerProfile player, PlayerProfile without, List<ItemCost> gained, int spentReason, int gainedReason, string what)
    {
        var rewards = ProgressionSystem.Merge(gained);
        if (rewards.Any(g => Full(data, without, g))) return Outcome.Refuse("the bag is full");
        var after = rewards.Count > 0 ? RewardSystem.Apply(data, without, rewards) : without;
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, without, spentReason);
        ProgressionSystem.AddStacks(messages, without, after, gainedReason);
        if (rewards.Count > 0) messages.Add(ProgressionSystem.Popup(rewards));
        messages.Add(new ItemNotice(DismantledNotice, null));
        return new Outcome(after, what, messages);
    }
}
