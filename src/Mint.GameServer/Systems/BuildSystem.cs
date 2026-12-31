using Mint.Database;
using Mint.GameServer.Data;

namespace Mint.GameServer.Systems;

/// <summary>Whole builds ordered from the GM tool, and what is missing to reach a goal. Each step sends the same notices as when playing.</summary>
internal static class BuildSystem
{
    const int Reason = 86; // same as other server gifts

    /// <summary>What a goal costs, with the experience counted in the biggest card of its kind.</summary>
    public sealed record Need(string ItemId, long Amount, long Owned);
    /// <param name="Extras">Also passive and city abilities.</param>
    public sealed record Goal(int Level = 0, int Ability = 0, int Fork = 0, int Module = 0, bool Extras = false);

    /// <summary>Several changes as one: either all of them are stored or none.</summary>
    sealed class Steps(PlayerProfile player)
    {
        public PlayerProfile Player { get; private set; } = player;
        readonly List<Outgoing> _messages = [];
        public string? Refused { get; private set; }

        public void Do(Func<PlayerProfile, Outcome> step)
        {
            if (Refused is not null) return;
            var done = step(Player);
            if (done.Player is null) { Refused = done.Description; return; }
            Player = done.Player;
            _messages.AddRange(done.Messages);
        }
        public Outcome Done(string text, string character) => Refused is not null ? Outcome.Refuse(Refused) : new Outcome(Player, text, _messages, character);
    }

    /// <summary>Level wanted for every ability: the guide only names those of combat, so passive and city ones go to their maximum.</summary>
    public static IReadOnlyDictionary<string, int> Abilities(ProgressionTables t, CharacterGuide guide) => t.Abilities
        .Where(a => a.Key.Character == guide.CharacterId && a.Value.Count > 0)
        .Select(a => (a.Key.Ability, Max: ProgressionSystem.MaxAbility(a.Value)))
        .Select(a => (a.Ability, Level: guide.Abilities.TryGetValue(a.Ability, out int wanted) ? Math.Min(wanted, a.Max)
            : PlayerCharacter.IsPassiveAbility(a.Ability) || PlayerCharacter.IsCityAbility(a.Ability) ? a.Max : 0))
        .Where(a => a.Level > 0).ToDictionary(a => a.Ability, a => a.Level);

    /// <param name="parts">level, abilities, fork, modules; empty for all.</param>
    public static Outcome Apply(GameDataManager data, PlayerProfile player, string who, IReadOnlyCollection<string> parts, Func<string, uint> serialOf, long now, Random random)
    {
        if (player.Characters?.Any(c => c.CharacterId == who) != true) return Outcome.Refuse("la cuenta no tiene ese personaje");
        if (!data.Cultivation.Guides.TryGetValue(who, out var guide)) return Outcome.Refuse("el juego no trae una guía para ese personaje");
        bool Wants(string part) => parts.Count == 0 || parts.Contains(part);
        var t = data.Progression;
        var steps = new Steps(player);
        PlayerCharacter Now() => steps.Player.Characters!.First(c => c.CharacterId == who);

        if (Wants("level") && Now().Level < guide.Level) steps.Do(p => ProgressionSystem.SetLevel(t, p, who, guide.Level));
        if (Wants("abilities"))
            foreach (var (ability, wanted) in Abilities(t, guide))
            {
                int target = ProgressionSystem.ReachableAbility(t.Abilities[(who, ability)], Now(), wanted);
                if (target > Now().AbilityLevel(ability)) steps.Do(p => ProgressionSystem.SetAbility(t, p, who, ability, target));
            }
        if (Wants("fork") && guide.Forks.FirstOrDefault(t.Forks.ContainsKey) is { } best)
        {
            PlayerFork? Mine() => steps.Player.Forks?.Where(f => f.ForkId.Equals(best, StringComparison.OrdinalIgnoreCase) && (f.CharacterId is null || f.CharacterId == who))
                .OrderByDescending(f => f.CharacterId == who).ThenByDescending(f => f.Level).FirstOrDefault();
            if (Mine() is null)
                steps.Do(p =>
                {
                    var after = RewardSystem.Apply(data, p, [new(best, 1)]);
                    var messages = new List<Outgoing>();
                    ProgressionSystem.AddStacks(messages, p, after, Reason);
                    return new Outcome(after, best, messages);
                });
            if (Mine() is { } fork)
            {
                if (fork.Level < guide.ForkLevel) steps.Do(p => ProgressionSystem.SetForkLevel(t, p, fork.Serial, guide.ForkLevel));
                if (fork.CharacterId != who) steps.Do(p => ProgressionSystem.EquipFork(p, who, fork.Serial, serialOf));
            }
        }
        if (Wants("modules")) steps.Do(p => ModuleSystem.FitGuide(data, p, guide, serialOf, now, random));
        return ReferenceEquals(steps.Player, player) && steps.Refused is null ? Outcome.Refuse("ya tiene todo lo que recomienda el juego")
            : steps.Done($"{who}: build recomendada", who);
    }

