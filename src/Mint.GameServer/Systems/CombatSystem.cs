using Mint.GameServer.Data;
using System.Collections.Concurrent;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Enemies and damage (F-165). The client creates the enemies and works out every hit; the server allows the spawn,
/// keeps the health and answers with what is left. Formats checked against the 27/12 fresh account capture.
/// </summary>
internal static class CombatSystem
{
    public const int HitFn = 101, CheckRefreshSpawnFn = 195, UpdateRefreshFn = 227, UpdateQuestSpawnFn = 228, ValidateSpawnFn = 896;
    public const int ClientDoSpawnFn = 130, HitResultFn = 150, ClientExecuteSpawnFn = 292;
    public const int SummonFn = 224, ConfigureSummonFn = 197, DismissSummonFn = 199, SummonDoneFn = 156;
    const float SpawnFadeSeconds = 1.2f;
    /// <summary>
    /// Story enemies have a health of their own that does not follow the strength of the player: BalanceTables says what every attack takes
    /// from them (F-337). This is only for the attacks without a rate in the tables: middle value of 22 official hits, an estimate.
    /// </summary>
    const float NoRateHealth = 80_000f, NoRateFactor = 300f;

    /// <summary>What a hit takes in a story fight. Null: an ordinary fight, where the number of the client is right.</summary>
    internal static float? StoryLoss(BalanceTables tables, Hit hit, float? attackerHealth, IReadOnlyCollection<string> quests, bool dungeon)
    {
        if (hit.Heal || hit.Damage <= 0) return null;
        float rate = tables.StoryRate(hit.Attack);
        if (hit.Target.CharacterId is not null)
            return rate > 0 && hit.Source.CharacterId is null && tables.StoryAttacker(attackerHealth, hit.Attack, quests, dungeon) is { } attacker
                ? MathF.Max(1, MathF.Floor((float)Math.Round(hit.Max * (double)attacker.Percent * rate, 3))) : null;
        if (tables.Story(hit.Max, quests, dungeon) is not { } enemy) return null;
        return rate > 0 ? enemy.Base * rate : hit.Max >= NoRateHealth ? hit.Damage * NoRateFactor : null;
    }

    const int SettledMs = 1000;

    /// <summary>FCharacterForNet as received: it is sent back unchanged.</summary>
    /// <param name="Summoned">Called by another enemy (F-221): it carries the identifier of who called it and its own number.</param>
    internal sealed record NetCharacter(byte[] Raw, int Bits, string? CharacterId, string? Guid, bool Summoned = false)
    {
        public string Key => Convert.ToHexString(Raw);
    }
    internal sealed record Hit(float Damage, float Current, float Max, bool Lethal, bool Lock, long Index, NetCharacter Source, NetCharacter Target, bool Heal = false, int Attack = 0);
    internal sealed record Result(NetCharacter Target, float Health, int DeadState, int Shown, bool Lock, bool Heal = false);

    /// <summary>Health of the enemies met in this session, and what the player's characters have lost.</summary>
    internal sealed class Battle
    {
        readonly Dictionary<string, (string? Guid, float Health, long At, bool Helper)> _health = [];

        readonly ConcurrentDictionary<string, float> _max = [];

        /// <summary>Whole health of an enemy that was hit before.</summary>
        public float? MaxOf(NetCharacter enemy) => _max.TryGetValue(enemy.Key, out float max) ? max : null;

        public void Respawned(string guid)
        {
            foreach (string key in _health.Where(h => h.Value.Guid == guid).Select(h => h.Key).ToList()) _health.Remove(key);
        }

        /// <summary>Enemies of a spawner that are dead now; the helpers of a boss do not count.</summary>
        public int Fallen(string guid) => _health.Values.Count(h => h.Guid == guid && !h.Helper && h.Health <= 0);

        readonly ConcurrentDictionary<string, float> _lost = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Health of a character of the player. The client never lowers it by itself: the server owns it.</summary>
        public float HealthOf(string characterId, float max) => Math.Max(1, max - _lost.GetValueOrDefault(characterId));

        /// <summary>Gives all their health back to the characters that lost some.</summary>
        /// <returns>Those characters.</returns>
        public IReadOnlyList<string> Recover(IEnumerable<string> characterIds) =>
            [.. characterIds.Where(id => _lost.TryRemove(id, out float lost) && lost > 0)];

        public void SetHealth(string characterId, float health, float max) => _lost[characterId] = Math.Clamp(max - health, 0, Math.Max(0, max - 1));

