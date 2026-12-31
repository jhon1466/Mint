using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// What items do (F-321). Those that the game uses as soon as they arrive are used here, wherever they come from: quest, shop,
/// box or GM tool. The others wait for the player. What each one does is read from its ToolDatas.
/// </summary>
internal static class ItemUseSystem
{
    const int GainedReason = 1;
    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>What an automatic item does at once; null if Mint keeps it (unlocks) or does not know.</summary>
    static ItemUse? AtOnce(GameDataManager data, string id)
    {
        if (data.Progression.Items.GetValueOrDefault(id) is not { AutoUse: true } item) return null;
        if (item.Uses?.FirstOrDefault(u => u.Kind is ItemUseKind.Pack or ItemUseKind.Affinity) is { } use) return use;
        if (LikeabilitySystem.IsKeepsake(data, id)) return new ItemUse(ItemUseKind.Keepsake, Target: id);
        return data.City.Stamina.Values.FirstOrDefault(s => Same(s.Name, id)) is { } stamina ? new ItemUse(ItemUseKind.Stamina, Add: 1, Target: stamina.Name) : null;
    }

    /// <summary>After every change of the account: uses what has to be used at once, also what an older Mint left in the bag.</summary>
    public static Outcome Absorb(GameDataManager data, PlayerProfile before, Outcome outcome, DateTimeOffset now, Random random)
    {
        if (outcome.Player is not { } player || player.Items is null || !player.Items.Any(i => i.Amount > 0 && AtOnce(data, i.ItemId) is not null)) return outcome;
        var had = (before.Items ?? []).Select(i => i.Serial).ToHashSet();
        var used = new HashSet<uint>();
        var added = new List<Outgoing>();
        for (int depth = 0; depth < 4; depth++) // a pack can hold another one
        {
            bool any = false;
            foreach (var item in player.Items!.Where(i => i.Amount > 0 && !used.Contains(i.Serial)).ToList())
            {
                if (AtOnce(data, item.ItemId) is not { } use) continue;
                var rest = player with { Items = player.Items!.Where(i => i.Serial != item.Serial).ToList() };
                if (Run(data, rest, use, item.Amount, now, random) is not { } done) { used.Add(item.Serial); continue; }
                if (had.Contains(item.Serial)) added.Add(ProgressionSystem.Removal(item, QuickBarSystem.UseReason));
                added.AddRange(done.Messages);
                used.Add(item.Serial);
                player = done.Player;
                any = true;
            }
            if (!any) break;
        }
        var gone = used.Where(s => player.Items!.All(i => i.Serial != s)).ToHashSet();
        return outcome with { Player = player, Messages = [.. outcome.Messages.Where(m => m is not ItemNotice { Item: PlayerItem i } || !gone.Contains(i.Serial)), .. added] };
    }

    static (PlayerProfile Player, List<Outgoing> Messages)? Run(GameDataManager data, PlayerProfile player, ItemUse use, long amount, DateTimeOffset now, Random random)
    {
        var messages = new List<Outgoing>();
        switch (use.Kind)
        {
            case ItemUseKind.Pack:
                if (amount > 1000) return null;
                var content = new List<RewardSystem.Reward>();
                for (long i = 0; i < amount; i++)
                {
                    if (RewardSystem.Resolve(data, use.Target, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } drop) return null;
                    content.AddRange(drop);
                }
                content = ProgressionSystem.Merge(content.Select(r => new ItemCost(r.ItemId, r.Amount)));
                var after = RewardSystem.Apply(data, player, content);
                ProgressionSystem.AddStacks(messages, player, after, GainedReason);
                return (after, messages);
            case ItemUseKind.Affinity:
                for (long i = 0; i < Math.Min(amount, 1000); i++)
                {
                    var known = use.Roles!.Where(r => LikeabilitySystem.Knows(data, player, r.Role)).ToList();
                    if (known.Count == 0) return null;
                    int pick = random.Next(Math.Max(1, known.Sum(r => r.Weight)));
                    var role = known.First(r => (pick -= r.Weight) < 0 || r == known[^1]);
                    if (LikeabilitySystem.Gain(data, player, role.Role, random.Next(role.Min, Math.Max(role.Min, role.Max) + 1)) is not { } gain) return null;
                    player = gain.Player;
                    messages.AddRange(gain.Messages);
                }
                return (player, messages);
            case ItemUseKind.Keepsake: return (LikeabilitySystem.Keep(player, use.Target, messages), messages);
            case ItemUseKind.Stamina: return (CityStaminaSystem.Give(data, player, use.Target, checked((int)(use.Add * amount)), now, messages), messages);
            default: return null;
        }
    }

