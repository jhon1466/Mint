using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>A message for the client: a PlayerState RPC or an inventory notification.</summary>
internal abstract record Outgoing;
internal record StateRpc(int Function, Action<RpcWriter> Args) : Outgoing { readonly bool _noted = RpcAudit.Note(4, Function, Args); }
/// <summary>A change of a map layer; the session remembers which ones are on.</summary>
internal sealed record LayerRpc(int Function, string Layer, int Action, Action<RpcWriter> Write) : StateRpc(Function, Write);
/// <summary>A replicated field of the PlayerState.</summary>
internal sealed record StateField(uint Handle, Action<BitWriter> Write) : Outgoing;
/// <summary>A PlayerController RPC.</summary>
internal sealed record ControllerRpc(int Function, Action<RpcWriter> Args) : Outgoing { readonly bool _noted = RpcAudit.Note(3, Function, Args); }
/// <summary>A PlayerController (3) or PlayerState (4) RPC about a placed actor, given to the writer as its NetGUID.</summary>
internal sealed record ActorReply(int Channel, int Function, ActorRef Target, Action<RpcWriter, ulong> Args) : Outgoing;
/// <summary>An RPC of the character in play about a placed actor, given to the writer as its NetGUID.</summary>
internal sealed record PawnActorReply(int Function, ActorRef Target, Action<RpcWriter, ulong> Args) : Outgoing;
/// <summary>The character in play begins the scene of an object that takes time to open (E-134).</summary>
internal sealed record SceneOrder(string Actor, float Seconds, Func<PlayerProfile, Outcome> Finish) : Outgoing;
/// <summary>An RPC of the AchievementComponent.</summary>
internal sealed record ComponentRpc(int Function, Action<RpcWriter> Args) : Outgoing;
/// <param name="Item">PlayerCharacter, BoardedCharacter, PlayerFork, PlayerModule, PlayerItem or null (notification without items).</param>
internal sealed record ItemNotice(int Type, object? Item, params Wrapper[] Parameters) : Outgoing;
/// <summary>ClientCharacterAwaken (238) for a live increase; the session fills the character UniqueId.</summary>
internal sealed record CharacterAwakenNotice(string CharacterId, int Level, string Effect, int Function) : Outgoing;
/// <summary>ClientCharacterUpgrade (243) for a level raised outside the upgrade screen; the session fills the character UniqueId.</summary>
internal sealed record CharacterLevelNotice(string CharacterId, int From, int To, int FromExp) : Outgoing;

/// <summary>Result of a request. <paramref name="Player"/> is null when it was refused and nothing changes.</summary>
internal sealed record Outcome(PlayerProfile? Player, string Description, IReadOnlyList<Outgoing> Messages, string? ChangedCharacter = null)
{
    /// <summary>One more step of a count that arrives dozens of times a second: it is saved with the next ones.</summary>
    public bool Step { get; init; }
    public static Outcome Refuse(string why) => new(null, why, []);
    /// <summary>Refused for lack of money, with the notice of the game: silence looks like a broken button (E-120).</summary>
    public static Outcome Poor(string why) => new(null, why, [HomeSystem.Notice("sys_goods_currency_not_enough")]);
    /// <summary>Same, for a cost of money and materials: the notice is only for the money, the materials that are missing are on the screen.</summary>
    public static Outcome Short(PlayerProfile player, IReadOnlyList<RewardSystem.Reward> cost, string why) =>
        cost.Any(c => c.ItemId.ToLowerInvariant() is "gold" or "fons" && RewardSystem.Spend(player, [c]) is null) ? Poor(why) : Refuse(why);
}

/// <summary>
/// Character, Fork and ability upgrades (F-157). Pure: costs come from the game tables, the answer order from
/// the 27/12 capture. Ability, Fork breakthrough and Fork star were not captured: their notifications follow the
/// parameters that the client's own handler reads (HTGame.exe RVA 0x9F98580, F-158).
/// </summary>
internal static class ProgressionSystem
{
    public const int CharacterAwakenFn = 584, CharacterBreakthroughFn = 586, BreakthroughRewardFn = 587, ForkChangeFn = 593, ForkRemoveFn = 594,
        CharacterUpgradeFn = 598, ForkBreakthroughFn = 669, ForkStrengthenFn = 674, ForkStarFn = 675, ForkLockFn = 671, ForksLockFn = 672,
        AbilityUpgradeFn = 890, AbilityUpgradeToFn = 891, DiscardFn = 627,
        ChangeEffectFn = 588, RemoveEffectFn = 595, FullExpUpgradeFn = 599;
    const int CityAbilityFn = 248, PassiveLearnedFn = 357;
    const int CharacterSolt = 1;
    const int MaxCount = 100_000;

    // ENotifyItemType
    internal const int Remove = 2;
    const int Add = 1, Amount = 8, CharacterExp = 9, CharacterLevel = 10, CharacterStage = 11, CharacterFork = 12,
        ForkCharacter = 13, ForkLock = 14, ForkLevel = 16, ForkExp = 17, ForkStage = 18, ForkStar = 19, AwakenLevel = 22, Ability = 23,
        AwakenEffect = 31, ItemToast = 34, PassiveAbility = 35, CityAbility = 38, StageReward = 53, StrengthenFinished = 70, ForkStageFinished = 71;
    // Reasons seen in the official notifications.
    const int UpgradeReason = 2002, AwakenReason = 2009;

