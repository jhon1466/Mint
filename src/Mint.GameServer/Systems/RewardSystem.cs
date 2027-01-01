using Mint.Database;
using Mint.GameServer.Data;

namespace Mint.GameServer.Systems;

/// <summary>Turns a drop id of the game tables into items, and items into account progress.</summary>
internal static class RewardSystem
{
    /// <summary>
    /// New account: the female protagonist (DT_RoleSex) with the Fork the official server gives level 1.
    /// The choice of the player is applied by <see cref="AccountSystem.ChooseRole"/>.
    /// </summary>
    public static readonly StarterKit DefaultStarter = new("1051", InventorySystem.DefaultForkId);

    public const string RoleExpItem = "HunterLvExp";

    public sealed record Reward(string ItemId, long Amount);

    /// <summary>The same item of several drops in one line.</summary>
    internal static List<Reward> Merge(IEnumerable<Reward> rewards) =>
        [.. rewards.GroupBy(r => r.ItemId, StringComparer.OrdinalIgnoreCase).Select(g => new Reward(g.Key, g.Sum(r => r.Amount)))];

    /// <summary>
    /// Resolves a drop id. Groups where every row has weight 1 give all their rows. The few with other weights
    /// (dice and gacha previews) pick by a rule Mint does not know yet, so they are refused, as are missing ids.
    /// </summary>
    public static IReadOnlyList<Reward>? Resolve(GameDataManager data, string dropId, int roleLevel, int worldLevel, Random random)
    {
        if (!data.DropGroups.TryGetValue(dropId, out var rows))
        {
            // Currency packs are not in the client tables: "drop_fons_2500" gave exactly 2500 Fons (capture 27/12).
            var pack = System.Text.RegularExpressions.Regex.Match(dropId, @"^drop_([A-Za-z]+)_(\d{1,9})$");
            return pack.Success && data.Progression.Items.TryGetValue(pack.Groups[1].Value, out var currency) && currency.Type == "CAPITAL"
                ? [new Reward(pack.Groups[1].Value, long.Parse(pack.Groups[2].Value))] : null;
        }
        if (rows.Any(r => r.Weight != 1.0)) return null;
        var result = new List<Reward>();
        foreach (var row in rows)
        {
            int level = row.ByWorldLevel ? worldLevel : roleLevel;
            if (level < row.MinLevel || level > row.MaxLevel || row.SequenceId is "" or "None") continue;
            if (!data.DropSequences.TryGetValue(row.SequenceId, out var sequence))
            {
                // Slot for the special item of a Pukaland level: only the levels with one (SpecialItemID) have its sequence (F-341).
                if (row.SequenceId.StartsWith("droplist_tycoon_Pukaland_lv", StringComparison.OrdinalIgnoreCase)) continue;
                // DEDUCIDO: all 53 existing droplist_fork_X sequences give 1 fork_X; if a droplist_fork_X is missing (e.g. droplist_fork_Butterfly)
                // and the fork_X item exists in the game tables, deliver 1 fork_X. If the item does not exist, keep refusing.
                const string ForkListPrefix = "droplist_fork_";
                if (row.SequenceId.StartsWith(ForkListPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string forkId = "fork_" + row.SequenceId[ForkListPrefix.Length..];
                    if (data.Progression.Items.TryGetValue(forkId, out _))
                    {
                        long forkAmount = Math.Max(1, row.Multiplier);
                        result.Add(new Reward(forkId, forkAmount));
                        continue;
                    }
                }
                return null;
            }
            int pick = random.Next(Math.Max(1, sequence.Sum(s => s.Weight)));
            var chosen = sequence[0];
            foreach (var candidate in sequence)
            {
                chosen = candidate;
                if ((pick -= candidate.Weight) < 0) break;
            }
            long amount = random.NextInt64(chosen.MinNum, Math.Max(chosen.MinNum, chosen.MaxNum) + 1L) * Math.Max(1, row.Multiplier);
            if (amount > 0) result.Add(new Reward(chosen.ItemId, amount));
        }
        return result;
    }

    const string CharacterCard = "CharacterCard_";
    /// <summary>Key of <see cref="PlayerProfile.Obtained"/> that counts Forks of any kind.</summary>
    public const string AnyFork = "#fork";

    /// <summary>Adds rewards to a player. Pure: the caller stores the result with <see cref="PlayerDatabase.Update"/>.</summary>
    public static PlayerProfile Apply(GameDataManager data, PlayerProfile player, IReadOnlyList<Reward> rewards)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var items = (player.Items ?? []).ToList();
        var forks = (player.Forks ?? []).ToList();
        var characters = (player.Characters ?? []).ToList();
        var modules = player.Modules;
        uint serial = player.NextItemSerial;
        long exp = 0;
        var obtained = new Dictionary<string, long>(player.Obtained ?? []);
        void Count(string key, long n) => obtained[key] = checked(obtained.GetValueOrDefault(key) + n);
        foreach (var (item, amount) in rewards)
        {
            // A character card becomes the character at once (official: q110012 and q110050, F-164).
            string id = item.StartsWith(CharacterCard, StringComparison.OrdinalIgnoreCase) && item[CharacterCard.Length..] is var card &&
                data.PlayableCharacters.Any(c => c.CharacterId == card) && characters.All(c => c.CharacterId != card) ? card : item;
            if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(rewards), $"{id}: amount must be positive.");
            if (id.Equals(RoleExpItem, StringComparison.OrdinalIgnoreCase)) { exp += amount; continue; }
            if (id.StartsWith("fork_", StringComparison.OrdinalIgnoreCase))
            {
                Count(AnyFork, amount);
                for (long i = 0; i < amount; i++) forks.Add(new PlayerFork(id, serial++, ObtainedUnixSeconds: now));
                continue;
            }
            if (data.Equipment.Modules.ContainsKey(id))
            {
                Count(id.ToLowerInvariant(), amount);
                if (ReferenceEquals(modules, player.Modules)) modules = [.. modules ?? []];
                for (long i = 0; i < amount; i++) modules!.Add(ModuleSystem.Create(data.Equipment, id, serial++, now, Random.Shared));
                continue;
            }
            if (data.PlayableCharacters.Any(c => c.CharacterId == id) && characters.All(c => c.CharacterId != id))
            {
                characters.Add(new PlayerCharacter(id, Level: 1, ObtainedUnixSeconds: now, SkillLevel: 1));
                if (amount == 1) continue;
                throw new ArgumentException($"{id}: a character can only be given once.", nameof(rewards));
            }
            Count(id.ToLowerInvariant(), amount);
            int index = items.FindIndex(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) items[index] = items[index] with { Amount = checked(items[index].Amount + amount) };
            else items.Add(new PlayerItem(id, amount, serial++, now));
        }
        var updated = player with { Items = items, Forks = forks, Modules = modules, Characters = characters, NextItemSerial = serial, Obtained = obtained };
        return exp > 0 ? AddRoleExp(data, updated, exp) : updated;
    }

    /// <summary>Takes items if the player has enough of all of them; otherwise returns null and nothing changes.</summary>
    public static PlayerProfile? Spend(PlayerProfile player, IReadOnlyList<Reward> cost)
    {
        var items = (player.Items ?? []).ToList();
        foreach (var (id, amount) in cost)
        {
            if (amount <= 0) return null;
            int index = items.FindIndex(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || items[index].Amount < amount) return null;
            if (items[index].Amount == amount) items.RemoveAt(index);
            else items[index] = items[index] with { Amount = items[index].Amount - amount };
        }
        return player with { Items = items };
    }

    /// <summary>DT_RoleLevel.UpgradeExp is the experience needed to leave each level; the last level keeps none.</summary>
    public static PlayerProfile AddRoleExp(GameDataManager data, PlayerProfile player, long amount)
    {
        int level = player.RoleLevel;
        long exp = checked(player.RoleExp + amount);
        while (data.RoleLevels.ContainsKey(level + 1) && data.RoleLevels.TryGetValue(level, out var row) &&
               row.UpgradeExp > 0 && exp >= row.UpgradeExp)
        {
            exp -= row.UpgradeExp;
            level++;
        }
        return AppraisalSystem.Reached(data, player, player with { RoleLevel = level, RoleExp = data.RoleLevels.ContainsKey(level + 1) ? exp : 0 });
    }
}