        Result ApplyToOwn(Hit hit, string id, float? story)
        {
            float health = _lost.ContainsKey(id) ? HealthOf(id, hit.Max) : Math.Max(1, hit.Current);
            float change = hit.Heal ? Math.Max(0, hit.Damage)
                : -(hit.Damage <= 0 ? 0 : Math.Max(1, MathF.Round(story ?? hit.Damage)));
            float left = Math.Clamp(health + change, 1, Math.Max(1, hit.Max)); // it stops at 1: how a character falls is not known
            _lost[id] = Math.Max(0, hit.Max - left);
            return new Result(hit.Target, left, 0, hit.Heal ? 0 : (int)Math.Min(-change, 1_000_000_000), !hit.Heal && hit.Lock, hit.Heal);
        }

        /// <summary>Null if the target was already dead: the official answer is then empty.</summary>
        /// <remarks>
        /// The client may bring an enemy back under the same identifier, or change its health by itself: a second after the last
        /// answer, what it reports is right (F-214, 23 official cases: enemies at 0 that come back with 90 000 or 100 000).
        /// </remarks>
        /// <param name="story">What the hit takes in a story fight; the number shown is still that of the client, as the official one.</param>
        /// <param name="guard">Protection of the enemies in the lessons.</param>
        public Result? Apply(Hit hit, float? story = null, long now = 0, Guard? guard = null)
        {
            if (hit.Target.CharacterId is { } own) return ApplyToOwn(hit, own, story);
            _max[hit.Target.Key] = hit.Max;
            const bool enemy = true;
            float health = _health.TryGetValue(hit.Target.Key, out var known) && (now - known.At <= SettledMs || known.Health <= 0 && hit.Current <= 1) ? known.Health : hit.Current;
            if (hit.Heal && health > 0)
            {
                float healed = Math.Min(hit.Max, health + Math.Max(0, hit.Damage));
                _health[hit.Target.Key] = (hit.Target.Guid, healed, now, hit.Target.Summoned);
                return new Result(hit.Target, healed, 0, 0, false, Heal: true);
            }
            if (health <= 0) return enemy ? null : new Result(hit.Target, 1, 0, 0, hit.Lock);
            float damage = Math.Max(0, story ?? hit.Damage);
            // An enemy stops at 1 HP; the client then plays its death and sends a last hit marked as lethal.
            bool dies = enemy && hit.Lethal && (guard is null ? health <= 1 : guard.Executed && health <= Math.Max(1, guard.Floor * hit.Max));
            float left = dies ? 0 : guard is null ? Math.Max(1, health - damage) : Math.Max(Math.Min(health, Math.Max(1, guard.Floor * hit.Max)), health - damage);
            _health[hit.Target.Key] = (hit.Target.Guid, left, now, hit.Target.Summoned);
            return new Result(hit.Target, left, dies ? 2 : enemy && left <= 1 ? 1 : 0, (int)Math.Clamp(hit.Damage, 0, 1_000_000_000), hit.Lock);
        }
    }

    /// <param name="Floor">Part of its health below which an enemy does not go.</param>
    /// <param name="Executed">An attack marked as lethal finishes it off there.</param>
    internal sealed record Guard(float Floor, bool Executed);

    /// <summary>Reads ServerSetReplicatedTargetData: the time of the attack and one hit per target.</summary>
    internal static (double Time, List<Hit> Hits) ReadHits(BitReader r, int bits)
    {
        int end = r.Position + bits;
        if (!r.ReadBit()) return (0, []);
        var header = ReadWrappers(r, end);
        double time = header.Where(p => p.Type == 13).Select(p => BitConverter.ToDouble(p.Data)).FirstOrDefault();
        int kind = header.Count > 0 && header[0] is { Type: 31, Data.Length: 4 } first ? BitConverter.ToInt32(first.Data) : 0;
        if (kind is not (0 or 1)) return (time, []); // 4 = effects without damage: the official server does not answer them
        bool heal = kind == 1;
        if (!r.ReadBit()) return (time, []);
        int count = r.ReadUInt16();
        var hits = new List<Hit>();
        for (int i = 0; i < count; i++)
        {
            // Every target ends with context data of variable size that Mint does not use: look for the start of the next one.
            if (i > 0 && !SkipToTarget(r, end)) break;
            int start = r.Position;
            try
            {
            r.ReadByte();
            var values = ReadWrappers(r, end);
            ReadWrappers(r, end);
            if (values.Count < (heal ? 3 : 8)) throw new InvalidDataException($"Hit with {values.Count} values.");
            float F(int index) => values[index] is { Type: 12, Data.Length: 4 } v ? BitConverter.ToSingle(v.Data) : throw new InvalidDataException("Hit value is not a float.");
            long index = unchecked((long)r.ReadBits(64));
            // Healing has no impact position nor flags: amount, current and maximum health come first.
            var hit = heal ? new Hit(F(0), F(1), F(2), false, false, index, ReadCharacter(r), ReadCharacter(r), true)
                : new Hit(F(1), F(2), F(3), values[7].Data.Any(b => b != 0), values.Count > 9 && values[9].Data.Any(b => b != 0), index, ReadCharacter(r), ReadCharacter(r)) with { Attack = ReadAttack(r, end) };
            if (!float.IsFinite(hit.Damage) || !float.IsFinite(hit.Current) || !float.IsFinite(hit.Max)) throw new InvalidDataException("Hit value out of range.");
            hits.Add(hit);
            }
            catch (Exception ex) when (hits.Count > 0 && ex is InvalidDataException or EndOfStreamException)
            {
                r.Position = start + 1; // that was context data that looked like a target: keep the hits already read
            }
        }
        return (time, hits);
    }