    internal static PlayerComponentRpc Used(PlayerItem item, long amount, IReadOnlyList<Wrapper> parameters) =>
        new(PlayerComponent.Inventory, QuickBarSystem.UsedFn, w => w.Name(item.ItemId).Int64(amount).Wrappers([.. parameters]).Bool(false).Int32(QuickBarSystem.UseReason));

    /// <summary>Items used by hand whose effect stays in the account: stamina, affinity and what was left in the bag.</summary>
    public static Outcome? Use(GameDataManager data, PlayerProfile player, PlayerItem item, long amount, IReadOnlyList<Wrapper> parameters, DateTimeOffset now, Random random)
    {
        if (data.Progression.Items.GetValueOrDefault(item.ItemId)?.Uses?.FirstOrDefault(u => u.Kind is ItemUseKind.Stamina or ItemUseKind.Affinity) is not { } use) return null;
        if (amount < 1 || amount > item.Amount || RewardSystem.Spend(player, [new(item.ItemId, amount)]) is not { } paid) return Outcome.Refuse($"{item.ItemId} x{amount}");
        if (Run(data, paid, use, amount, now, random) is not { } done) return Outcome.Refuse($"{item.ItemId}: nobody to give it to");
        var messages = new List<Outgoing> { Used(item, amount, parameters) };
        ProgressionSystem.AddStacks(messages, player, paid, QuickBarSystem.UseReason);
        messages.AddRange(done.Messages);
        return new Outcome(done.Player, $"{item.ItemId} x{amount} used", messages);
    }

    /// <summary>Why Mint cannot do what this item does; null if it can or if using it is only a matter of the client.</summary>
    public static string? Missing(string type, string id) => type switch
    {
        "VEHICLE_SKIN" => "vehicle skins",
        "GUN_SKIN" => "weapon skins",
        _ when id.StartsWith("combat_", StringComparison.OrdinalIgnoreCase) || Same(id, "Monthlypass") => "passes of real money",
        _ when Same(id, "Item_reduce_sin") => "the wanted level",
        _ => null,
    };
}

/// <summary>What the team has eaten. One meal of each group at a time: the game's own effects remove the others of their group.</summary>
internal sealed class Meals
{
    readonly object _lock = new();
    readonly Dictionary<string, (ItemUse Use, long Ends)> _eaten = [];

    static string Group(string effect) => effect switch { "StrUse" or "Streffeciency" => "Strength", "Rec" => "Recover", _ => "Attribute" };
    public static bool Known(string effect) => effect is "Atk" or "Def" or "CritBase" or "CritDamageBase" or "StrUse" or "Streffeciency" or "Rec";

    public void Eat(ItemUse use, long now) { lock (_lock) _eaten[Group(use.Target)] = (use, now + (long)(use.Seconds * 1000)); }
    public bool Has(ItemUse use, long now) { lock (_lock) return _eaten.TryGetValue(Group(use.Target), out var e) && ReferenceEquals(e.Use, use) && now < e.Ends; }

    ItemUse? Active(string group, long now) { lock (_lock) return _eaten.TryGetValue(group, out var e) && now < e.Ends ? e.Use : null; }

    public CharacterStats Fit(CharacterStats stats, long now)
    {
        if (Active("Attribute", now) is not { } use) return stats;
        if (use.Target == "Atk") return stats with { Atk = stats.Atk + use.Add };
        if (use.Target == "Def") return stats with { Def = stats.Def + use.Add };
        return stats with { Added = new Dictionary<string, float>(stats.Added) { [use.Target] = stats.Added.GetValueOrDefault(use.Target) + use.Mult } };
    }

    public float StaminaCost(long now) => Active("Strength", now) is { Target: "StrUse" } use ? 1 + use.Mult : 1;
    public float StaminaRefill(long now) => Active("Strength", now) is { Target: "Streffeciency" } use ? 1 + use.Mult : 1;
}