    // ---- What is missing -------------------------------------------------------------------------------------------

    public static IReadOnlyList<Need> Missing(GameDataManager data, PlayerProfile player, IEnumerable<string> characters, Goal goal)
    {
        var t = data.Progression;
        var cost = new List<ItemCost>();
        long characterExp = 0, forkExp = 0, moduleExp = 0;
        // Returns the breakthrough that the level needs.
        int Stage(string pack, int level)
        {
            int stage = 0;
            while (t.Breakthroughs.TryGetValue($"{pack}_{stage}", out var row) && row.MaxLevel < level) stage++;
            return stage;
        }
        long Climb(string upgrade, string breakthrough, int level, long exp, int stage, int target)
        {
            while (target > level && !t.NeedExp.ContainsKey($"{upgrade}_{target}")) target--;
            if (target <= level) return 0;
            for (int s = stage + 1; s <= Stage(breakthrough, target); s++)
                if (t.Breakthroughs.TryGetValue($"{breakthrough}_{s}", out var row)) cost.AddRange(row.Cost);
            long need = -exp;
            for (int l = level + 1; l <= target; l++) need += t.NeedExp[$"{upgrade}_{l}"];
            return Math.Max(0, need);
        }

        foreach (string who in characters.Distinct())
        {
            if (!t.Characters.TryGetValue(who, out var info)) continue;
            var c = player.Characters?.FirstOrDefault(x => x.CharacterId == who) ?? new PlayerCharacter(who);
            characterExp += Climb(info.UpgradePack, info.BreakthroughPack, c.Level, c.Exp, c.BreakthroughLevel, goal.Level);
            foreach (var (key, levels) in t.Abilities.Where(a => a.Key.Character == who))
            {
                bool extra = PlayerCharacter.IsPassiveAbility(key.Ability) || PlayerCharacter.IsCityAbility(key.Ability);
                int target = extra ? goal.Extras ? ProgressionSystem.MaxAbility(levels) : 0 : Math.Min(goal.Ability, ProgressionSystem.MaxAbility(levels));
                for (int l = c.AbilityLevel(key.Ability); l < target; l++)
                    if (levels.TryGetValue(l, out var row)) cost.AddRange(row.Cost);
            }
            if (player.Forks?.FirstOrDefault(f => f.CharacterId == who) is { } fork && t.Forks.TryGetValue(fork.ForkId, out var forkInfo))
                forkExp += Climb(forkInfo.UpgradePack, forkInfo.BreakthroughPack, fork.Level, fork.Exp, fork.Breakthrough, goal.Fork);
            foreach (var module in ModuleSystem.Fitted(player, who))
                if (data.Equipment.Modules.TryGetValue(module.ItemId, out var moduleInfo) && Math.Min(goal.Module, moduleInfo.MaxLevel) is var to && to > module.Level)
                    moduleExp += Math.Max(0, data.Equipment.Experience(moduleInfo, module.Level, to) - module.Exp);
        }

        long Owned(string id) => player.Items?.Where(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount) ?? 0;
        var cards = new List<Need>();
        void Cards(long exp, Func<string, bool> kind)
        {
            var all = t.Items.Where(i => i.Value.Exp > 0 && kind(i.Key)).OrderByDescending(i => i.Value.Exp).ToList();
            if (exp <= 0 || all.Count == 0) return;
            var (id, big) = all[0];
            long amount = (exp + big.Exp - 1) / big.Exp;
            cards.Add(new Need(id, amount, all.Sum(i => Owned(i.Key) * i.Value.Exp) / big.Exp));
            cost.AddRange(big.ExpCost.Select(x => x with { Amount = x.Amount * amount }));
        }
        Cards(characterExp, id => id.StartsWith("CharacterUpMaterial", StringComparison.OrdinalIgnoreCase));
        Cards(forkExp, id => id.StartsWith("WeaponUpMaterial", StringComparison.OrdinalIgnoreCase));
        Cards(moduleExp, id => EquipmentTables.ExpCards.Contains(id, StringComparer.OrdinalIgnoreCase));
        return [.. cards, .. ProgressionSystem.Merge(cost).Select(r => new Need(t.ItemId(r.ItemId), r.Amount, Owned(r.ItemId))).OrderBy(n => n.ItemId, StringComparer.OrdinalIgnoreCase)];
    }
}