    static bool SkipToTarget(BitReader r, int end)
    {
        for (int at = r.Position; at + 200 < end; at++)
        {
            r.Position = at;
            if (r.ReadByte() != 8 || r.ReadInt32() != 11 || r.ReadByte() != 17 || r.ReadInt32() != 24) continue;
            r.Position = at;
            return true;
        }
        return false;
    }

    /// <summary>UniqueIndex (DT_GameplayEffectMappingData) of the attack; it follows the two characters of the hit (F-199).</summary>
    static int ReadAttack(BitReader r, int end)
    {
        if (r.Position + 52 > end) return 0;
        ulong present = r.ReadBits(4);
        if ((present & 2) != 0) r.ReadBits(16);
        return (present & 4) != 0 ? r.ReadInt32() : 0;
    }

    /// <summary>Prediction key inside a message without damage (kind 4): the official server confirms it like the others.</summary>
    internal static ushort? ReadKey(BitReader r, int bits)
    {
        int end = r.Position + bits;
        if (bits < 200 || !r.ReadBit()) return null;
        var header = ReadWrappers(r, end);
        if (header.Count == 0 || header[0] is not { Type: 31, Data.Length: 4 } kind || BitConverter.ToInt32(kind.Data) != 4 || !r.ReadBit()) return null;
        r.ReadUInt16();
        r.ReadByte();
        return ReadWrappers(r, end) is [{ Type: 38, Data.Length: 5 } key, ..] && BitConverter.ToUInt16(key.Data) is > 0 and var value ? value : null;
    }

    internal static List<(byte Type, byte[] Data)> ReadWrappers(BitReader r, int end) => [.. ReadNamedWrappers(r, end).Select(p => (p.Type, p.Data))];

    /// <summary>With the name of the type of arrays and structs, needed to send them back.</summary>
    internal static List<Wrapper> ReadNamedWrappers(BitReader r, int end)
    {
        int count = r.ReadInt32();
        if (count is < 0 or > 60) throw new InvalidDataException($"{count} parameters.");
        var list = new List<Wrapper>(count);
        for (int i = 0; i < count; i++)
        {
            byte type = r.ReadByte();
            string? typeName = type is 36 or 38 ? ReadName(r) : null; // arrays and structs carry their type name
            int size = r.ReadInt32();
            if (size < 0 || r.Position + size * 8 > end) throw new InvalidDataException($"Parameter of {size} bytes.");
            list.Add(new Wrapper(type, r.ReadBytes(size), typeName));
        }
        return list;
    }

    static string ReadName(BitReader r)
    {
        if (r.ReadBit()) throw new InvalidDataException("Hardcoded name.");
        int length = r.ReadInt32();
        if (length is <= 0 or > 256) throw new InvalidDataException($"Name length {length}.");
        string text = System.Text.Encoding.UTF8.GetString(r.ReadBytes(length), 0, length - 1);
        int number = r.ReadInt32();
        return number == 0 ? text : $"{text}_{number - 1}";
    }

