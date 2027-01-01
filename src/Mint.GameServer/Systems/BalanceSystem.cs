using System.Text.Json;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Balance of the enemies: Mint/EnemyBalance.json (from DT_MonsterPackData) and UnbalValue of every attack.</summary>
public sealed class BalanceTables
{
    internal sealed record Enemy(string Name, float Health, float Attack, float Max, float Speed);
    ILookup<float, Enemy> _byHealth = Array.Empty<Enemy>().ToLookup(e => e.Health);
    List<Enemy> _all = [];
    readonly Dictionary<int, float> _attacks = [];

    /// <param name="Base">What an attack of rate 1 takes from it.</param>
    /// <param name="Percent">Part of a character's whole health that one of its attacks of rate 1 takes.</param>
    internal sealed record StoryEnemy(string Name, float Health, float Base, float Percent);
    List<StoryEnemy> _story = [];
    readonly Dictionary<int, (float Rate, string Monster)> _rates = [];

    internal float StoryRate(int effectIndex) => _rates.GetValueOrDefault(effectIndex).Rate;

    /// <summary>
    /// The story enemy with that health, or null if it is an ordinary one. Seven healths are shared with ordinary bosses: there the
    /// quest in progress decides, and without one, whether the player is in a dungeon.
    /// </summary>
    internal StoryEnemy? Story(float health, IReadOnlyCollection<string> quests, bool dungeon)
    {
        var rows = _story.Where(s => s.Health == health).ToList();
        if (rows.Count == 0) return null;
        if (rows.FirstOrDefault(s => quests.Any(q => OfQuest(s.Name, q))) is { } own) return own;
        return dungeon ? null : Usual(rows);
    }

    /// <summary>
    /// Who gives a blow. Its message does not tell the health of the attacker: it is known if it was hit before (<paramref name="health"/>);
    /// otherwise the quest in progress and the monster that owns the attack find it.
    /// </summary>
    internal StoryEnemy? StoryAttacker(float? health, int attack, IReadOnlyCollection<string> quests, bool dungeon)
    {
        string monster = _rates.GetValueOrDefault(attack).Monster ?? "";
        bool Owns(StoryEnemy s) => monster.Length > 0 && s.Name.Contains(monster + "_", StringComparison.OrdinalIgnoreCase);
        var rows = _story.Where(s => health is null || s.Health == health).ToList();
        if (rows.Count == 0) return null;
        var ofQuest = rows.Where(s => quests.Any(q => OfQuest(s.Name, q))).ToList();
        if (ofQuest.Count > 0) return ofQuest.FirstOrDefault(Owns) ?? (health is null ? null : ofQuest[0]);
        if (health is null || dungeon) return null;
        var owners = rows.Where(Owns).ToList();
        return Usual(owners.Count > 0 ? owners : rows);
    }

    static StoryEnemy Usual(List<StoryEnemy> rows) => rows.GroupBy(s => (s.Base, s.Percent)).MaxBy(g => g.Count())!.First();

    internal float AttackValue(int effectIndex) => _attacks.GetValueOrDefault(effectIndex);

    /// <summary>
    /// The messages of a fight name the enemy by an identifier that is in no table: its maximum health finds the row. When several
    /// share it, the one of a quest in progress goes first and then the most usual values.
    /// </summary>
    internal Enemy? Find(float health, IEnumerable<string> quests)
    {
        var rows = _byHealth[health].ToList();
        if (rows.Count == 0) return null;
        return rows.FirstOrDefault(r => quests.Any(q => OfQuest(r, q))) ?? rows.GroupBy(r => (r.Max, r.Speed)).MaxBy(g => g.Count())!.First();
    }

    /// <summary>The boss of a quest, before any hit tells its health.</summary>
    internal Enemy? Boss(IEnumerable<string> quests) =>
        _all.Where(e => e.Health >= 1_000_000 && e.Name.Contains("Boss", StringComparison.OrdinalIgnoreCase) && quests.Any(q => OfQuest(e, q))).MaxBy(e => e.Health);

