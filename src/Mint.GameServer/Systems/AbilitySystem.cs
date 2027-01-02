using System.Text;
using System.Text.Json;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Cooldown and energy tables of the abilities.</summary>
public sealed class AbilityTables
{
    readonly Dictionary<string, float> _seconds = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (IReadOnlyList<string> Tags, float Seconds)> _cooldowns = new(StringComparer.OrdinalIgnoreCase); // class of the ability -> its own data (F-300)
    readonly List<string> _tags = [];
    readonly Dictionary<string, float> _energyCost = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, float> _attackEnergy = []; // UniqueIndex of the attack's effect
    /// <summary>Part of the energy of a hit that the rest of the team receives (0.6 for every pair of elements).</summary>
    public float TeamShare { get; private set; }

    // The tables do not agree on the spelling: GA_Female051 / GA_Female_051, GA_Mint_UtraSkill.
    static string Key(string name) => name.Replace("_", "").Replace("UtraSkill", "UltraSkill").Replace("GAEri", "GAEllie"); // the tables call Eri "Ellie"

    /// <summary>Seconds of cooldown of "GA_Mint019_Skill"; 0 if the game data has none.</summary>
    public float Seconds(string ability)
    {
        if (_cooldowns.TryGetValue(ability, out var own)) return own.Seconds;
        string key = Key(ability);
        return _seconds.TryGetValue(key, out float exact) ? exact : _seconds.GetValueOrDefault(string.Concat(key.Where(c => !char.IsDigit(c))));
    }
    /// <summary>Tags that block the ability while it rests: the client only looks at those of its own class (E-66). Empty: it has none.</summary>
    public IReadOnlyList<string> CooldownTags(string ability, int input) => _cooldowns.TryGetValue(ability, out var own) ? own.Tags
        : input is AbilitySystem.SkillInput or AbilitySystem.UltraInput ? AbilitySystem.Tags(ability.Contains('_') ? ability[..ability.LastIndexOf('_')] : ability, input) : [];
    /// <summary>Cooldowns with different tags run at the same time: the main skill and ultimate keep the place of their key, the others one of their own.</summary>
    public int CooldownSlot(string? prefix, IReadOnlyList<string> tags)
    {
        foreach (var (name, input) in new[] { ("Skill", AbilitySystem.SkillInput), ("UltraSkill", AbilitySystem.UltraInput) })
            if (CooldownTags($"{prefix}_{name}", input)[0] == tags[0]) return input;
        return AbilitySystem.OtherCooldowns + Math.Max(0, _tags.IndexOf(tags[0]));
    }
    internal bool HasCooldown(IReadOnlyList<string> tags, float seconds) =>
        _cooldowns.Values.Any(c => c.Tags.SequenceEqual(tags) && c.Seconds > 0 && Math.Abs(c.Seconds - seconds) < 0.01f);
    public float? EnergyCost(string ability) => _energyCost.TryGetValue(Key(ability), out float cost) ? cost : null;
    /// <summary>Energy of an attack (F-199): the hit carries the UniqueIndex of its effect. 0 if that attack gives none.</summary>
    public float AttackEnergy(int effectIndex) => _attackEnergy.GetValueOrDefault(effectIndex);
    readonly Dictionary<int, float> _attackRing = [];
    readonly HashSet<int> _relayAttacks = [];
    readonly Dictionary<string, int> _elements = new(StringComparer.OrdinalIgnoreCase);
    static readonly string[] Elements = ["COSMOS", "NATURE", "INCANTATION", "CHAOS", "PSYCHE", "LAKSHANA"];
    /// <summary>What an attack adds to the ring gauge of its author.</summary>
    public float AttackRing(int effectIndex) => _attackRing.GetValueOrDefault(effectIndex);
    /// <summary>Attack of the character that enters with a relay.</summary>
    public bool IsRelayAttack(int effectIndex) => _relayAttacks.Contains(effectIndex);
    /// <summary>1 (Cosmos) to 6 (Lakshana), 0 if it has none.</summary>
    public int Element(string characterId) => _elements.GetValueOrDefault(characterId);
    /// <summary>Reaction of two characters (DT_ReactionData): each element reacts with its two neighbours of the ring.</summary>
    /// <returns>EReactionResultType, 0 if they do not react.</returns>
    public int Reaction(string one, string other)
    {
        int a = Element(one), b = Element(other);
        return a == 0 || b == 0 ? 0 : b == a % 6 + 1 ? a : a == b % 6 + 1 ? b : 0;
    }

    public static AbilityTables Load(string configDir)
    {
        var tables = new AbilityTables();
        void Rows(string file, Action<string, JsonElement> read)
        {
            string path = Path.Combine(configDir, "Skill", file);
            if (!File.Exists(path)) return;
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var row in json.RootElement[0].GetProperty("Rows").EnumerateObject()) read(row.Name, row.Value);
        }
        Rows("CoolDwonCurveTable.json", (id, row) => tables._seconds[Key(id)] = row.GetProperty("Keys")[0].GetProperty("Value").GetSingle());
        string own = Path.Combine(configDir, "Mint", "AbilityCooldowns.json");
        if (File.Exists(own))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(own));
            foreach (var row in json.RootElement.EnumerateObject())
                tables._cooldowns[row.Name] = ([.. row.Value.GetProperty("Tags").EnumerateArray().Select(t => t.GetString()!)], row.Value.GetProperty("Seconds").GetSingle());
            tables._tags.AddRange(tables._cooldowns.Values.Select(c => c.Tags[0]).Distinct().Order(StringComparer.Ordinal));
        }
        Rows("DT_GameplayAbilityCostData.json", (id, row) => tables._energyCost[Key(id)] = row.GetProperty("GACost").GetSingle());
        var charge = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var ring = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var relays = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Rows("DT_SkillDamageData.json", (id, row) =>
        {
            charge[id] = row.GetProperty("ChargeAdd").GetSingle();
            ring[id] = row.GetProperty("HeterochromeAdd").GetSingle();
            if (row.GetProperty("GAName").GetString() is { } ability && ability.EndsWith("_QTE", StringComparison.OrdinalIgnoreCase)) relays.Add(id);
        });
        Rows("DT_GameplayEffectMappingData.json", (id, row) =>
        {
            int index = row.GetProperty("UniqueIndex").GetInt32();
            if (charge.GetValueOrDefault(id) is > 0 and var energy) tables._attackEnergy[index] = energy;
            if (ring.GetValueOrDefault(id) is > 0 and var gauge) tables._attackRing[index] = gauge;
            if (relays.Contains(id)) tables._relayAttacks.Add(index);
        });
        Rows("DT_SkillTeamChargeRelationData.json", (_, row) => tables.TeamShare = row.GetProperty("TeamChargeDataArray")[0].GetProperty("TeamChargeCoefficient").GetSingle());
        Rows("../Character/DT_Character.json", (id, row) =>
        {
            if (row.TryGetProperty("ElementData", out var own) && own.ValueKind == JsonValueKind.Object && own.TryGetProperty("CharacterElementType", out var element))
                tables._elements[id] = Array.FindIndex(Elements, e => element.GetString()!.EndsWith("_" + e, StringComparison.Ordinal)) + 1;
        });
        return tables;
    }
}