    internal static NetCharacter ReadCharacter(BitReader r)
    {
        int start = r.Position;
        bool named = r.ReadBit(), summoned = r.ReadBit();
        // Never seen in the three official captures: better no answer than one that the client cannot read.
        if (r.ReadBit() || named && summoned) throw new InvalidDataException("Unknown form of character.");
        string? id = null, guid = null;
        if (named) id = ReadName(r);
        else
        {
            guid = Convert.ToHexString(r.ReadBytes(16));
            r.ReadBits(32); r.ReadBits(32); r.ReadBits(32); // index inside its group and two more
            if (summoned) r.ReadBits(32); // its number among the helpers
        }
        int bits = r.Position - start;
        r.Position = start;
        var w = new BitWriter();
        for (int i = 0; i < bits; i++) w.WriteBit(r.ReadBit());
        return new NetCharacter(w.ToRawBytes(), bits, id, guid, summoned);
    }

    /// <summary>FCharacterForNet of one of the player's characters, in the form of the client.</summary>
    internal static NetCharacter Named(string id)
    {
        var w = new BitWriter();
        w.WriteBit(true); w.WriteBit(false); w.WriteBit(false);
        byte[] name = System.Text.Encoding.UTF8.GetBytes(id + "\0");
        w.WriteBit(false); w.WriteInt32(name.Length); w.WriteBytes(name); w.WriteInt32(0);
        return new NetCharacter(w.ToRawBytes(), w.Position, id, null);
    }

    /// <summary>ClientApplyGameplayEffectOnNetTarget and ClientRemoveGameplayEffectOnNetTarget of the controller (F-367).</summary>
    public const int MarkFn = 113, UnmarkFn = 145;

    /// <summary>The enemies live in the client: the server names one and the effect. The parameters have their presence bit, as in the 192 of the client.</summary>
    internal static void WriteMark(BitWriter w, NetCharacter target, NetCharacter source, ulong effect, bool remove)
    {
        foreach (var who in new[] { target, source }) { w.WriteBit(true); w.WriteBitsFrom(who.Raw, who.Bits); }
        w.WriteBit(true); w.WritePackedUInt64(effect);
        w.WriteBit(true);
        if (remove) { w.WriteInt32(-1); return; }
        // FBufferData as its constructor leaves it (0x775BDC0): with zeros the client uses the time and the times of the effect.
        w.WriteBit(true); w.WritePackedUInt32(0); // no name
        w.WriteBit(true);                         // no tags
        w.WriteInt32(1);                          // nLevel
        for (int i = 0; i < 4; i++) w.WriteUInt32(0); // fDuration, ModifyDuration, fPeriod, nStackCount
        w.WriteUInt32(BitConverter.SingleToUInt32Bits(1)); w.WriteUInt32(0); // fStrengthMult, fStrengthAdd
        w.WriteUInt64(0);                         // nStartTime
        w.WriteBit(true);                         // CalcOfflineTime
    }

    /// <summary>ClientSetReplicatedTargetData.</summary>
    internal static void WriteResult(BitWriter w, long index, NetCharacter source, double time, IReadOnlyList<Result> results)
    {
        w.WriteBit(true);
        w.WriteUInt64(unchecked((ulong)index));
        w.WriteBitsFrom(source.Raw, source.Bits);
        var damaged = results.Where(x => !x.Heal).ToList();
        w.WriteUInt16((ushort)damaged.Count);
        foreach (var result in damaged)
        {
            w.WriteBitsFrom(result.Target.Raw, result.Target.Bits);
            w.WriteUInt32(BitConverter.SingleToUInt32Bits(result.Health));
            w.WriteUInt32(0);
            w.WriteInt32(result.DeadState);
            w.WriteUInt32(0);
            w.WriteInt32(result.Lock ? 1 : 0);
            if (result.DeadState == 2) { w.WriteInt32(0); continue; } // no number over a dead enemy
            w.WriteInt32(3);
            w.WriteByte(6); w.WriteInt32(4); w.WriteInt32(-result.Shown);
            for (int i = 0; i < 2; i++) { w.WriteByte(31); w.WriteInt32(4); w.WriteInt32(0); }
        }
        w.WriteUInt16(0);
        w.WriteUInt16((ushort)(results.Count - damaged.Count));
        foreach (var result in results.Where(x => x.Heal))
        {
            w.WriteBitsFrom(result.Target.Raw, result.Target.Bits);
            w.WriteUInt32(BitConverter.SingleToUInt32Bits(result.Health));
        }
        w.WriteDouble(time);
        w.WriteBits(0b10000, 13);
    }