    static bool OfQuest(Enemy enemy, string quest) => OfQuest(enemy.Name, quest);

    static bool OfQuest(string name, string quest) => name.EndsWith("_" + quest, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whole healths of an enemy, one for each level of the world.</summary>
    internal IReadOnlyCollection<float> HealthsOf(string name) => _healths.GetValueOrDefault(name) ?? [];
    Dictionary<string, HashSet<float>> _healths = [];

    public static BalanceTables Load(string configDir)
    {
        var tables = new BalanceTables();
        string path = Path.Combine(configDir, "Mint", "EnemyBalance.json");
        if (!File.Exists(path)) return tables;
        using (var json = JsonDocument.Parse(File.ReadAllText(path)))
            tables._all = [.. json.RootElement.EnumerateArray().Select(r => new Enemy(r[0].GetString()!, r[1].GetSingle(), r[2].GetSingle(), r[3].GetSingle(), r[4].GetSingle()))];
        tables._byHealth = tables._all.ToLookup(e => e.Health);
        tables._healths = tables._all.GroupBy(e => e.Name.Split("_DataPack")[0], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Health).ToHashSet(), StringComparer.OrdinalIgnoreCase);
        using (var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(configDir, "Mint", "StoryDamage.json"))))
        {
            tables._story = [.. json.RootElement.GetProperty("Enemies").EnumerateArray().Select(r => new StoryEnemy(r[0].GetString()!, r[1].GetSingle(), r[2].GetSingle(), r[3].GetSingle()))];
            foreach (var attack in json.RootElement.GetProperty("Attacks").EnumerateObject())
                tables._rates[int.Parse(attack.Name, System.Globalization.CultureInfo.InvariantCulture)] = (attack.Value[0].GetSingle(), attack.Value[1].GetString()!);
        }
        var values = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        void Rows(string file, Action<string, JsonElement> read)
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(configDir, "Skill", file)));
            foreach (var row in json.RootElement[0].GetProperty("Rows").EnumerateObject()) read(row.Name, row.Value);
        }
        Rows("DT_SkillDamageData.json", (id, row) => values[id] = row.GetProperty("UnbalValue").GetSingle());
        Rows("DT_GameplayEffectMappingData.json", (id, row) =>
        {
            if (values.GetValueOrDefault(id) is > 0 and var value) tables._attacks[row.GetProperty("UniqueIndex").GetInt32()] = value;
        });
        return tables;
    }
}

/// <summary>
/// The server owns the balance of the enemies (F-223): it tells their maximum when they are met, lowers it with every hit, and at
/// zero the enemy is broken until it recovers. Without it the client fights enemies that have no balance at all.
/// </summary>
internal static class BalanceSystem
{
    public const int FightDataFn = 212;

    internal sealed class Foe(CombatSystem.NetCharacter id, BalanceTables.Enemy data)
    {
        public CombatSystem.NetCharacter Id { get; } = id;
        public BalanceTables.Enemy Data { get; } = data;
        public float Current { get; set; } = data.Max;
        public bool Broken { get; set; }
        public double At { get; set; }
    }

    /// <summary>One message about one enemy: everything about it, or only what changed.</summary>
    internal sealed record Change(Foe Foe, bool First, float Current, bool? Broken);

    internal sealed class State
    {
        readonly object _lock = new();
        readonly Dictionary<string, Foe> _foes = [];

        /// <summary>An enemy that Mint had not told anything about, or whose data was a guess that its health denies.</summary>
        public Change? Meet(CombatSystem.NetCharacter id, BalanceTables.Enemy? data)
        {
            lock (_lock)
            {
                if (data is null || _foes.TryGetValue(id.Key, out var known) && known.Data == data) return null;
                var foe = _foes[id.Key] = new Foe(id, data);
                return new Change(foe, true, foe.Current, null);
            }
        }

        public bool Knows(CombatSystem.NetCharacter id) { lock (_lock) return _foes.ContainsKey(id.Key); }