/// <summary>
/// Confirmation of the abilities (F-194). The client predicts each ability with its cooldown, cost and blocks, and undoes that
/// prediction when the server confirms its key. Without the confirmation they stay forever: nothing recharges and running is blocked.
/// </summary>
internal static class AbilitySystem
{
    public const int FunctionCount = 86; // fields of UHTAbilitySystemComponent
    const int EffectsField = 9, KeysField = 16, ActivateSucceedFn = 18, EndFn = 40, EventFn = 45, EventPayloadFn = 46, TryActivateFn = 49, SectionFn = 74, ActorEventFn = 81, NextSectionFn = 84;
    public const int StateFunctionCount = TutorialSystem.StateFunctionCount, ApplyEffectFn = 79, RemoveEffectFn = 83; // calls of the state component and of the pawn
    public const int SkillInput = 2, UltraInput = 3, DodgePause = -1, OtherCooldowns = 1000;
    /// <summary>A second dodge this soon after the first one pauses them (F-199: 8 of 8 official pauses, longest gap 0.62 s; none of 0.65 s or more).</summary>
    public const int DodgeAgainMs = 640;
    public const float DodgePauseSeconds = 0.9f;
    public const string DodgePackage = "/Game/Blueprints/Abilities/CoolDown/GE_CoolDown_Evade", DodgeObject = "Default__GE_CoolDown_Evade_C";
    /// <summary>
    /// Perfect dodge (F-215): the pawn reports that an attack met the dodge (ServerTriggerPassivityGamePlayEffect) and the server
    /// grants this effect. Only then does the client play the perfect dodge, which ends the effect; unused, it lasts half a second.
    /// </summary>
    public const int PerfectDodgeFn = 211, PerfectDodge = -2;
    public const float PerfectDodgeSeconds = 0.5f;
    public const string PerfectDodgePackage = "/Game/Blueprints/Abilities/Buff/Common/Buff_ExtremeEvade", PerfectDodgeObject = "Default__Buff_ExtremeEvade_C";
    public const string AttributesPackage = "/Script/HTGame", AttributesObject = "GameplayAttributeSet";
    public const uint EnergyHandle = 24; // ChargeCurrent

    /// <summary>
    /// Effects marked as the server's that fill the ultimate at once: PParameter1 of the effect (F-281). The client asks for the
    /// first one in the fight of Skia, and does not go on until the ultimate can be used.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, float> Refills = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
    {
        ["Buff_UltraSkillEnergyAdd_SLY"] = 100, ["Buff_UltraSkillEnergyAdd"] = 999,
    };

    /// <summary>Effects that change how much energy the attacks give (ChargeGetEfficiencyAdd) and the rest of the skills (CooldownReduction, %) (F-281).</summary>
    public static readonly IReadOnlyDictionary<string, (float Energy, float Cooldown)> Helps = new Dictionary<string, (float, float)>(StringComparer.OrdinalIgnoreCase)
    {
        ["Buff_AddEnergy_SLY_Infinity"] = (2, 0), ["Buff_AddEnergy_SLY_Infinity_lacrimosa"] = (2.4f, 0), ["Buff_AddEnergy_SLY_Infinity_skia"] = (0, 0),
        ["Buff_ReduceCD_SLY_Infinity"] = (0, 50), ["Buff_AddEnergy_LX_Infinity"] = (2, 50),
    };
    /// <summary>CurAllSumHeterochrome: one gauge for each element, from Cosmos to Lakshana.</summary>
    public const uint RingHandle = 30;
    public const float RingMax = 100;
    public const int ReactionFn = 176; // NetMulticast_ReactionResult, on the pawn

    /// <summary>
    /// Reaction of a relay. The official message also carries a network number for the enemy that is in no other message:
    /// the client finds the enemy by its own identifier, so Mint leaves it empty (F-211).
    /// </summary>
    internal static void WriteReaction(BitWriter w, CombatSystem.NetCharacter target, int reaction, string leaving)
    {
        w.WriteBit(false);
        w.WriteBit(true);
        var r = new BitReader(target.Raw);
        for (int i = 0; i < target.Bits; i++) w.WriteBit(r.ReadBit());
        w.WriteBit(true);
        w.WriteBits((ulong)reaction, 4);
        RpcWriter.RawName(w, leaving);
    }
    public const string CooldownPackage = "/Game/Blueprints/Abilities/CoolDown/GE_CoolDownBase", CooldownObject = "Default__GE_CoolDownBase_C";

    internal sealed record Granted(string Name, int Input, ulong Guid);
    /// <summary>An effect of the server or of an ability. Seconds -1: until it is taken away.</summary>
    /// <param name="Ability">Ability that made it, or null when it is the server.</param>
    internal sealed record Buff(int Id, ulong Effect, float Seconds, int Stack, ulong Pawn, ulong? Ability, float StartedAt, ushort? Key = null,
        IReadOnlyList<CharacterKits.Mod>? Mods = null, ulong Attributes = 0);
    internal sealed record Call(int Function, byte[] Packet, int Start, int Bits, int HeaderStart, int TotalBits);
    internal sealed record Cooldown(int Id, ulong Effect, float Seconds, IReadOnlyList<string> Tags, ulong Pawn, ulong Ability, float Level, ushort? Key, float StartedAt);