    /// <summary>
    /// A boss calls for help (F-216). The code of the server in HTGame.exe (0x8331990) accepts with the number of the request and
    /// -1, "nobody replaced"; it does not answer when that number is 0, which is what the two official requests carry.
    /// </summary>
    internal static IReadOnlyList<Outgoing>? Summon(int channel, int function, RpcReader args)
    {
        if (channel != 3 || function is not (SummonFn or ConfigureSummonFn or DismissSummonFn)) return null;
        if (function != SummonFn || !args.Bool()) return [];
        ReadCharacter(args.Raw);
        args.Actor();
        args.Int32();
        long request = args.Int64();
        return request <= 0 ? [] : [new ControllerRpc(SummonDoneFn, w => w.Int64(request).Int32(-1))];
    }

    /// <summary>Answer to the spawn requests, or null if the function is another one.</summary>
    internal static (Outgoing? Reply, string? Spawned)? Spawn(int channel, int function, BitReader r, int bits)
    {
        bool validate = channel == 4 && function == ValidateSpawnFn;
        if (!validate && !(channel == 3 && function is UpdateQuestSpawnFn or CheckRefreshSpawnFn or UpdateRefreshFn)) return null;
        if (bits < 129 || !r.ReadBit()) return (null, null);
        byte[] id = r.ReadBytes(16);
        string guid = Convert.ToHexString(id);
        if (validate) return (new StateRpc(ClientExecuteSpawnFn, w => { w.Raw.WriteBit(true); w.Raw.WriteBytes(id); }), guid);
        // 227: its conditions are already met and it waits for the order. 20 of 21 official answers, without the two marks (F-360).
        bool ready = function == UpdateRefreshFn, refresh = function == CheckRefreshSpawnFn;
        if (!refresh && !ready)
        {
            if (bits < 131) return (null, null);
            r.ReadBit();                          // bIsRefresh
            if (!r.ReadBit()) return (null, null); // bNeedDoSpawn: the client only informs
        }
        return (new ControllerRpc(ClientDoSpawnFn, w =>
        {
            w.Raw.WriteBit(true);
            w.Raw.WriteBytes(id);
            w.Raw.WriteBit(refresh); // bRefresh
            w.Raw.WriteBit(!ready);  // bCheckRefreshCondition
            w.Raw.WriteBit(true);
            w.Raw.WriteUInt32(BitConverter.SingleToUInt32Bits(SpawnFadeSeconds));
        }), guid);
    }

    /// <summary>A spawner of the level takes its enemies out, new and at once.</summary>
    internal static ControllerRpc Order(IReadOnlyList<uint> spawner) => new(ClientDoSpawnFn, w =>
    {
        w.Raw.WriteBit(true);
        foreach (uint part in spawner) w.Raw.WriteUInt32(part);
        w.Raw.WriteBit(true); // bRefresh
        w.Raw.WriteBit(true); // bCheckRefreshCondition
        w.Raw.WriteBit(true);
        w.Raw.WriteUInt32(BitConverter.SingleToUInt32Bits(SpawnFadeSeconds));
    });

    static int Announced(byte[] data, int bits)
    {
        var r = new BitReader(data);
        r.ReadBit(); ReadWrappers(r, bits); r.ReadBit();
        return r.ReadUInt16();
    }