        /// <returns>The change, and whether the enemy just broke and somebody must make it recover.</returns>
        public (Change? Change, bool Broke) Hit(CombatSystem.NetCharacter id, float value, double now)
        {
            lock (_lock)
            {
                if (value <= 0 || !_foes.TryGetValue(id.Key, out var foe) || foe.Broken) return (null, false);
                foe.Current = Math.Max(0, foe.Current - value);
                if (foe.Current > 0) return (new Change(foe, false, foe.Current, null), false);
                foe.Broken = true;
                foe.At = now;
                return (new Change(foe, false, 0, true), true);
            }
        }

        /// <summary>A broken enemy recovers its speed each second; full, it stands again. Null: it is no longer there.</summary>
        public Change? Recover(Foe foe, double now)
        {
            lock (_lock)
            {
                if (!_foes.TryGetValue(foe.Id.Key, out var known) || known != foe || !foe.Broken) return null;
                foe.Current = Math.Min(foe.Data.Max, foe.Current + (float)Math.Max(0, now - foe.At) * foe.Data.Speed);
                foe.At = now;
                if (foe.Current < foe.Data.Max) return new Change(foe, false, foe.Current, null);
                foe.Broken = false;
                return new Change(foe, false, foe.Current, false);
            }
        }

        /// <summary>Dead: if it comes back it is met again.</summary>
        public void Forget(CombatSystem.NetCharacter id) { lock (_lock) _foes.Remove(id.Key); }
        public void Forget(string guid) { lock (_lock) foreach (string key in _foes.Where(f => f.Value.Id.Guid == guid).Select(f => f.Key).ToList()) _foes.Remove(key); }
    }

    /// <summary>Enemies of ServerRepAIFightDatas.</summary>
    public static IReadOnlyList<CombatSystem.NetCharacter> ReadTargets(BitReader r, int bits)
    {
        int end = r.Position + bits;
        if (!r.ReadBit()) return [];
        CombatSystem.ReadWrappers(r, end);
        if (!r.ReadBit()) return [];
        int count = r.ReadUInt16();
        var list = new List<CombatSystem.NetCharacter>();
        for (int i = 0; i < count && r.Position < end; i++) list.Add(CombatSystem.ReadCharacter(r));
        return [.. list.Where(c => c.CharacterId is null)];
    }

    /// <summary>SendReplicatedObjectPropertyArrayToClient for an enemy: named by its identifier and the component.</summary>
    public static void Write(BitWriter w, Change change)
    {
        static Action<BitWriter> Real(float value) => v => v.WriteUInt32(BitConverter.SingleToUInt32Bits(value));
        var (foe, first, current, broken) = change;
        w.WriteBit(true);
        w.WriteUInt16((ushort)(first ? 2 : 1));
        List<(string, Action<BitWriter>)> own = first ?
        [
            ("MaxHP", Real(foe.Data.Health)), ("MaxHPTemp", Real(foe.Data.Health)), ("Atk", Real(foe.Data.Attack)),
            ("UnbalMax", Real(foe.Data.Max)), ("UnbalMaxTemp", Real(foe.Data.Max)), ("UnbalCurrent", Real(current)), ("UnbalSpeed", Real(foe.Data.Speed)),
        ] : [];
        if (broken is { } state) own.Add(("BalancedState", v => v.WriteByte(state ? (byte)1 : (byte)0)));
        if (!first) own.Add(("UnbalCurrent", Real(current)));
        Component("AbilitySystemComponent", own);
        if (first) Component("ShieldComponent", [("MaxShieldData", Real(0)), ("MaxShieldBlockCount", Real(0)), ("MaxInitShieldData", Real(0)), ("MaxInitBlockCount", Real(0))]);

        void Component(string name, List<(string Name, Action<BitWriter> Value)> values)
        {
            w.WriteBits(5, 34); // named by its character, not by an object
            w.WriteBitsFrom(foe.Id.Raw, foe.Id.Bits);
            RpcWriter.RawName(w, name);
            w.WriteInt32(values.Count);
            foreach (var (property, value) in values) AppearanceSystem.WriteProperty(w, property, value);
        }
    }
}
