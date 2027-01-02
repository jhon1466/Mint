using Mint.Database;
using Mint.GameServer.Data;

namespace Mint.GameServer.Systems;

/// <summary>
/// Attributes of a character with its weapon and modules (F-245, E-25). The formula gives the exact health and
/// attack of six official characters: base x (1 + percentages) + flat values, and the weapon counts as base attack.
/// </summary>
internal static class AttributeSystem
{
    /// <summary>Attributes that travel in GameplayAttributeSet besides health, attack and defence: handle, name and value without gear.</summary>
    public static readonly IReadOnlyList<(uint Handle, string Name, float Own)> Shared =
    [
        (15, "MagBase", 0), (25, "CritBase", 0.05f), (33, "CritDamageBase", 0.5f), (45, "ChargeGetEfficiencyBase", 1),
        (51, "DamageUpGeneralBase", 0), (59, "DamageUpCosmosBase", 0), (63, "DamageUpNatureBase", 0), (67, "DamageUpIncantationBase", 0),
        (71, "DamageUpChaosBase", 0), (75, "DamageUpPsycheBase", 0), (79, "DamageUpLakshanaBase", 0), (83, "DamageUpPsychicallyBase", 0),
        (203, "DefUp", 0), (205, "DefAdd", 0), (287, "UnbalIntensityBase", 0), (303, "HealUp", 0),
    ];

    /// <summary>Suit of the cartridge and how many pieces of the board count for it.</summary>
    public static (string? Suit, int Pieces) Suit(GameDataManager data, IReadOnlyList<PlayerModule> modules)
    {
        var fitted = modules.Select(m => data.Equipment.Modules.GetValueOrDefault(m.ItemId)).Where(m => m is not null).ToList();
        return fitted.FirstOrDefault(m => m!.Core) is { } core && data.Equipment.Suits.TryGetValue(core.Suit, out var suit)
            ? (core.Suit, fitted.Count(m => !m!.Core && suit.Shapes.Contains(m.Shape, StringComparer.OrdinalIgnoreCase))) : (null, 0);
    }

    public static CharacterStats Total(GameDataManager data, string characterId, CharacterStats own, PlayerFork? fork, IReadOnlyList<PlayerModule> modules, IEnumerable<string>? home = null)
    {
        var t = data.Equipment;
        var added = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, float value) => added[name] = added.GetValueOrDefault(name) + value;
        void Pack(string? id, int times = 1)
        {
            if (id is { Length: > 0 } && t.Modifies.TryGetValue(id, out var list))
                foreach (var (name, value) in list) Add(name, value * times);
        }

        if (fork is not null && data.Progression.Forks.TryGetValue(fork.ForkId, out var weapon))
        {
            Pack(t.ForkPacks.GetValueOrDefault($"{weapon.UpgradePack}_{fork.Level}"));
            Pack(t.ForkPacks.GetValueOrDefault($"{weapon.BreakthroughPack}_{fork.Breakthrough}"));
        }

        foreach (string id in home ?? []) Pack(id); // furniture that makes the team stronger (F-247)

        var fitted = modules.Select(m => (Module: m, Info: t.Modules.GetValueOrDefault(m.ItemId))).Where(m => m.Info is not null).ToList();
        foreach (var (module, info) in fitted)
        {
            foreach (string name in module.Base) Add(name, t.BaseValue(name, info!, module.Level) ?? 0);
            foreach (var random in module.Random.Take(ModuleSystem.OpenAttributes(info!, module.Level))) Add(random.Name, random.Value);
        }
        var pieces = fitted.Where(m => !m.Info!.Core).Select(m => m.Info!).ToList();
        if (t.Board(characterId) is { } board && pieces.Count(p => p.Cells.Count == board.OwnCells) is > 0 and var own2) Pack(board.Effect, own2);
        // A suit needs its cartridge; only the pieces with the shapes that it names count.
        if (fitted.FirstOrDefault(m => m.Info!.Core).Info is { } core && t.Suits.TryGetValue(core.Suit, out var suit))
        {
            int count = pieces.Count(p => suit.Shapes.Contains(p.Shape, StringComparer.OrdinalIgnoreCase));
            foreach (var step in suit.Steps.Where(s => count >= s.Pieces)) Pack(step.Modify);
        }

        float Get(string name) => added.GetValueOrDefault(name);
        float hp = own.Hp + Get("HPMaxBase"), atk = own.Atk + Get("AtkBase"), def = own.Def + Get("DefBase");
        return own with
        {
            BaseHp = hp, BaseAtk = atk, BaseDef = def,
            Hp = hp * (1 + Get("HPMaxUp")) + Get("HPMaxAdd"),
            Atk = atk * (1 + Get("AtkUp")) + Get("AtkAdd"),
            Def = def * (1 + Get("DefUp")) + Get("DefAdd"),
            Added = added,
        };
    }
}
