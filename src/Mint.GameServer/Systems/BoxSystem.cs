using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Boxes of the bag (F-246). The client tables do not say what most of them have. Those of modules say it in their own
/// text, those with a choice in the table of the workshop, and those of money in their name. The others are refused.
/// </summary>
internal static class BoxSystem
{
    const int UseReason = 2001, GainedReason = 51, MaxAtOnce = 999;

    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>"Opens into one of these series" of the text of the three boxes of cartridges.</summary>
    static readonly string[][] CoreSeries = [["Cosmos", "Nature", "Lakshana"], ["Chaos", "Incantation", "Psyche"], ["GetEfficiency", "Shield", "Attack"]];

    /// <summary>Modules that a box can have, or null if it is not a box of modules.</summary>
    static IReadOnlyList<string>? Modules(GameDataManager data, string box)
    {
        const string prefix = "equipmentbox_";
        if (!box.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        string rest = box[prefix.Length..].ToLowerInvariant();
        bool core = rest.StartsWith("core");
        if (!core && !rest.StartsWith("base")) return null;
        rest = rest[4..];
        int series = core && rest.Length > 0 && rest[^1] is >= '1' and <= '3' ? rest[^1] - '1' : -1;
        if (core && series < 0) return null;
        string? quality = (core ? rest[..^1] : rest) switch { "ssr" => "ORANGE", "sr" => "PURPLE", "r" => "BLUE", _ => null };
        if (quality is null) return null;
        return [.. data.Equipment.Modules.Values.Where(m => m.Quality == "ITEM_QUALITY_" + quality && m.Core == core &&
            (!core || CoreSeries[series].Any(s => Same(m.Id, $"{s}_{quality}")))).Select(m => m.Id).Order(StringComparer.Ordinal)];
    }

    /// <summary>What can be chosen from a box, and how many of each.</summary>
    static Dictionary<string, int> Choices(GameDataManager data, string box) => data.Crafts.Boxes
        .Select(t => (t.Key, Count: t.Value.FirstOrDefault(b => Same(b.Id, box)).Count)).Where(t => t.Count > 0)
        .ToDictionary(t => t.Key, t => t.Count, StringComparer.OrdinalIgnoreCase);

    /// <summary>Null when the item is not a box.</summary>
    public static Outcome? Use(GameDataManager data, PlayerProfile player, PlayerItem item, long amount, IReadOnlyList<Wrapper> parameters, Random random)
    {
        if (!data.Crafts.Treasure.TryGetValue(item.ItemId, out var box)) return null;
        if (amount < 1 || amount > Math.Min(item.Amount, MaxAtOnce)) return Outcome.Refuse($"{item.ItemId} x{amount}");
        var rewards = new List<RewardSystem.Reward>();
        if (Modules(data, item.ItemId) is { Count: > 0 } modules)
            for (long i = 0; i < amount; i++) rewards.Add(new(modules[random.Next(modules.Count)], 1));
        else if (box.Choose)
        {
            string chosen = parameters.FirstOrDefault(p => p.Type is 14 or 15) is { Data.Length: > 5 } p ? Encoding.UTF8.GetString(p.Data, 4, p.Data.Length - 5) : "";
            var choices = Choices(data, item.ItemId);
            if (!choices.TryGetValue(chosen, out int each)) return Outcome.Refuse($"{item.ItemId} does not have \"{chosen}\" ({choices.Count} known)");
            rewards.Add(new(choices.Keys.First(k => Same(k, chosen)), each * amount));
        }
        else
            for (long i = 0; i < amount; i++)
            {
                if (RewardSystem.Resolve(data, box.Drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } drop) return Outcome.Refuse($"what {item.ItemId} has is not known ({box.Drop})");
                rewards.AddRange(drop);
            }
        rewards = ProgressionSystem.Merge(rewards.Select(r => new ItemCost(r.ItemId, r.Amount)));
        if (RewardSystem.Spend(player, [new(item.ItemId, amount)]) is not { } paid) return Outcome.Refuse($"{item.ItemId} x{amount}");
        var after = RewardSystem.Apply(data, paid, rewards);
        var messages = new List<Outgoing>
        {
            new PlayerComponentRpc(PlayerComponent.Inventory, QuickBarSystem.UsedFn, w => w.Name(item.ItemId).Int64(amount).Wrappers([.. parameters]).Bool(false).Int32(UseReason)),
        };
        ProgressionSystem.AddStacks(messages, player, paid, UseReason);
        ProgressionSystem.AddStacks(messages, paid, after, GainedReason);
        messages.Add(ProgressionSystem.Popup(rewards));
        return new Outcome(after, $"{item.ItemId} x{amount} opened: {string.Join(", ", rewards.Select(r => $"{r.ItemId} x{r.Amount}"))}", messages);
    }
}