    /// <summary>What the server has told one ability component.</summary>
    internal sealed class State(string characterId, ulong pawn, int firstHandle, IReadOnlyList<Granted> abilities)
    {
        int _keysVersion = 32, _effectsVersion, _effectId;
        readonly Dictionary<int, int> _running = []; // input -> effect
        public string CharacterId => characterId;
        public ulong Pawn => pawn;
        long _lastDodge = long.MinValue / 2;
        /// <returns>True if this dodge follows the previous one too soon.</returns>
        public bool Dodged(long now) { bool again = now - _lastDodge < DodgeAgainMs; _lastDodge = now; return again; }
        public Granted? Ability(int handle)
        {
            if (handle >= firstHandle && handle < firstHandle + abilities.Count) return abilities[handle - firstHandle];
            lock (_running) return _lent.Concat(_given.Values.SelectMany(g => g)).FirstOrDefault(l => l.Handle == handle).Ability;
        }
        readonly Dictionary<string, List<(int Id, int Handle, Granted Ability)>> _given = new(StringComparer.OrdinalIgnoreCase); // effect -> what it lets do
        /// <summary>Abilities that an effect gives while it lasts. Null if it gives them already.</summary>
        public Action<BitWriter>? Give(string source, int handle, IReadOnlyList<(Granted Ability, int Level)> abilities)
        {
            lock (_running)
            {
                if (_given.ContainsKey(source)) return null;
                var list = _given[source] = [.. abilities.Select((a, i) => (++_abilityId, handle + i, a.Ability))];
                int from = _abilitiesVersion++, to = _abilitiesVersion;
                return w => WorldServer.WriteAbilityGrant(w, pawn, [.. list.Select((l, i) => (l.Id, l.Handle, l.Ability.Guid, l.Ability.Input, abilities[i].Level))], to, from, []);
            }
        }
        /// <summary>An effect lets the pawn use that ability now.</summary>
        public bool CanUse(string ability) { lock (_running) return _given.Values.Any(g => g.Any(a => a.Ability.Name.Equals(ability, StringComparison.OrdinalIgnoreCase))); }
        /// <summary>Null if that effect gave nothing.</summary>
        public Action<BitWriter>? TakeBack(string source)
        {
            lock (_running)
            {
                if (!_given.Remove(source, out var gone)) return null;
                int from = _abilitiesVersion++, to = _abilitiesVersion;
                return w => WorldServer.WriteAbilityGrant(w, pawn, [], to, from, [.. gone.Select(g => g.Id)]);
            }
        }
        readonly LinkedList<string> _used = new();
        /// <summary>The character began this ability.</summary>
        public void Began(string ability)
        {
            lock (_running) { _used.Remove(ability); _used.AddFirst(ability); if (_used.Count > 8) _used.RemoveLast(); }
        }
        /// <summary>Last abilities, from the newest one.</summary>
        public IReadOnlyList<string> Recent { get { lock (_running) return [.. _used]; } }
        /// <summary>Uses of a skill that has several (F-265).</summary>
        public SkillUses? Uses { get; set; }
        /// <summary>Ability that Lacrimosa took from an enemy.</summary>
        public string Stolen { get; set; } = "";
        /// <summary>Effects that the lesson put on this character (packages).</summary>
        public HashSet<string> Lesson { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Effects that the quests in progress keep on this character.</summary>
        public HashSet<string> Story { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Effects that it is born with (awakenings, passives, weapon, modules), and the stars of the weapon that gave their figures.</summary>
        public HashSet<string> Born { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int BornStars { get; set; }
        /// <summary>Times that each periodic effect has acted since it began.</summary>
        public Dictionary<string, (float Since, int Count)> Turns { get; } = new(StringComparer.OrdinalIgnoreCase);
        public float EnergyHelp => Helps.Where(h => h.Value.Energy != 0 && BuffOf(h.Key) is not null).Sum(h => h.Value.Energy);
        /// <summary>Part of its rest that a skill keeps.</summary>
        public float RestPart => 1 - Math.Min(100, Helps.Where(h => h.Value.Cooldown != 0 && BuffOf(h.Key) is not null).Sum(h => h.Value.Cooldown)) / 100;
        /// <summary>One change of effects at a time.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);
        /// <summary>Effects that the server gave by itself, and when.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, long> Served { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Effects on the pawn whose consequences are also the server's.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> Chained { get; } = new(StringComparer.OrdinalIgnoreCase);
        List<(int Id, int Handle, Granted Ability)> _lent = [];
        int _abilitiesVersion = abilities.Count, _abilityId = abilities.Count;
        /// <summary>Gives the pawn some abilities for a while, in place of the ones lent before.</summary>
        public Action<BitWriter>? Lend(int handle, IReadOnlyList<Granted> lent)
        {
            lock (_running)
            {
                if (_lent.Count == 0 && lent.Count == 0) return null;
                int[] gone = [.. _lent.Select(l => l.Id)];
                _lent = [.. lent.Select((a, i) => (++_abilityId, handle + i, a))];
                int from = _abilitiesVersion++, to = _abilitiesVersion;
                var now = _lent;
                return w => WorldServer.WriteAbilityChange(w, pawn, [.. now.Select(l => (l.Id, l.Handle, l.Ability.Guid, l.Ability.Input))], to, from, gone);
            }
        }

        public Action<BitWriter> Confirm(IReadOnlyList<ushort> keys)
        {
            lock (_running) { int from = _keysVersion; _keysVersion += keys.Count; int to = _keysVersion; return w => WriteKeys(w, to, from, keys); }
        }

        public (int Id, Action<BitWriter> Write) Start(int input, Func<int, Cooldown> create)
        {
            lock (_running)
            {
                int[] ended = _running.Remove(input, out int old) ? [old] : [];
                var cooldown = create(++_effectId);
                _running[input] = cooldown.Id;
                int from = _effectsVersion++, to = _effectsVersion;
                return (cooldown.Id, w => WriteEffects(w, to, from, ended, cooldown));
            }
        }

        public (int Id, Action<BitWriter> Write) StartPerfectDodge(ulong effect, ulong attributes, float clock)
        {
            lock (_running)
            {
                int[] ended = _running.Remove(PerfectDodge, out int old) ? [old] : [];
                int id = _running[PerfectDodge] = ++_effectId, from = _effectsVersion++, to = _effectsVersion;
                return (id, w => WritePerfectDodge(w, to, from, ended, id, effect, attributes, pawn, clock));
            }
        }

        readonly Dictionary<string, Buff> _buffs = new(StringComparer.OrdinalIgnoreCase); // class of the effect -> what the client has

        public Buff? BuffOf(string name) { lock (_running) return _buffs.GetValueOrDefault(name); }
        public IReadOnlyList<string> Buffs { get { lock (_running) return [.. _buffs.Keys]; } }

        /// <summary>Puts an effect on the pawn, or changes how many times it is on it.</summary>
        public (Buff Buff, Action<BitWriter> Write) Put(string name, ulong effect, float seconds, int stack, ulong? ability, float clock, ushort? key = null,
            IReadOnlyList<CharacterKits.Mod>? mods = null, ulong attributes = 0)
        {
            lock (_running)
            {
                var buff = _buffs[name] = new Buff(_buffs.TryGetValue(name, out var old) ? old.Id : ++_effectId, effect, seconds, stack, pawn, ability, clock, key, mods, attributes);
                int from = _effectsVersion++, to = _effectsVersion;
                return (buff, w => WriteBuff(w, to, from, [], buff));
            }
        }

        /// <summary>Null if the effect is not on the pawn, or if it is a later one than <paramref name="expected"/>.</summary>
        public Action<BitWriter>? Take(string name, Buff? expected = null)
        {
            lock (_running)
            {
                if (!_buffs.TryGetValue(name, out var buff) || expected is not null && !ReferenceEquals(buff, expected)) return null;
                _buffs.Remove(name);
                int from = _effectsVersion++, to = _effectsVersion;
                return w => WriteEffects(w, to, from, [buff.Id], null);
            }
        }

        public IReadOnlyList<int> Resting { get { lock (_running) return [.. _running.Keys]; } }

        /// <summary>Null if another use of the ability already replaced it. Without <paramref name="expected"/>, whichever is running.</summary>
        public Action<BitWriter>? End(int input, int? expected = null)
        {
            lock (_running)
            {
                if (!_running.TryGetValue(input, out int id) || id != (expected ?? id)) return null;
                _running.Remove(input);
                int from = _effectsVersion++, to = _effectsVersion;
                return w => WriteEffects(w, to, from, [id], null);
            }
        }
    }

    /// <summary>Ultimate energy of each character. It is saved with the account; a new character starts without any.</summary>
    internal sealed class Energy
    {
        readonly Dictionary<string, float> _values = new(StringComparer.OrdinalIgnoreCase);
        bool _changed;
        public void Load(IEnumerable<KeyValuePair<string, float>> saved) { lock (_values) foreach (var (id, value) in saved) _values[id] = value; }
        /// <returns>The values to save, or null if nothing changed since the last time.</returns>
        public IReadOnlyDictionary<string, float>? TakeChanges()
        {
            lock (_values) { if (!_changed) return null; _changed = false; return new Dictionary<string, float>(_values, StringComparer.OrdinalIgnoreCase); }
        }
        public float Of(string characterId, float max) { lock (_values) return Math.Min(max, _values.GetValueOrDefault(characterId)); }
        public float Change(string characterId, float amount, float max)
        {
            lock (_values) { _changed = true; return _values[characterId] = Math.Clamp(_values.GetValueOrDefault(characterId) + amount, 0, max); }
        }
    }

    public static IReadOnlyList<Call> ReadCalls(byte[] packet, int start, int bits, int functionCount = FunctionCount)
    {
        var calls = new List<Call>();
        var r = new BitReader(packet) { Position = start };
        int end = start + bits;
        while (r.Position + 8 < end)
        {
            int from = r.Position, function = 0;
            for (int bit = 1; function + bit < functionCount; bit <<= 1) if (r.ReadBit()) function |= bit;
            int size = (int)r.ReadPackedUInt32();
            if (size < 0 || r.Position + size > end) break;
            calls.Add(new Call(function, packet, r.Position, size, from, r.Position + size - from));
            r.Position += size;
        }
        return calls;
    }

    static ushort? KeyAt(Call call, int fromEnd)
    {
        if (fromEnd < 18 || call.Bits < fromEnd) return null;
        var r = new BitReader(call.Packet) { Position = call.Start + call.Bits - fromEnd };
        return r.ReadBit() && !r.ReadBit() && r.ReadUInt16() is > 0 and var key ? key : null; // valid, without a base key
    }

    /// <summary>Prediction keys that the official server confirms for each request.</summary>
    public static IEnumerable<ushort> Keys(Call call)
    {
        int[] places = (call.Function, call.Bits) switch
        {
            (TryActivateFn, 53) => [18],
            (EndFn, 75) => [37, 18],
            (EndFn, 59) => [21],
            (EventFn, 90 or 75) => [37, 18],
            (EventFn, _) => [37, 18],
            (EventPayloadFn, _) => [call.Bits - 39, call.Bits - 58],
            (ActorEventFn, _) => [51],
            _ => [],
        };
        return places.Select(p => KeyAt(call, p)).OfType<ushort>().Distinct();
    }

    /// <summary>Key of ServerActivateGameEffectsWithClassByActor: its last argument.</summary>
    public static ushort? EffectKey(byte[] packet, int start, int bits) => KeyAt(new Call(ApplyEffectFn, packet, start, bits, start, bits), 18);

    /// <summary>
    /// Key of a state request (enter or break). They end with: float time, 2 bits (0, 1), prediction key, 1 bit.
    /// Without a key those last bits are 0,1,0,0 and the final one, which a high key can imitate: then the time decides.
    /// </summary>
    public static ushort? StateKey(Call call, double clock)
    {
        if (call.Function is not (TutorialSystem.BreakStateToServerFn or TutorialSystem.EnterStateToServerFn) || call.Bits < 60 || KeyAt(call, 19) is not { } key) return null;
        ulong Bits(int fromEnd, int count) => new BitReader(call.Packet) { Position = call.Start + call.Bits - fromEnd }.ReadBits(count);
        if (Bits(21, 2) != 0b10) return null;
        double Distance(int fromEnd) => Math.Abs(BitConverter.UInt32BitsToSingle((uint)Bits(fromEnd, 32)) - clock) is var d && double.IsNaN(d) ? double.MaxValue : d;
        return Bits(5, 4) == 0b0010 && Distance(37) <= Distance(53) ? null : key;
    }

    /// <summary>Moment of an ability that the server has to know (ServerReceiveGameplayEventToActor): "Event.Montage.Player.Skill.1", with its number.</summary>
    public static string? Moment(Call call)
    {
        if (call.Function != ActorEventFn || call.Bits < 100) return null;
        var r = new BitReader(call.Packet) { Position = call.Start };
        if (!r.ReadBit()) return null;
        r.Position += 3;
        int length = r.ReadInt32();
        if (length is <= 1 or > 200 || 68 + length * 8 > call.Bits) return null;
        string name = Encoding.ASCII.GetString(r.ReadBytes(length), 0, length - 1);
        int number = r.ReadInt32();
        return number > 0 ? $"{name}_{number - 1}" : name;
    }

    /// <summary>Ability that begins a section, goes on with the next one, or ends. The section is empty when it has no name.</summary>
    public static (TeachSystem.Act Act, int Handle, string Section)? Step(Call call)
    {
        if (call.Function is not (SectionFn or NextSectionFn or EndFn) || call.Bits < 34) return null;
        var r = new BitReader(call.Packet) { Position = call.Start };
        if (!r.ReadBit()) return null;
        int handle = r.ReadInt32();
        if (call.Function == EndFn) return (TeachSystem.Act.End, handle, "");
        string section = "";
        if (call.Bits > 80 && r.ReadBits(10) == 1)
        {
            int length = r.ReadInt32();
            if (length is > 1 and <= 100 && 75 + length * 8 <= call.Bits) section = Encoding.ASCII.GetString(r.ReadBytes(length), 0, length - 1);
        }
        return (call.Function == SectionFn ? TeachSystem.Act.Section : TeachSystem.Act.Next, handle, section);
    }

    /// <summary>
    /// A skill that can be used several times before it rests: the one of Chiichan is the only one of the game (F-265). Each use, and
    /// each part of it that costs one, takes one away; one comes back every time that its cooldown passes.
    /// </summary>
    internal sealed class SkillUses
    {
        public const string Skill = "GA_Chiichan073_Skill";
        public const int Most = 3, Fn = 156;
        static readonly HashSet<string> Parts = new(StringComparer.OrdinalIgnoreCase) { "Skill2", "Skill3", "Skill2Hold", "Skill3Hold" };
        public static bool Costs(string section) => Parts.Contains(section);
        public int Left { get; private set; } = Most;
        bool _returning;
        /// <returns>False if somebody is already giving the uses back.</returns>
        public bool TryReturn() { lock (_lock) return !_returning && (_returning = true); }
        public void Stopped() { lock (_lock) _returning = false; }
        public double Since { get; private set; }
        readonly object _lock = new();
        public bool Spend(double clock) { lock (_lock) { if (Left == Most) Since = clock; if (Left == 0) return false; Left--; return true; } }
        /// <returns>True while some is missing.</returns>
        public bool Back(double clock) { lock (_lock) { if (Left < Most) Left++; Since = clock; return Left < Most; } }
        public void Fill(double clock) { lock (_lock) { Left = Most; Since = clock; } }
        /// <summary>ClientSetSkillBean: name of the ability, what is left of it, and the prediction that it answers.</summary>
        public Action<BitWriter> Message(float seconds, ushort? key)
        {
            int left = Left; float since = (float)Since;
            return w =>
            {
                w.WriteBit(true);
                byte[] text = Encoding.ASCII.GetBytes(Skill + "_C\0");
                w.WriteInt32(text.Length);
                w.WriteBytes(text);
                w.WriteBit(true);
                w.WriteInt32(left);
                w.WriteInt32(Most);
                w.WriteUInt64(0);
                w.WriteUInt32(BitConverter.SingleToUInt32Bits(since));
                w.WriteUInt32(BitConverter.SingleToUInt32Bits(left < Most ? seconds : 0));
                w.WriteUInt64(0);
                w.WriteBit(key is not null);
                if (key is { } value) w.WriteUInt16(value);
            };
        }
    }

    /// <summary>What the client asks to put on a pawn or to take from it: name or number of the effect, and how many times.</summary>
    internal sealed record EffectRequest(string? Effect, ulong Guid, int Times);

    /// <summary>ServerActivateGameEffectsWithClassByActor and ServerRemoveGameEffectsWithClass.</summary>
    public static EffectRequest? ReadEffect(int function, byte[] packet, int start, int bits)
    {
        var r = new BitReader(packet) { Position = start };
        int end = start + bits;
        try
        {
            if (function == ApplyEffectFn && r.ReadBit()) Object(r, 0);
            if (!r.ReadBit()) return null;
            var (name, guid) = Object(r, 0);
            int times = function == RemoveEffectFn ? -1 : 1;
            if (r.Position + 33 <= end && r.ReadBit()) times = function == RemoveEffectFn ? r.ReadInt32() : Stack(r, end);
            return r.Position > end ? null : new(name, guid, times);
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException) { return null; }

        // FBufferData: name, tags, level, three times and how many. 0 or -1 is one more.
        static int Stack(BitReader r, int end)
        {
            if (!r.ReadBit()) { int length = r.ReadInt32(); if (length is < 0 or > 256) return 1; r.ReadBytes(length); r.ReadInt32(); } else r.ReadPackedUInt32();
            if (!r.ReadBit() || r.Position + 160 > end) return 1; // with tags
            r.Position += 128;
            return Math.Max(1, r.ReadInt32()) is <= 100 and var stack ? stack : 1;
        }

        static (string? Name, ulong Guid) Object(BitReader r, int depth)
        {
            if (depth > 8) throw new InvalidDataException("Object path too deep.");
            ulong guid = r.ReadPackedUInt64();
            if (guid != 1) return (null, guid);
            byte flags = r.ReadByte();
            if ((flags & 1) == 0) return (null, 1);
            Object(r, depth + 1);
            int length = r.ReadInt32();
            if (length is <= 0 or > 512) throw new InvalidDataException("Object name length.");
            string name = Encoding.UTF8.GetString(r.ReadBytes(length), 0, length - 1);
            if ((flags & 4) != 0) r.ReadUInt32();
            return (name, 1);
        }
    }

    /// <summary>Class of an effect from the name of its default object.</summary>
    public static string ClassOf(string name)
    {
        if (name.StartsWith("Default__", StringComparison.Ordinal)) name = name["Default__".Length..];
        return name.EndsWith("_C", StringComparison.Ordinal) ? name[..^2] : name;
    }

    /// <summary>ClientSetStolenAbility: 2 of 2 official ones have this shape (F-265).</summary>
    internal const int StolenFn = 157, StolenInput = 15;
    internal static void WriteStolen(BitWriter w, ulong ability, float scale, ulong avatar, float attack)
    {
        w.WriteBit(true);
        w.WritePackedUInt64(ability);
        w.WriteByte(StolenInput);
        w.WriteByte(SkillInput); // it has the level of the skill
        w.WriteUInt32(BitConverter.SingleToUInt32Bits(scale));
        w.WritePackedUInt64(avatar);
        w.WriteUInt32(BitConverter.SingleToUInt32Bits(attack));
    }

    /// <summary>Handle and key of ServerTryActivateAbility.</summary>
    public static (int Handle, ushort? Key)? Activation(Call call)
    {
        if (call.Function != TryActivateFn || call.Bits < 53) return null;
        var r = new BitReader(call.Packet) { Position = call.Start };
        return r.ReadBit() ? (r.ReadInt32(), KeyAt(call, 18)) : null;
    }

    public static void WriteField(BitWriter w, int field, Action<BitWriter> write)
    {
        var body = new BitWriter();
        write(body);
        w.WriteSerializeInt(field, FunctionCount);
        w.WritePackedUInt32((uint)body.Position);
        w.WriteBitsFrom(body.ToRawBytes(), body.Position);
    }
    public static void WriteKeysField(BitWriter w, Action<BitWriter> write) => WriteField(w, KeysField, write);
    public static void WriteEffectsField(BitWriter w, Action<BitWriter> write) => WriteField(w, EffectsField, write);
    public static void WriteSucceedField(BitWriter w, int handle, ushort key) => WriteField(w, ActivateSucceedFn, b => WriteSucceed(b, handle, key));

    /// <summary>ClientActivateAbilitySucceed.</summary>
    internal static void WriteSucceed(BitWriter w, int handle, ushort key)
    {
        w.WriteBit(true);
        w.WriteInt32(handle);
        w.WriteBit(true);
        WriteKey(w, key);
    }

    static void WriteKey(BitWriter w, ushort? key)
    {
        w.WriteBit(key is not null);
        w.WriteBit(false); // no base key
        if (key is { } value) w.WriteUInt16(value);
    }

    /// <summary>ReplicatedPredictionKeyMap: a ring of 32 keys.</summary>
    internal static void WriteKeys(BitWriter w, int version, int previous, IReadOnlyList<ushort> keys)
    {
        w.WriteBit(true);
        w.WriteInt32(version);
        w.WriteInt32(previous);
        w.WriteInt32(0);
        w.WriteInt32(keys.Count);
        foreach (ushort key in keys)
        {
            w.WriteInt32(key % 32 + 1);
            w.WriteBit(true);
            w.WritePackedUInt32(1);
            WriteKey(w, key);
            w.WritePackedUInt32(0);
        }
    }

    static void WriteFloat(BitWriter w, uint handle, float value) { w.WritePackedUInt32(handle); w.WriteUInt32(BitConverter.SingleToUInt32Bits(value)); }

    static void WriteEffectsHead(BitWriter w, int version, int previous, IReadOnlyList<int> ended, bool started)
    {
        w.WriteBit(true);
        w.WriteInt32(version);
        w.WriteInt32(previous);
        w.WriteInt32(ended.Count);
        w.WriteInt32(started ? 1 : 0);
        foreach (int id in ended) w.WriteInt32(id);
    }

    // Parts of the context of an effect of the server that never change and whose fields are not identified.
    static void Marks(BitWriter w, int bits, params int[] set) { for (int i = 0; i < bits; i++) w.WriteBit(set.Contains(i)); }

    /// <summary>ActiveGameplayEffects with one effect: 176 of 176 official ones made by the server have this shape (F-263).</summary>
    internal static void WriteBuff(BitWriter w, int version, int previous, IReadOnlyList<int> ended, Buff b)
    {
        WriteEffectsHead(w, version, previous, ended, true);
        w.WriteInt32(b.Id);
        w.WriteBit(true);
        w.WritePackedUInt32(1); w.WritePackedUInt64(b.Effect);
        WriteChanged(w, b);
        WriteFloat(w, 3, b.Seconds);
        WriteFloat(w, 4, 0);
        WriteFloat(w, 5, 1);
        w.WritePackedUInt32(6); w.WriteBit(true);
        w.WritePackedUInt32(7); w.WriteBit(true);
        if (b.Mods is { Count: > 0 } mods)
        {
            w.WritePackedUInt32(8); w.WriteUInt16((ushort)mods.Count);
            for (int i = 0; i < mods.Count; i++) WriteFloat(w, (uint)i + 1, mods[i].Value);
            w.WritePackedUInt32(0);
        }
        w.WritePackedUInt32(9); w.WriteInt32(b.Stack);
        w.WritePackedUInt32(11);
        if (b.Ability is { } ability)
        {
            w.WriteBits(0b0001_1110_0000_0001, 16);
            w.WritePackedUInt64(b.Pawn); w.WritePackedUInt64(b.Pawn); w.WritePackedUInt64(ability); w.WritePackedUInt64(b.Pawn);
            w.WriteBits(0, 17);
        }
        else
        {
            w.WriteBits(0b1101_0110_0000_0001, 16);
            w.WritePackedUInt64(b.Pawn); w.WritePackedUInt64(b.Pawn); w.WritePackedUInt64(b.Pawn);
            Marks(w, 158, 2, 3, 6, 40, 46, 65, 81, 97, 98, 104, 108, 114);
            w.WritePackedUInt64(b.Pawn);
            Marks(w, 306, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 48);
        }
        WriteFloat(w, 12, 1);
        w.WritePackedUInt32(13); WriteKey(w, b.Key);
        WriteFloat(w, 15, b.StartedAt);
        w.WritePackedUInt32(0);
    }

    static void WriteText(BitWriter w, string value) { byte[] text = Encoding.ASCII.GetBytes(value + "\0"); w.WriteInt32(text.Length); w.WriteBytes(text); }

    /// <summary>ModifiedAttributes: each attribute once, with all that the effect changes of it.</summary>
    static void WriteChanged(BitWriter w, Buff b)
    {
        if (b.Mods is not { Count: > 0 }) return;
        var changed = b.Mods.GroupBy(m => m.Attribute, StringComparer.Ordinal).Select(g => (g.Key, Value: g.Sum(m => m.Value) * b.Stack)).ToList();
        w.WritePackedUInt32(2); w.WriteUInt16((ushort)changed.Count);
        uint handle = 0;
        foreach (var (attribute, value) in changed)
        {
            w.WritePackedUInt32(++handle); WriteText(w, attribute);
            w.WritePackedUInt32(++handle); w.WriteBit(true); w.WriteInt32(0); WriteText(w, attribute); w.WriteInt32(0); w.WritePackedUInt64(b.Attributes);
            w.WritePackedUInt32(++handle); w.WritePackedUInt64(b.Attributes);
            WriteFloat(w, ++handle, value);
        }
        w.WritePackedUInt32(0);
    }

    /// <summary>ActiveGameplayEffects with a perfect dodge: 33 of 33 official ones are equal bit by bit.</summary>
    internal static void WritePerfectDodge(BitWriter w, int version, int previous, IReadOnlyList<int> ended, int id, ulong effect, ulong attributes, ulong pawn, float clock)
    {
        void Text(string value) { byte[] text = Encoding.ASCII.GetBytes(value + "\0"); w.WriteInt32(text.Length); w.WriteBytes(text); }
        WriteEffectsHead(w, version, previous, ended, true);
        w.WriteInt32(id);
        w.WriteBit(true);
        w.WritePackedUInt32(1); w.WritePackedUInt64(effect);
        w.WritePackedUInt32(2); w.WriteUInt16(1); // one attribute changes
        w.WritePackedUInt32(1); Text("EvadeBeanAdd");
        w.WritePackedUInt32(2); w.WriteBit(true); w.WriteInt32(0); Text("EvadeBeanAdd"); w.WriteInt32(0); w.WritePackedUInt64(attributes);
        w.WritePackedUInt32(3); w.WritePackedUInt64(attributes);
        WriteFloat(w, 4, 1);
        w.WritePackedUInt32(0);
        WriteFloat(w, 3, PerfectDodgeSeconds);
        WriteFloat(w, 4, 0);
        WriteFloat(w, 5, 1);
        Marks(w, 154, 2, 3, 8, 10, 11, 12, 17, 22, 26, 43, 73, 74, 75, 76, 77, 78, 79, 91, 94, 98, 131, 132, 134, 138, 147, 148, 150, 152, 153);
        w.WritePackedUInt64(pawn); w.WritePackedUInt64(pawn); w.WritePackedUInt64(pawn);
        Marks(w, 158, 2, 3, 6, 40, 46, 65, 81, 97, 98, 104, 108, 114);
        w.WritePackedUInt64(pawn);
        Marks(w, 306, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 48);
        WriteFloat(w, 12, 1);
        w.WritePackedUInt32(13); WriteKey(w, null);
        WriteFloat(w, 15, clock);
        w.WritePackedUInt32(0);
    }

    /// <summary>ActiveGameplayEffects with at most one new cooldown.</summary>
    internal static void WriteEffects(BitWriter w, int version, int previous, IReadOnlyList<int> ended, Cooldown? started)
    {
        WriteEffectsHead(w, version, previous, ended, started is not null);
        if (started is not { } c) return;
        w.WriteInt32(c.Id);
        w.WriteBit(true);
        w.WritePackedUInt32(1); w.WritePackedUInt64(c.Effect);
        WriteFloat(w, 3, c.Seconds);
        WriteFloat(w, 4, 0);  // period
        WriteFloat(w, 5, 1);
        w.WritePackedUInt32(6); // dynamic tags
        w.WriteBit(c.Tags.Count == 0);
        if (c.Tags.Count > 0) w.WriteBits((ulong)c.Tags.Count, 6);
        foreach (string tag in c.Tags)
        {
            w.WriteBits(0, 3);
            byte[] text = Encoding.ASCII.GetBytes(tag + "\0");
            w.WriteInt32(text.Length);
            w.WriteBytes(text);
            w.WriteInt32(0);
        }
        w.WritePackedUInt32(7); w.WriteBit(true);
        w.WritePackedUInt32(9); w.WriteInt32(1);
        w.WritePackedUInt32(11); // effect context: who used which ability
        w.WriteBits(0b0001_1110_0000_0001, 16);
        w.WritePackedUInt64(c.Pawn); w.WritePackedUInt64(c.Pawn); w.WritePackedUInt64(c.Ability); w.WritePackedUInt64(c.Pawn);
        w.WriteBits(0, 17);
        WriteFloat(w, 12, c.Level);
        w.WritePackedUInt32(13); WriteKey(w, c.Key);
        WriteFloat(w, 15, c.StartedAt); // server clock
        w.WritePackedUInt32(0);
    }

    /// <summary>Tags of an ability whose class is not in AbilityCooldowns.json.</summary>
    public static IReadOnlyList<string> Tags(string prefix, int input)
    {
        string kind = input == UltraInput ? "UltraSkill" : "Skill";
        if (prefix == "GA_Lacrimosa") return [$"CoolDown.Player.{kind}.Lacrimosa"];
        if (input == UltraInput) return ["CoolDown.Player.UltraSkill.F"];
        return prefix == "GA_Mint019" ? ["CoolDown.Player.Skill.ShortPress", "CoolDown.Player.Skill.Mint"] : ["CoolDown.Player.Skill.ShortPress"];
    }

    /// <summary>Rebuilds official messages from their own values: the format has to match bit by bit.</summary>
    internal static bool RunCapture(string path, GameDataManager data, Action<string> log)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        static (byte[] Data, int Bits) Sample(JsonElement row, int at) => (Convert.FromHexString(row[at].GetString()!), row[at + 1].GetInt32());
        static bool Same(Action<BitWriter> write, (byte[] Data, int Bits) official)
        {
            var w = new BitWriter();
            write(w);
            return w.Position == official.Bits && w.ToRawBytes().AsSpan(0, (w.Position + 7) / 8).SequenceEqual(official.Data);
        }

        int tries = 0, triesOk = 0;
        foreach (var row in json.RootElement.GetProperty("try").EnumerateArray())
        {
            tries++;
            var (request, bits) = Sample(row, 0);
            if (Activation(new Call(TryActivateFn, request, 0, bits, 0, bits)) is { Key: { } key } a && Same(w => WriteSucceed(w, a.Handle, key), Sample(row, 2))) triesOk++;
        }
        int acks = 0, acksOk = 0;
        foreach (var row in json.RootElement.GetProperty("ack").EnumerateArray())
        {
            acks++;
            var official = Sample(row, 0);
            var r = new BitReader(official.Data) { Position = 1 };
            int version = r.ReadInt32(), previous = r.ReadInt32();
            r.ReadInt32();
            var keys = new List<ushort>();
            for (int i = r.ReadInt32(); i > 0; i--) { r.Position += 43; keys.Add(r.ReadUInt16()); r.Position += 8; }
            if (Same(w => WriteKeys(w, version, previous, keys), official)) acksOk++;
        }
        int cools = 0, coolsOk = 0;
        var unknown = new HashSet<string>();
        var other = new Dictionary<string, int>();
        foreach (var row in json.RootElement.GetProperty("cool").EnumerateArray())
        {
            cools++;
            var official = Sample(row, 0);
            try
            {
                var r = new BitReader(official.Data) { Position = 1 };
                float F() => BitConverter.UInt32BitsToSingle(r.ReadUInt32());
                int version = r.ReadInt32(), previous = r.ReadInt32(), count = r.ReadInt32();
                r.ReadInt32();
                int[] ended = [.. Enumerable.Range(0, count).Select(_ => r.ReadInt32())];
                int id = r.ReadInt32();
                r.Position += 9;
                ulong effect = r.ReadPackedUInt64();
                r.Position += 8;
                float seconds = F();
                r.Position += 40 + 40;
                var tags = new List<string>();
                r.Position += 8;
                bool tagged = !r.ReadBit();
                for (int i = tagged ? (int)r.ReadBits(6) : 0; i > 0; i--) { r.Position += 3; int n = r.ReadInt32(); tags.Add(Encoding.ASCII.GetString(r.ReadBytes(n), 0, n - 1)); r.Position += 32; }
                r.Position += 9 + 40 + 8 + 16;
                ulong pawn = r.ReadPackedUInt64(); r.ReadPackedUInt64();
                ulong ability = r.ReadPackedUInt64(); r.ReadPackedUInt64();
                r.Position += 17 + 8;
                float level = F();
                r.Position += 8;
                ushort? key = null;
                bool valid = r.ReadBit();
                r.ReadBit();
                if (valid) key = r.ReadUInt16();
                r.Position += 8;
                var c = new Cooldown(id, effect, seconds, tags, pawn, ability, level, key, F());
                if (tags.Count > 0 && seconds > 0 && !new[] { 1f, 0.5f }.Any(part => data.Abilities.HasCooldown(tags, seconds / part))) unknown.Add($"{string.Join('+', tags)} {seconds} s");
                if (Same(w => WriteEffects(w, version, previous, ended, c), official)) coolsOk++;
                else other[string.Join('+', tags)] = other.GetValueOrDefault(string.Join('+', tags)) + 1;
            }
            catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException) { }
        }
        int dodges = 0, dodgesOk = 0;
        foreach (var row in json.RootElement.GetProperty("dodge").EnumerateArray())
        {
            dodges++;
            var official = Sample(row, 0);
            var r = new BitReader(official.Data) { Position = 1 };
            int version = r.ReadInt32(), previous = r.ReadInt32(), count = r.ReadInt32();
            r.ReadInt32();
            int[] ended = [.. Enumerable.Range(0, count).Select(_ => r.ReadInt32())];
            int id = r.ReadInt32();
            r.Position += 9;
            ulong effect = r.ReadPackedUInt64();
            int body = r.Position;
            r.Position = body + 377; ulong attributes = r.ReadPackedUInt64();
            r.Position = body + 739; ulong pawn = r.ReadPackedUInt64();
            r.Position = body + 1357; float clock = BitConverter.UInt32BitsToSingle(r.ReadUInt32());
            if (Same(w => WritePerfectDodge(w, version, previous, ended, id, effect, attributes, pawn, clock), official)) dodgesOk++;
        }
        log($"ability capture: perfect dodges {dodgesOk}/{dodges} equal bit by bit");
        // Effects that change attributes (F-313): the client drops the whole effect if the number of changes is not that of its class.
        int mods = 0, modsOk = 0;
        var odd = new Dictionary<string, int>();
        foreach (var row in json.RootElement.TryGetProperty("mods", out var changed) ? changed.EnumerateArray() : [])
        {
            mods++;
            var official = Sample(row, 0);
            var r = new BitReader(official.Data) { Position = 1 };
            int version = r.ReadInt32(), previous = r.ReadInt32(), count = r.ReadInt32();
            r.ReadInt32();
            int[] ended = [.. Enumerable.Range(0, count).Select(_ => r.ReadInt32())];
            int id = r.ReadInt32();
            r.Position += 9;
            ulong effect = r.ReadPackedUInt64();
            r.Position = official.Bits - 74; // field 13: whether there is a key, no base key, the key, and then field 15
            bool keyed = r.ReadPackedUInt32() == 13 && r.ReadBit();
            r.ReadBit();
            ushort? key = keyed ? r.ReadUInt16() : null;
            r.Position = official.Bits - 40;
            float clock = BitConverter.UInt32BitsToSingle(r.ReadUInt32());
            string name = row[5].GetString()![..^2];
            // The changes come from the tables of Mint, not from the sample.
            var b = new Buff(id, effect, row[7].GetSingle(), row[8].GetInt32(), row[4].GetUInt64(), null, clock, key, data.Kits.Of(name)?.Mods, row[3].GetUInt64());
            if (Same(w => WriteBuff(w, version, previous, ended, b), official)) modsOk++; else odd[name] = odd.GetValueOrDefault(name) + 1;
        }
        log($"ability capture: effects with changes {modsOk}/{mods} equal bit by bit (different: {string.Join(", ", odd.Select(o => $"{o.Value} x {o.Key}"))})");
        bool kitMods = data.Kits.Of("GE_Nanally_WalkOnWall")?.Mods is [{ Attribute: "CritDamageBase", Value: 0.3f }] && data.Kits.Of("Buff_Shinku_RageMove")?.Mods is [{ Attribute: "JumpZVelocityMaxMult", Value: 0.3f }];
        if (!kitMods) log("effects of Nanally and Shinku: WRONG");
        // Every character needs a cooldown: without it the ability could be used without pause.
        var missing = data.AbilityAssets.Values.SelectMany(a => a.Abilities.Where(n => n is "Skill" or "UltraSkill").Select(n => $"{a.Prefix}_{n}"))
            .Where(n => data.Abilities.Seconds(n) <= 0).ToList();
        log($"ability capture: activations {triesOk}/{tries}, confirmations {acksOk}/{acks}, cooldowns {coolsOk}/{cools} equal bit by bit (different: {string.Join(", ", other.Select(o => $"{o.Value} x {o.Key}"))}); no cooldown in the game data: {string.Join(", ", missing)}");
        bool values = data.Abilities.Seconds("GA_Mint019_Skill") == 6 && data.Abilities.Seconds("GA_Mint019_UltraSkill") == 15 && data.Abilities.Seconds("GA_Female051_Skill") == 16 &&
            data.Abilities.TeamShare == 0.6f && data.Abilities.Seconds("GA_Eri044_Skill") == 16 && data.Abilities.Seconds("GA_Eri044_UltraSkill") == 20 &&
            data.Abilities.AttackEnergy(1757) is > 0.88f and < 0.89f && data.Abilities.AttackEnergy(1) == 0;
        if (!values) log("ability tables: unexpected values");
        // Each ability rests with the tags of its own class (E-66): the client ignores any other.
        var t = data.Abilities;
        bool own = t.CooldownTags("GA_Nitsa_Skill", SkillInput) is ["CoolDown.Player.Skill.Nitsa"] && t.Seconds("GA_Nitsa_Skill") == 16 &&
            t.CooldownTags("GA_Hathor_Skill2", SkillInput) is ["CoolDown.Player.Skill.Hathor.Skill2"] && t.Seconds("GA_Hathor_Skill2") == 0.3f &&
            t.CooldownTags("GA_Kuhara_UltraSkill", UltraInput) is ["CoolDown.Player.UltraSkill.Kuhara"] && t.CooldownTags("GA_Female046_Skill", SkillInput) is ["CoolDown.Player.Skill.ShortPress"] &&
            t.CooldownSlot("GA_Nitsa", ["CoolDown.Player.Skill.Nitsa"]) == SkillInput && t.CooldownSlot("GA_Hathor", ["CoolDown.Player.Skill.Hathor.Skill2"]) >= OtherCooldowns &&
            t.CooldownTags("GA_Mint019_Melee", 0).Count == 0;
        log($"ability cooldowns: tags of each class {(own ? "ok" : "WRONG")}; official cooldowns that the table does not have: {(unknown.Count == 0 ? "none" : string.Join(", ", unknown))}");
        return own && unknown.Count == 0 && values && tries > 0 && triesOk == tries && acks > 0 && acksOk == acks && modsOk >= mods - 2 && kitMods && coolsOk >= cools - 1 && dodges > 0 && dodgesOk == dodges; // one official cooldown and two effects carry another context or level
    }
}