    /// <summary>Runs a request, or returns null if the function belongs to another system.</summary>
    /// <param name="characterOf">Character of an item id of this session.</param>
    /// <param name="serialOf">Item serial of a character in this session.</param>
    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int function, RpcReader args,
        Func<uint, uint, string?> characterOf, Func<string, uint> serialOf, Random random)
    {
        PlayerCharacter? Character((uint Solt, uint Serial) id) =>
            characterOf(id.Solt, id.Serial) is { } name ? player.Characters?.FirstOrDefault(c => c.CharacterId == name) : null;
        PlayerFork? Fork((uint Solt, uint Serial) id) =>
            id.Solt == InventorySystem.ForkSolt ? player.Forks?.FirstOrDefault(f => f.Serial == id.Serial) : null;

        var unknown = Outcome.Refuse("unknown item");
        switch (function)
        {
            case CharacterUpgradeFn:
            {
                var id = args.ItemId();
                return Character(id) is { } c ? UpgradeCharacter(data.Progression, player, c, id, args.Materials(wide: true)) : unknown;
            }
            case FullExpUpgradeFn:
            {
                // The client asks for it when the experience already stored reaches the limit of the stage (RVA 0x96C2980).
                // Mint raises the level as soon as there is enough, so nothing is left to raise.
                return Character(args.ItemId()) is { } c ? Outcome.Refuse($"{c.CharacterId} is already at the level its experience gives ({c.Level})") : unknown;
            }
            case CharacterBreakthroughFn:
            {
                var id = args.ItemId();
                return Character(id) is { } c ? BreakCharacter(data, player, c, id) : unknown;
            }
            case BreakthroughRewardFn:
            {
                var id = args.ItemId();
                return Character(id) is { } c ? ClaimStage(data, player, c, args.Int32()) : unknown;
            }
            case CharacterAwakenFn:
            {
                var id = args.ItemId();
                return Character(id) is { } c ? Awaken(data, player, c, id, args.Name(), random) : unknown;
            }
            case ChangeEffectFn:
            {
                var id = args.ItemId();
                return Character(id) is { } c ? ChangeEffect(player, c, id, args.Int32(), args.Name()) : unknown;
            }
            case RemoveEffectFn:
            {
                var id = args.ItemId();
                return Character(id) is { } c ? RemoveEffect(player, c, id, args.Int32()) : unknown;
            }
            case AbilityUpgradeFn or AbilityUpgradeToFn:
            {
                if (Character(args.ItemId()) is not { } c) return unknown;
                string ability = args.Name();
                return UpgradeAbility(data.Progression, player, c, ability,
                    function == AbilityUpgradeToFn ? args.Int32() : c.AbilityLevel(ability) + 1);
            }
            case DiscardFn: return Discard(data.Progression, player, args.Materials(wide: true));
            case ForkRemoveFn:
            {
                var (character, fork) = (Character(args.ItemId()), Fork(args.ItemId()));
                return character is null || fork is null ? unknown : RemoveFork(player, character, fork);
            }
            case ForkChangeFn:
            {
                var (character, fork) = (Character(args.ItemId()), Fork(args.ItemId()));
                return character is null || fork is null ? unknown : ChangeFork(player, character, fork, serialOf);
            }
            case ForkStrengthenFn:
            {
                var id = args.ItemId();
                return Fork(id) is { } f ? StrengthenFork(data.Progression, player, f, id, args.Materials(wide: false)) : unknown;
            }
            case ForkBreakthroughFn:
            {
                var id = args.ItemId();
                return Fork(id) is { } f ? BreakFork(data, player, f, id) : unknown;
            }
            case ForkStarFn:
            {
                var id = args.ItemId();
                return Fork(id) is { } f ? StarFork(data.Progression, player, f, id, args.Materials(wide: false)) : unknown;
            }
            case ForkLockFn or ForksLockFn:
            {
                var ids = function == ForkLockFn ? [args.ItemId()] : args.ItemIds();
                bool on = args.Bool();
                var forks = ids.Select(Fork).ToList();
                if (forks.Count == 0 || forks.Contains(null)) return unknown;
                var changed = forks.OfType<PlayerFork>().DistinctBy(f => f.Serial).Where(f => f.Locked != on).Select(f => f with { Locked = on }).ToList();
                return new Outcome(changed.Aggregate(player, With), $"{changed.Count} Forks {(on ? "locked" : "unlocked")}", [.. changed.Select(f => new ItemNotice(ForkLock, f, Wrapper.Bool(on)))]);
            }
            default: return null;
        }
    }

    /// <summary>Items thrown away (official server, RVA 0x84B3200): all of them or none.</summary>
    static Outcome Discard(ProgressionTables t, PlayerProfile player, List<((uint Solt, uint Serial) Id, long Amount)> chosen)
    {
        if (chosen.Count is 0 or > 100) return Outcome.Refuse("nothing to throw away");
        var gone = new List<RewardSystem.Reward>();
        foreach (var (id, amount) in chosen)
        {
            var item = id.Solt == InventorySystem.StackSolt ? player.Items?.FirstOrDefault(i => i.Serial == id.Serial) : null;
            if (item is null || amount < 1 || amount > item.Amount) return Outcome.Refuse("unknown item or amount");
            if (t.Items.GetValueOrDefault(item.ItemId) is not { CanDiscard: true }) return Outcome.Refuse($"{item.ItemId} cannot be thrown away");
            gone.Add(new RewardSystem.Reward(item.ItemId, amount));
        }
        if (RewardSystem.Spend(player, gone) is not { } left) return Outcome.Refuse("not enough items");
        var messages = new List<Outgoing>();
        AddStacks(messages, player, left, DiscardReason);
        messages.Add(new StateRpc(AppearanceSystem.MessageFn, w => w.Text("ui_discard_success").Default().Name("Common")));
        return new Outcome(left, $"thrown away: {string.Join(", ", gone.Select(g => $"{g.ItemId} x{g.Amount}"))}", messages);
    }

    const int DiscardReason = 0x81D;
    internal static Outcome UpgradeCharacter(ProgressionTables t, PlayerProfile player, PlayerCharacter c, (uint, uint) id,
        List<((uint Solt, uint Serial) Id, long Amount)> materials)
    {
        if (!t.Characters.TryGetValue(c.CharacterId, out var info) ||
            !t.Breakthroughs.TryGetValue($"{info.BreakthroughPack}_{c.BreakthroughLevel}", out var stage))
            return Outcome.Refuse($"{c.CharacterId} has no upgrade data");
        if (Feed(t, player, materials, "CharacterUpMaterial") is not { } feed) return Outcome.Refuse("materials");
        if (Raise(t, info.UpgradePack, c.Level, c.Exp, feed.Exp, stage.MaxLevel) is not { } r) return Outcome.Refuse("level limit reached");
        if (RewardSystem.Spend(player, feed.Cost) is not { } paid) return Outcome.Short(player, feed.Cost, "not enough gold or materials");

        var updated = c with { Level = r.Level, Exp = r.Exp };
        var messages = new List<Outgoing>
        {
            new StateRpc(243, w => w.ItemId(id.Item1, id.Item2).Int32(c.Level).Int32(r.Level).Int32((int)c.Exp).Int32((int)r.Exp).EmptyArray()),
        };
        AddStacks(messages, player, paid, UpgradeReason);
        if (r.Level != c.Level) messages.Add(new ItemNotice(CharacterLevel, updated, Wrapper.Int32(r.Level)));
        // The official server sends the experience after the level even when it stays at 0: the screen redraws with it (E-140).
        if (r.Level != c.Level || r.Exp != c.Exp) messages.Add(new ItemNotice(CharacterExp, updated, Wrapper.Int32((int)r.Exp)));
        return new Outcome(With(paid, updated), $"{c.CharacterId} level {c.Level} -> {r.Level}", messages, c.CharacterId);
    }

    static Outcome BreakCharacter(GameDataManager data, PlayerProfile player, PlayerCharacter c, (uint, uint) id)
    {
        var t = data.Progression;
        if (!t.Characters.TryGetValue(c.CharacterId, out var info) ||
            !t.Breakthroughs.TryGetValue($"{info.BreakthroughPack}_{c.BreakthroughLevel}", out var current) ||
            !t.Breakthroughs.TryGetValue($"{info.BreakthroughPack}_{c.BreakthroughLevel + 1}", out var next))
            return Outcome.Refuse("no further breakthrough");
        if (c.Level < current.MaxLevel) return Outcome.Refuse($"needs level {current.MaxLevel}");
        if (AppraisalSystem.Highest(data, player) < next.WorldLevel) return Outcome.Refuse($"needs world level {next.WorldLevel}");
        if (Pay(player, next.Cost) is not { } paid) return Outcome.Short(player, Merge(next.Cost), "not enough gold or materials");

        var updated = c with { BreakthroughLevel = c.BreakthroughLevel + 1 };
        var messages = new List<Outgoing>
        {
            new StateRpc(241, w => w.ItemId(id.Item1, id.Item2).Int32(c.BreakthroughLevel).Int32(updated.BreakthroughLevel)),
        };
        AddStacks(messages, player, paid, UpgradeReason);
        messages.Add(new ItemNotice(CharacterStage, updated, Wrapper.Int32(updated.BreakthroughLevel)));
        return new Outcome(With(paid, updated), $"{c.CharacterId} breakthrough {updated.BreakthroughLevel}", messages, c.CharacterId);
    }

    /// <summary>GM: sets the level, with the breakthrough that the level needs.</summary>
    public static Outcome SetLevel(ProgressionTables t, PlayerProfile player, string characterId, int level)
    {
        if (player.Characters?.FirstOrDefault(x => x.CharacterId == characterId) is not { } c) return Outcome.Refuse("la cuenta no tiene ese personaje");
        if (!t.Characters.TryGetValue(characterId, out var info)) return Outcome.Refuse("ese personaje no tiene datos de mejora");
        int stage = 0;
        while (t.Breakthroughs.TryGetValue($"{info.BreakthroughPack}_{stage}", out var row) && row.MaxLevel < level) stage++;
        if (level < 1 || !t.Breakthroughs.ContainsKey($"{info.BreakthroughPack}_{stage}")) return Outcome.Refuse($"el nivel {level} no existe");
        if (c.Level == level) return Outcome.Refuse($"ya está en el nivel {level}");
        var updated = c with { Level = level, Exp = 0, BreakthroughLevel = stage };
        var messages = new List<Outgoing>();
        if (level > c.Level) messages.Add(new CharacterLevelNotice(characterId, c.Level, level, (int)c.Exp));
        messages.AddRange(new Outgoing[]
        {
            new ItemNotice(CharacterStage, updated, Wrapper.Int32(stage)),
            new ItemNotice(CharacterLevel, updated, Wrapper.Int32(level)),
            new ItemNotice(CharacterExp, updated, Wrapper.Int32(0)),
        });
        return new Outcome(With(player, updated), $"{characterId}: nivel {c.Level} -> {level}", messages, characterId);
    }

    /// <summary>GM: sets the breakthrough directly and keeps the level inside that stage's range.</summary>
    public static Outcome SetBreakthrough(ProgressionTables t, PlayerProfile player, string characterId, int stage)
    {
        if (player.Characters?.FirstOrDefault(x => x.CharacterId == characterId) is not { } c) return Outcome.Refuse("la cuenta no tiene ese personaje");
        if (!t.Characters.TryGetValue(characterId, out var info)) return Outcome.Refuse("ese personaje no tiene datos de mejora");
        if (stage < 0 || !t.Breakthroughs.TryGetValue($"{info.BreakthroughPack}_{stage}", out var target))
            return Outcome.Refuse($"la ruptura {stage} no existe");
        int minLevel = 1;
        if (stage > 0)
        {
            if (!t.Breakthroughs.TryGetValue($"{info.BreakthroughPack}_{stage - 1}", out var previous))
                return Outcome.Refuse($"faltan los datos de la ruptura {stage - 1}");
            minLevel = previous.MaxLevel;
        }
        int level = Math.Clamp(c.Level, minLevel, target.MaxLevel);
        if (c.BreakthroughLevel == stage && c.Level == level)
            return Outcome.Refuse($"ya está en ruptura {stage} y nivel {level}");
        var updated = c with { Level = level, Exp = 0, BreakthroughLevel = stage };
        var messages = new List<Outgoing>();
        if (stage != c.BreakthroughLevel) messages.Add(new ItemNotice(CharacterStage, updated, Wrapper.Int32(stage)));
        if (level != c.Level)
        {
            messages.Add(new ItemNotice(CharacterLevel, updated, Wrapper.Int32(level)));
            messages.Add(new ItemNotice(CharacterExp, updated, Wrapper.Int32(0)));
        }
        return new Outcome(With(player, updated), $"{characterId}: ruptura {c.BreakthroughLevel} -> {stage}", messages, characterId);
    }

    /// <summary>GM: sets the awakening level. The effects chosen by the player stay; new levels take the first unused one.</summary>
    public static Outcome SetAwaken(GameDataManager data, PlayerProfile player, string characterId, int awaken)
    {
        if (player.Characters?.FirstOrDefault(x => x.CharacterId == characterId) is not { } c) return Outcome.Refuse("la cuenta no tiene ese personaje");
        if (!data.Progression.Characters.TryGetValue(characterId, out var info)) return Outcome.Refuse("ese personaje no tiene datos de mejora");
        if (awaken < 0 || awaken > info.MaxAwaken) return Outcome.Refuse($"el despertar {awaken} no existe");
        if (c.AwakenLevel == awaken) return Outcome.Refuse($"ya está en despertar {awaken}");
        var updated = c.WithAwakening(awaken);
        var messages = new List<Outgoing>();
        if (awaken > c.AwakenLevel)
            messages.Add(new CharacterAwakenNotice(characterId, awaken, $"Effect{updated.EffectSlots()[awaken - 1]}", 238));
        messages.AddRange(new Outgoing[]
        {
            new ItemNotice(AwakenEffect, updated, Wrapper.AwakenEffects(InventorySystem.AwakenEffectData(awaken, updated.EffectSlots()))),
            new ItemNotice(AwakenLevel, updated, Wrapper.Int32(awaken)),
        });
        return new Outcome(With(player, updated), $"{characterId}: despertar {c.AwakenLevel} -> {awaken}", messages, characterId);
    }

    public static int MaxAbility(IReadOnlyDictionary<int, AbilityLevelInfo> levels) => levels.Count == 0 ? 0 : levels.Keys.Max() + 1;

    /// <summary>Highest level up to <paramref name="target"/> that the ascension and the awakening allow.</summary>
    public static int ReachableAbility(IReadOnlyDictionary<int, AbilityLevelInfo> levels, PlayerCharacter c, int target)
    {
        for (int l = 0; l < target; l++) // passive and city abilities start at 0
            if (levels.TryGetValue(l, out var row) && (c.BreakthroughLevel < row.Breakthrough || c.AwakenLevel < row.Awaken)) return l;
        return target;
    }

    /// <summary>GM: gives an owned weapon to a character.</summary>
    public static Outcome EquipFork(PlayerProfile player, string characterId, uint serial, Func<string, uint> serialOf)
    {
        if (player.Characters?.FirstOrDefault(x => x.CharacterId == characterId) is not { } c) return Outcome.Refuse("la cuenta no tiene ese personaje");
        if (player.Forks?.FirstOrDefault(f => f.Serial == serial) is not { } fork) return Outcome.Refuse("la cuenta no tiene ese disco");
        return fork.CharacterId == characterId ? Outcome.Refuse("ya lleva ese disco") : ChangeFork(player, c, fork, serialOf);
    }

    internal static Outcome TakeOffFork(PlayerProfile player, string characterId, uint serial) =>
        player.Characters?.FirstOrDefault(x => x.CharacterId == characterId) is { } c && player.Forks?.FirstOrDefault(f => f.Serial == serial) is { } fork ? RemoveFork(player, c, fork) : Outcome.Refuse("unknown character or weapon");

    /// <summary>GM: sets the level of a weapon, with the breakthrough that the level needs.</summary>
    public static Outcome SetForkLevel(ProgressionTables t, PlayerProfile player, uint serial, int level)
    {
        if (player.Forks?.FirstOrDefault(f => f.Serial == serial) is not { } fork) return Outcome.Refuse("la cuenta no tiene ese disco");
        if (!t.Forks.TryGetValue(fork.ForkId, out var info)) return Outcome.Refuse("ese disco no tiene datos de mejora");
        int stage = 0;
        while (t.Breakthroughs.TryGetValue($"{info.BreakthroughPack}_{stage}", out var row) && row.MaxLevel < level) stage++;
        if (level < 1 || stage > info.MaxBreakthrough || !t.Breakthroughs.ContainsKey($"{info.BreakthroughPack}_{stage}")) return Outcome.Refuse($"el nivel {level} no existe");
        if (fork.Level == level) return Outcome.Refuse($"ya está en el nivel {level}");
        var updated = fork with { Level = level, Exp = 0, Breakthrough = stage };
        return new Outcome(With(player, updated), $"{fork.ForkId}: nivel {fork.Level} -> {level}",
            [new ItemNotice(ForkStage, updated, Wrapper.Int32(stage)), new ItemNotice(ForkLevel, updated, Wrapper.Int32(level)), new ItemNotice(ForkExp, updated, Wrapper.Int32(0))], fork.CharacterId);
    }

    /// <summary>GM: raises an ability without its cost, with the same notices as when playing. Its ascension and awakening are still needed.</summary>
    public static Outcome SetAbility(ProgressionTables t, PlayerProfile player, string characterId, string ability, int target)
    {
        if (player.Characters?.FirstOrDefault(x => x.CharacterId == characterId) is not { } c) return Outcome.Refuse("la cuenta no tiene ese personaje");
        if (!t.Abilities.TryGetValue((characterId, ability), out var levels)) return Outcome.Refuse("ese personaje no tiene esa habilidad");
        int level = c.AbilityLevel(ability), max = MaxAbility(levels);
        if (target < 1 || target > max) return Outcome.Refuse($"el nivel debe estar entre 1 y {max}");
        if (target <= level) return Outcome.Refuse($"la habilidad ya es nivel {level}; solo se puede subir");
        for (int l = level; l < target; l++)
            if (levels.TryGetValue(l, out var row) && (c.BreakthroughLevel < row.Breakthrough || c.AwakenLevel < row.Awaken))
                return Outcome.Refuse($"el nivel {l + 1} necesita ascenso {row.Breakthrough}" + (row.Awaken > 0 ? $" y despertar {row.Awaken}" : ""));
        return RaiseAbility(player, player, c, ability, level, target);
    }

    static Outcome ClaimStage(GameDataManager data, PlayerProfile player, PlayerCharacter c, int stage)
    {
        if (stage < 1 || stage > c.BreakthroughLevel || c.BreakthroughRewards?.Contains(stage) == true ||
            !data.Progression.Characters.TryGetValue(c.CharacterId, out var info) ||
            !data.Progression.Breakthroughs.TryGetValue($"{info.BreakthroughPack}_{stage}", out var row) || row.Rewards.Count == 0)
            return Outcome.Refuse($"breakthrough reward {stage} not available");
        var updated = c with { BreakthroughRewards = [.. c.BreakthroughRewards ?? [], stage] };
        var rewards = row.Rewards.Select(r => new RewardSystem.Reward(r.ItemId, r.Amount)).ToList();
        var after = RewardSystem.Apply(data, With(player, updated), rewards);
        var messages = new List<Outgoing> { Popup(rewards), new ItemNotice(StageReward, updated, Wrapper.Int32(stage)) };
        AddStacks(messages, player, after, UpgradeReason);
        return new Outcome(after, $"{c.CharacterId} breakthrough reward {stage}", messages);
    }

    static int? EffectNumber(string effect) =>
        Enumerable.Range(1, PlayerCharacter.EffectCount).Where(i => effect.Equals($"Effect{i}", StringComparison.OrdinalIgnoreCase)).Select(i => (int?)i).FirstOrDefault();

    /// <summary>
    /// Another effect for a level already awakened. It is free, and the screen never offers one that another level uses
    /// (RVA 0x9659860). The answer is ClientCharacterAwakenChange, whose handler shows the success message (RVA 0xA011530).
    /// </summary>
    static Outcome ChangeEffect(PlayerProfile player, PlayerCharacter c, (uint, uint) id, int level, string effect)
    {
        var slots = c.EffectSlots().Take(c.AwakenLevel).ToList();
        if (level < 1 || level > slots.Count) return Outcome.Refuse($"awakening {level} not reached");
        if (EffectNumber(effect) is not { } chosen || slots.Contains(chosen)) return Outcome.Refuse($"{effect} does not exist or is in use");
        slots[level - 1] = chosen;
        var updated = c.WithAwakening(c.AwakenLevel, slots);
        return new Outcome(With(player, updated), $"{c.CharacterId} awakening {level} uses {effect}",
        [
            new StateRpc(239, w => w.ItemId(id.Item1, id.Item2).Int32(level).Name($"Effect{chosen}")),
            new ItemNotice(AwakenEffect, updated, Wrapper.AwakenEffects(InventorySystem.AwakenEffectData(c.AwakenLevel, updated.EffectSlots()))),
        ], c.CharacterId);
    }

    /// <summary>
    /// Takes the effect of a level away (E-121). The level stays awakened and its slot stays open without a name: the screen stops looking at the
    /// first closed slot (RVA 0x9664AD0) and, for an open one without a name, offers an effect not in use (RVA 0x9651870). The answer is
    /// ClientCharacterAwakenRemove, whose handler shows "ui_awaken_effect_removed_success" (RVA 0xA011620).
    /// </summary>
    static Outcome RemoveEffect(PlayerProfile player, PlayerCharacter c, (uint, uint) id, int level)
    {
        var slots = c.EffectSlots().Take(c.AwakenLevel).ToList();
        if (level < 1 || level > slots.Count) return Outcome.Refuse($"awakening {level} not reached");
        if (slots[level - 1] == 0) return Outcome.Refuse($"awakening {level} has no effect");
        slots[level - 1] = 0;
        var updated = c.WithAwakening(c.AwakenLevel, slots);
        return new Outcome(With(player, updated), $"{c.CharacterId} awakening {level} without effect",
        [
            new StateRpc(240, w => w.ItemId(id.Item1, id.Item2).Int32(level).Name("None")),
            new ItemNotice(AwakenEffect, updated, Wrapper.AwakenEffects(InventorySystem.AwakenEffectData(c.AwakenLevel, updated.EffectSlots()))),
        ], c.CharacterId);
    }

    static Outcome Awaken(GameDataManager data, PlayerProfile player, PlayerCharacter c, (uint, uint) id, string effect, Random random)
    {
        int next = c.AwakenLevel + 1;
        if (!data.Progression.Characters.TryGetValue(c.CharacterId, out var info) || info.AwakenCost.Count == 0 || next > info.MaxAwaken)
            return Outcome.Refuse("no further awakening");
        // Each awakening activates the effect the player chooses among those not in use (E-63).
        var active = c.EffectSlots().Take(c.AwakenLevel).ToList();
        if (EffectNumber(effect) is not { } chosen || active.Contains(chosen)) return Outcome.Refuse($"{effect} does not exist or is in use");
        if (Pay(player, info.AwakenCost) is not { } paid) return Outcome.Refuse("not enough awakening items");

        var updated = c.WithAwakening(next, [.. active, chosen]);
        IReadOnlyList<RewardSystem.Reward> rewards = [];
        if (info.AwakenDrops.TryGetValue(next, out var drop))
            rewards = RewardSystem.Resolve(data, drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) ?? [];
        var after = With(paid, updated);
        if (rewards.Count > 0) after = RewardSystem.Apply(data, after, rewards);
        var messages = new List<Outgoing>
        {
            new StateRpc(238, w => w.ItemId(id.Item1, id.Item2).Int32(next).Name(effect).Awards(Awards(rewards))),
        };
        AddStacks(messages, player, after, AwakenReason);
        messages.Add(new ItemNotice(AwakenEffect, updated, Wrapper.AwakenEffects(InventorySystem.AwakenEffectData(next, updated.EffectSlots()))));
        messages.Add(new ItemNotice(AwakenLevel, updated, Wrapper.Int32(next)));
        return new Outcome(after, $"{c.CharacterId} awakening {next}", messages, c.CharacterId);
    }

    static Outcome UpgradeAbility(ProgressionTables t, PlayerProfile player, PlayerCharacter c, string ability, int target)
    {
        if (!t.Abilities.TryGetValue((c.CharacterId, ability), out var levels)) return Outcome.Refuse($"unknown ability {ability}");
        int level = c.AbilityLevel(ability);
        if (target <= level) return Outcome.Refuse("ability level already reached");
        var cost = new List<ItemCost>();
        for (int l = level; l < target; l++)
        {
            if (!levels.TryGetValue(l, out var row)) return Outcome.Refuse("ability at its limit");
            if (c.BreakthroughLevel < row.Breakthrough || c.AwakenLevel < row.Awaken)
                return Outcome.Refuse($"needs breakthrough {row.Breakthrough} and awakening {row.Awaken}");
            cost.AddRange(row.Cost);
        }
        if (Pay(player, cost) is not { } paid) return Outcome.Short(player, Merge(cost), "not enough gold or materials");
        return RaiseAbility(player, paid, c, ability, level, target);
    }

    static Outcome RaiseAbility(PlayerProfile player, PlayerProfile paid, PlayerCharacter c, string ability, int level, int target)
    {
        var updated = c with { Abilities = new Dictionary<string, int>(c.Abilities ?? []) { [ability] = target } };
        var messages = new List<Outgoing>();
        AddStacks(messages, player, paid, UpgradeReason);
        if (PlayerCharacter.IsPassiveAbility(ability))
        {
            messages.Add(new ItemNotice(PassiveAbility, updated, Wrapper.Name(ability)));
            messages.Add(new StateRpc(PassiveLearnedFn, w => w.Name(c.CharacterId).Name(ability)));
        }
        else if (PlayerCharacter.IsCityAbility(ability))
        {
            for (int l = level + 1; l <= target; l++) messages.Add(new ItemNotice(CityAbility, updated, Wrapper.Name(ability), Wrapper.Int32(l)));
            messages.Add(new StateRpc(CityAbilityFn, w => w.Name(c.CharacterId).Name(ability)));
        }
        else messages.Add(new ItemNotice(Ability, updated, Wrapper.Name(ability), Wrapper.Int32(target)));
        return new Outcome(With(paid, updated), $"{c.CharacterId} {ability} level {target}", messages);
    }

    /// <summary>Equips a Fork. If another character carried it, both swap so that nobody is left without one.</summary>
    /// <summary>ServerCharacterForkUnequiped: the character is left without a weapon, and the weapon without an owner (RVA 0x847F070).</summary>
    static Outcome RemoveFork(PlayerProfile player, PlayerCharacter c, PlayerFork fork)
    {
        if (fork.CharacterId != c.CharacterId) return Outcome.Refuse($"{c.CharacterId} does not carry that weapon");
        var released = fork with { CharacterId = null };
        return new Outcome(player with { Forks = [.. player.Forks!.Select(f => f.Serial == fork.Serial ? released : f)] }, $"{c.CharacterId} leaves {fork.ForkId}",
            [new ItemNotice(CharacterFork, c, Wrapper.ItemId(0, 0)), new ItemNotice(ForkCharacter, released, Wrapper.ItemId(0, 0))], c.CharacterId);
    }

    static Outcome ChangeFork(PlayerProfile player, PlayerCharacter c, PlayerFork fork, Func<string, uint> serialOf)
    {
        if (fork.CharacterId == c.CharacterId) return Outcome.Refuse("already equipped");
        var old = player.Forks!.FirstOrDefault(f => f.CharacterId == c.CharacterId);
        var other = fork.CharacterId is null ? null : player.Characters!.FirstOrDefault(x => x.CharacterId == fork.CharacterId);
        var equipped = fork with { CharacterId = c.CharacterId };
        var released = old is null ? null : old with { CharacterId = other?.CharacterId };
        var forks = player.Forks!.Select(f => f.Serial == fork.Serial ? equipped : f.Serial == old?.Serial ? released! : f).ToList();
        var messages = new List<Outgoing>();
        Wrapper Owner(string? id) => id is null ? Wrapper.ItemId(0, 0) : Wrapper.ItemId(CharacterSolt, serialOf(id));
        if (released is not null) messages.Add(new ItemNotice(ForkCharacter, released, Owner(released.CharacterId)));
        if (other is not null)
            messages.Add(new ItemNotice(CharacterFork, other, released is null ? Wrapper.ItemId(0, 0) : Wrapper.ItemId(InventorySystem.ForkSolt, released.Serial)));
        messages.Add(new ItemNotice(CharacterFork, c, Wrapper.ItemId(InventorySystem.ForkSolt, fork.Serial)));
        messages.Add(new ItemNotice(ForkCharacter, equipped, Owner(c.CharacterId)));
        return new Outcome(player with { Forks = forks }, $"{c.CharacterId} carries {fork.ForkId}", messages, c.CharacterId);
    }

    static Outcome StrengthenFork(ProgressionTables t, PlayerProfile player, PlayerFork f, (uint, uint) id,
        List<((uint Solt, uint Serial) Id, long Amount)> materials)
    {
        if (!t.Forks.TryGetValue(f.ForkId, out var info) || !t.Breakthroughs.TryGetValue($"{info.BreakthroughPack}_{f.Breakthrough}", out var stage))
            return Outcome.Refuse($"{f.ForkId} has no upgrade data");
        if (Feed(t, player, materials, "WeaponUpMaterial") is not { } feed) return Outcome.Refuse("materials");
        if (Raise(t, info.UpgradePack, f.Level, f.Exp, feed.Exp, stage.MaxLevel) is not { } r) return Outcome.Refuse("level limit reached");
        if (RewardSystem.Spend(player, feed.Cost) is not { } paid) return Outcome.Short(player, feed.Cost, "not enough gold or materials");
        var updated = f with { Level = r.Level, Exp = (int)r.Exp };
        var messages = new List<Outgoing>
        {
            new StateRpc(306, w => w.ItemId(id.Item1, id.Item2).Int32(f.Level).Int32(r.Level).Int32(f.Exp).Int32((int)r.Exp).EmptyArray()),
        };
        AddStacks(messages, player, paid, UpgradeReason);
        if (r.Level != f.Level) messages.Add(new ItemNotice(ForkLevel, updated, Wrapper.Int32(r.Level)));
        if (r.Level != f.Level || r.Exp != f.Exp) messages.Add(new ItemNotice(ForkExp, updated, Wrapper.Int32((int)r.Exp)));
        messages.Add(new ItemNotice(StrengthenFinished, null));
        return new Outcome(With(paid, updated), $"{f.ForkId} level {f.Level} -> {r.Level}", messages, f.CharacterId);
    }

    static Outcome BreakFork(GameDataManager data, PlayerProfile player, PlayerFork f, (uint, uint) id)
    {
        var t = data.Progression;
        if (!t.Forks.TryGetValue(f.ForkId, out var info) || f.Breakthrough >= info.MaxBreakthrough ||
            !t.Breakthroughs.TryGetValue($"{info.BreakthroughPack}_{f.Breakthrough}", out var current) ||
            !t.Breakthroughs.TryGetValue($"{info.BreakthroughPack}_{f.Breakthrough + 1}", out var next))
            return Outcome.Refuse("no further breakthrough");
        if (f.Level < current.MaxLevel) return Outcome.Refuse($"needs level {current.MaxLevel}");
        if (Pay(player, next.Cost) is not { } paid) return Outcome.Short(player, Merge(next.Cost), "not enough gold or materials");
        var updated = f with { Breakthrough = f.Breakthrough + 1 };
        var messages = new List<Outgoing>
        {
            new StateRpc(303, w => w.ItemId(id.Item1, id.Item2).Int32(f.Breakthrough).Int32(updated.Breakthrough)),
        };
        AddStacks(messages, player, paid, UpgradeReason);
        messages.Add(new ItemNotice(ForkStage, updated, Wrapper.Int32(updated.Breakthrough)));
        messages.Add(new ItemNotice(ForkStageFinished, null));
        return new Outcome(With(paid, updated), $"{f.ForkId} breakthrough {updated.Breakthrough}", messages, f.CharacterId);
    }

    /// <summary>Star upgrade: every star consumes one spare copy of the same Fork and the gold of its row.</summary>
    static Outcome StarFork(ProgressionTables t, PlayerProfile player, PlayerFork f, (uint, uint) id,
        List<((uint Solt, uint Serial) Id, long Amount)> copies)
    {
        var used = copies.Select(m => player.Forks!.FirstOrDefault(x => m.Id.Solt == InventorySystem.ForkSolt && x.Serial == m.Id.Serial && m.Amount == 1)).ToList();
        if (used.Count == 0 || used.Distinct().Count() != used.Count || used.Any(x => x is null || x.Serial == f.Serial ||
            x.Locked || x.CharacterId is not null || x.Star != 1 || !x.ForkId.Equals(f.ForkId, StringComparison.OrdinalIgnoreCase)))
            return Outcome.Refuse("needs spare copies of the same Fork");
        int target = f.Star + used.Count;
        if (!t.Forks.TryGetValue(f.ForkId, out var info) || target > info.MaxStar) return Outcome.Refuse("star limit");
        var cost = new List<ItemCost>();
        for (int star = f.Star + 1; star <= target; star++)
        {
            if (!t.StarCost.TryGetValue($"{info.StarPack}_{star}", out var row)) return Outcome.Refuse("star data missing");
            cost.AddRange(row);
        }
        if (Pay(player, cost) is not { } paid) return Outcome.Short(player, Merge(cost), "not enough gold");
        var updated = f with { Star = target };
        var after = With(paid with { Forks = paid.Forks!.Where(x => used.All(u => u!.Serial != x.Serial)).ToList() }, updated);
        var messages = new List<Outgoing> { new StateRpc(307, w => w.ItemId(id.Item1, id.Item2).Int32(f.Star).Int32(target)) };
        AddStacks(messages, player, after, UpgradeReason);
        messages.Add(new ItemNotice(ForkStar, updated, Wrapper.Int32(target)));
        return new Outcome(after, $"{f.ForkId} star {target}", messages, f.CharacterId);
    }

    /// <summary>Experience and total price (cards and gold) of upgrade materials; null if any is not valid.</summary>
    static (long Exp, List<RewardSystem.Reward> Cost)? Feed(ProgressionTables t, PlayerProfile player,
        List<((uint Solt, uint Serial) Id, long Amount)> materials, string family)
    {
        if (materials.Count == 0) return null;
        long exp = 0;
        var cost = new List<ItemCost>();
        foreach (var (id, amount) in materials)
        {
            var item = id.Solt == InventorySystem.StackSolt ? player.Items?.FirstOrDefault(i => i.Serial == id.Serial) : null;
            if (item is null || amount is < 1 or > MaxCount || !item.ItemId.StartsWith(family, StringComparison.OrdinalIgnoreCase) ||
                !t.Items.TryGetValue(item.ItemId, out var info) || info.Exp <= 0) return null;
            exp += info.Exp * amount;
            cost.Add(new ItemCost(item.ItemId, amount));
            cost.AddRange(info.ExpCost.Select(c => c with { Amount = c.Amount * amount }));
        }
        return (exp, Merge(cost));
    }

    /// <summary>Applies experience. What is left over at the level limit is lost, as the official server does.</summary>
    static (int Level, long Exp)? Raise(ProgressionTables t, string pack, int level, long exp, long gained, int limit)
    {
        if (level >= limit) return null;
        exp += gained;
        while (level < limit && t.NeedExp.TryGetValue($"{pack}_{level + 1}", out int need) && exp >= need)
        {
            exp -= need;
            level++;
        }
        return (level, level >= limit ? 0 : exp);
    }

    internal static List<RewardSystem.Reward> Merge(IEnumerable<ItemCost> cost) =>
        cost.GroupBy(c => c.ItemId, StringComparer.OrdinalIgnoreCase).Select(g => new RewardSystem.Reward(g.Key, g.Sum(c => c.Amount))).ToList();

    static PlayerProfile? Pay(PlayerProfile player, IReadOnlyList<ItemCost> cost) => RewardSystem.Spend(player, Merge(cost));

    static PlayerProfile With(PlayerProfile player, PlayerCharacter c) =>
        player with { Characters = player.Characters!.Select(x => x.CharacterId == c.CharacterId ? c : x).ToList() };
    static PlayerProfile With(PlayerProfile player, PlayerFork f) =>
        player with { Forks = player.Forks!.Select(x => x.Serial == f.Serial ? f : x).ToList() };

    static List<(string, long)> Awards(IReadOnlyList<RewardSystem.Reward> rewards) => rewards.Select(r => (r.ItemId, r.Amount)).ToList();

    /// <summary>ClientCommonAwardPopUpRPC with the default window.</summary>
    public static StateRpc Popup(IReadOnlyList<RewardSystem.Reward> rewards) =>
        new(254, w => w.Awards(Awards(rewards)).Default().ExplicitZero());

    /// <summary>First "Cost" of EHTOutputPathType. The client leaves the item in the bag when a removal has a smaller reason (HTGame.exe RVA 0x7C26780, F-295).</summary>
    internal const int FirstCost = 2000;
    const int CostShop = 2003, CostLottery = 2010, CostCooking = 2018, CostUsedUp = 2026, CostClaw = 2043;

    /// <summary>Takes an item out of the client's bag. A reason to add items is changed to its cost.</summary>
    internal static ItemNotice Removal(object item, int reason) => new(Remove, item, Wrapper.Int32(reason >= FirstCost ? reason : reason switch
    {
        17 => CostShop,         // Add_ShopBuy
        27 or 29 => CostLottery, // Add_Lottery and Add_LotteryDecomposeItem
        0xA2 => CostCooking,
        75 => CostClaw,         // Add_ClawMachine
        _ => CostUsedUp,        // Cost_SetAmountZero
    }));

    /// <summary>Set by the checks: what each change of the account forgot to tell.</summary>
    internal static Action<string>? Forgotten = Environment.GetEnvironmentVariable("MINT_TOLD_AUDIT") is { Length: > 0 } file ? line => File.AppendAllText($"{file}.{Environment.ProcessId}", line + "\n") : null;

    /// <summary>
    /// Last step of every change of the account (E-120): a stack that changed and was not told leaves the client with an old balance, and it
    /// offers purchases that the server must refuse. Whatever is missing, or was told with an amount that is no longer true, is told here.
    /// </summary>
    public static Outcome Complete(PlayerProfile before, Outcome outcome)
    {
        if (outcome.Player is not { } after || ReferenceEquals(before, after)) return outcome;
        var all = new List<Outgoing>();
        AddStacks(all, before, after, 0);
        static long? Serial(object? item) => item is PlayerItem i ? i.Serial : null;
        List<Outgoing>? missing = null;
        foreach (var notice in all.OfType<ItemNotice>())
        {
            if (Serial(notice.Item) is not { } serial) continue;
            var told = outcome.Messages.OfType<ItemNotice>().LastOrDefault(m => Serial(m.Item) == serial && m.Type is Add or Amount or Remove);
            bool right = notice.Type == Remove ? told?.Type == Remove : told is { Type: Add or Amount } && ((PlayerItem)told.Item!).Amount == ((PlayerItem)notice.Item!).Amount;
            if (right) continue;
            (missing ??= []).Add(told is { Type: Add or Amount } && notice.Type == Add ? new ItemNotice(Amount, notice.Item, Wrapper.Int64(((PlayerItem)notice.Item!).Amount)) : notice);
            Forgotten?.Invoke($"{outcome.Description}: {((PlayerItem)notice.Item!).ItemId} {(told is null ? "not told" : "told with another amount")}");
        }
        return missing is null ? outcome : outcome with { Messages = [.. missing, .. outcome.Messages] };
    }

    /// <summary>Notifications for every stack and Fork that differs between two states of a player.</summary>
    /// <param name="toast">Also show the "item obtained" line that world rewards have.</param>
    public static void AddStacks(List<Outgoing> messages, PlayerProfile before, PlayerProfile after, int reason, bool toast = false, bool markNew = false)
    {
        var current = (after.Items ?? []).ToDictionary(i => i.Serial);
        foreach (var item in before.Items ?? [])
        {
            if (!current.TryGetValue(item.Serial, out var now)) messages.Add(Removal(item, reason));
            else if (now.Amount < item.Amount) messages.Add(new ItemNotice(Amount, now, Wrapper.Int64(now.Amount)));
        }
        foreach (var fork in (before.Forks ?? []).Where(f => (after.Forks ?? []).All(x => x.Serial != f.Serial)))
            messages.Add(Removal(fork, reason));
        var kept = (after.Modules ?? []).Select(m => m.Serial).ToHashSet();
        foreach (var module in (before.Modules ?? []).Where(m => !kept.Contains(m.Serial)))
            messages.Add(Removal(module, reason));

        var previous = (before.Items ?? []).ToDictionary(i => i.Serial, i => i.Amount);
        foreach (var item in after.Items ?? [])
        {
            long had = previous.GetValueOrDefault(item.Serial);
            if (item.Amount <= had) continue;
            messages.Add(had > 0 ? new ItemNotice(Amount, item, Wrapper.Int64(item.Amount)) : new ItemNotice(Add, item, Wrapper.Int32(reason)));
            if (toast) messages.Add(Toast(item.ItemId, item.Amount - had, reason, markNew && before.Obtained?.ContainsKey(item.ItemId.ToLowerInvariant()) != true));
        }
        foreach (var fork in (after.Forks ?? []).Where(f => (before.Forks ?? []).All(x => x.Serial != f.Serial)))
        {
            messages.Add(new ItemNotice(Add, fork, Wrapper.Int32(reason)));
            messages.Add(new ItemNotice(ForkLock, fork, Wrapper.Bool(false)));
            if (toast) messages.Add(Toast(fork.ForkId, 1, reason, markNew && (before.Forks ?? []).All(f => f.ForkId != fork.ForkId)));
        }
        var owned = (before.Modules ?? []).Select(m => m.Serial).ToHashSet();
        foreach (var module in (after.Modules ?? []).Where(m => !owned.Contains(m.Serial)))
        {
            messages.Add(new ItemNotice(Add, module, Wrapper.Int32(reason)));
            if (toast) messages.Add(Toast(module.ItemId, 1, reason));
        }
    }

    static ItemNotice Toast(string id, long amount, int reason, bool isNew = false) =>
        new(ItemToast, null, Wrapper.Name(id), Wrapper.Int64(amount), Wrapper.Int32(reason), Wrapper.Bool(isNew), Wrapper.Bool(false));
}