    /// <summary>Rebuilds the official answers from the official hits: the format has to match bit by bit.</summary>
    internal static bool RunCapture(string path, Action<string> log)
    {
        var rows = System.Text.Json.JsonSerializer.Deserialize<List<System.Text.Json.JsonElement>>(File.ReadAllText(path))!;
        var answers = new Dictionary<long, (byte[] Data, int Bits)>();
        foreach (var row in rows.Where(x => x[3].GetInt32() == HitResultFn && x[2].GetInt32() == 3))
        {
            byte[] data = Convert.FromHexString(row[5].GetString()!);
            var r = new BitReader(data);
            r.ReadBit();
            answers[unchecked((long)r.ReadBits(64))] = (data, row[4].GetInt32());
        }
        int summoned = 0, missed = 0, named = 0, ofPlayer = 0, hits = 0, unread = 0, compared = 0, equal = 0, several = 0, spawns = 0, spawnsEqual = 0, dead = 0, other = 0, tint = 0, bonus = 0, tail = 0;
        for (int n = 0; n < rows.Count; n++)
        {
            var row = rows[n];
            if (row[1].GetString() != "C>S") continue;
            int channel = row[2].GetInt32(), function = row[3].GetInt32(), bits = row[4].GetInt32();
            byte[] data = Convert.FromHexString(row[5].GetString()!);
            if (function != HitFn)
            {
                if (Spawn(channel, function, new BitReader(data), bits) is not { Reply: { } reply }) continue;
                spawns++;
                var w = new BitWriter();
                int answer = reply is StateRpc s ? s.Function : ((ControllerRpc)reply).Function;
                (reply is StateRpc state ? state.Args : ((ControllerRpc)reply).Args)(new RpcWriter(w));
                string built = Convert.ToHexString(w.ToRawBytes());
                if (rows.Skip(n).Take(200).Any(x => x[3].GetInt32() == answer && x[1].GetString() == "S>C" && x[4].GetInt32() == w.Position &&
                    x[5].GetString()!.Equals(built, StringComparison.OrdinalIgnoreCase))) spawnsEqual++;
                continue;
            }
            hits++;
            try
            {
                var (time, list) = ReadHits(new BitReader(data), bits);
                if (list.Count == 0) continue;
                if (list.Any(h => h.Source.Summoned || h.Target.Summoned)) summoned++;
                if (Announced(data, bits) is var told && told != list.Count) { if (missed++ < 4) log($"  {list.Count} of {told} targets at {row[0]}"); }
                if (list.Count > 1) several++;
                if (list.Any(h => h.Source.CharacterId is not null && !h.Heal)) { ofPlayer++; if (list.Any(h => h.Attack > 0)) named++; }
                if (list.Count > 1 || !answers.TryGetValue(list[0].Index, out var official)) continue;
                // Every attacker numbers its own messages: the answer must be for the same one.
                var names = new BitReader(official.Data) { Position = 65 };
                var mine = new BitReader(list[0].Source.Raw);
                if (Enumerable.Range(0, list[0].Source.Bits).Any(_ => names.ReadBit() != mine.ReadBit())) { other++; continue; }
                // Health and damage numbers are taken from the answer; everything else is Mint's.
                var r = new BitReader(official.Data) { Position = 65 + list[0].Source.Bits };
                int count = r.ReadUInt16();
                List<Result> results = [];
                if (count == 1)
                {
                    r.Position += list[0].Target.Bits;
                    float health = BitConverter.UInt32BitsToSingle(r.ReadUInt32());
                    r.ReadUInt32();
                    int state = r.ReadInt32();
                    r.ReadBits(64);
                    int shown = 0;
                    if (r.ReadInt32() > 0) { r.ReadByte(); r.ReadInt32(); shown = -r.ReadInt32(); }
                    if (state == 2) dead++;
                    results.Add(new Result(list[0].Target, health, state, shown, list[0].Lock));
                }
                if (list[0].Heal)
                {
                    r.Position = 65 + list[0].Source.Bits + 48 + list[0].Target.Bits;
                    results = [new Result(list[0].Target, BitConverter.UInt32BitsToSingle(r.ReadUInt32()), 0, 0, false, true)];
                }
                var w = new BitWriter();
                WriteResult(w, list[0].Index, list[0].Source, time, results);
                compared++;
                if (w.Position == official.Bits && w.ToRawBytes().AsSpan().SequenceEqual(official.Data)) equal++;
                // Not sent by Mint: a second number (extra damage of a reaction) and one more value at the end.
                else if (official.Bits == w.Position + 96) tail++;
                else if (official.Bits is var size && (size - w.Position) is 216 or 312) bonus++;
                else if (w.Position == official.Bits)
                {
                    // The two numbers after the damage choose its colour (critical, reaction): only presentation.
                    var x = new BitReader(w.ToRawBytes()); var y = new BitReader(official.Data);
                    int from = 65 + list[0].Source.Bits + 16 + list[0].Target.Bits + 160 + 32 + 72 + 40;
                    bool same = true;
                    for (int at = 0; at < w.Position; at++)
                        if (x.ReadBit() != y.ReadBit() && !(at >= from && at < from + 112)) same = false;
                    if (same) tint++;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { if (unread++ < 4) log($"  unreadable at {row[0]}: {bits} bits, {ex.Message}"); }
        }
        log($"combat capture: {hits} hits, {unread} unreadable, {named}/{ofPlayer} of the player with their attack, {several} with several targets ({missed} incomplete), {summoned} with summoned enemies, {equal}/{compared} answers equal bit by bit, {tint} equal but for the colour of the number, {bonus} with a second number, {tail} with an extra value, {other} belong to another attacker ({dead} deaths), spawns {spawnsEqual}/{spawns}");
        return unread == 0 && missed == 0 && spawns > 0 && spawnsEqual == spawns && equal + tint + bonus + tail == compared;
    }
}
