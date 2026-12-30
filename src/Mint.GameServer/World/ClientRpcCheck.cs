using System.Net;
using System.Text;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>Offline checks of the client -> server path: header, ServerMovePacked and ServerChangeCharacter.</summary>
internal static class ClientRpcCheck
{
    /// <summary>A client packet with the frame-time flag set (and, as clients do, no frame-time byte).</summary>
    public static async Task<bool> RunSyntheticAsync(Action<string> log)
    {
        const float timeStamp = 12.25f;
        var (moves, switches, _) = await DispatchAsync([BuildClientPacket(timeStamp, "1019", 1, 2)],
            [new(5, 6, "1075", 1, 1), new(8, 12, "1019", 1, 2)]);
        bool ok = moves.SequenceEqual([(5, timeStamp)]) && switches.SequenceEqual(["1019"]);

        // A request whose ID and name disagree must not switch anything.
        var (_, wrong, _) = await DispatchAsync([BuildClientPacket(timeStamp, "1004", 1, 2)],
            [new(5, 6, "1075", 1, 1), new(8, 12, "1019", 1, 2)]);
        ok &= wrong.Count == 0;

        // Two calls merged in one bunch, as when the player picks a quest to track: both must be read.
        var (_, _, merged) = await DispatchAsync([BuildMergedTracking("B110001")], []);
        ok &= merged.SequenceEqual(["request cancel tracking complete=True", "request track B110001 main=False complete=True"]);

        // Hiding a level needs an answer; showing it does not.
        const string level = "/Game/Maps/Check/_Generated_/A";
        var levels = new List<LevelRequest>();
        await DispatchAsync([BuildLevelRequest(level, false, 5, 1), BuildLevelRequest(level, true, 0, 2)], [], levels);
        ok &= levels.SequenceEqual([new LevelRequest(level, 0, 5)]);

        var ack = new BitWriter();
        CharacterSystem.WriteMoveAckArgs(ack, timeStamp);
        ok &= ack.Position == 41; // plus the parameter bit = the official 42-bit acknowledgement
        if (!ok) log($"  moves=[{string.Join(", ", moves)}] switches=[{string.Join(", ", switches)}] mismatched={wrong.Count} ackBits={ack.Position} merged=[{string.Join(", ", merged)}]");
        log($"{(ok ? "PASS" : "FAIL")} client packet header, move timestamp, character change request, merged calls and move acknowledgement");
        return ok;
    }

    /// <summary>Format check only: counts what the router understands in a dumped client stream.</summary>
    public static async Task RunCaptureAsync(string directory, IReadOnlyList<FormationPawnEntry> formation, Action<string> log)
    {
        byte[] stream = File.ReadAllBytes(Path.Combine(directory, "c2s.bin"));
        var packets = new List<byte[]>();
        int offset = 0;
        foreach (string line in File.ReadLines(Path.Combine(directory, "packets.txt")))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4 || parts[1] != "C>S") continue;
            int length = int.Parse(parts[3]["len=".Length..]);
            packets.Add(stream.AsSpan(offset, length).ToArray());
            offset += length;
        }
        var levels = new List<LevelRequest>();
        string abilities = Path.Combine(directory, "ability_components.txt");
        var confirmed = new HashSet<ushort>();
        FormationPawnEntry[] pawns = [.. formation, .. Enumerable.Range(5, 12).Where(c => formation.All(f => f.ChannelIndex != c)).Select(c => new FormationPawnEntry(c, (ulong)(900 + c), "?", 0, 0))];
        var (moves, switches, lines) = await DispatchAsync(packets, pawns, levels,
            File.Exists(abilities) ? File.ReadAllText(abilities).Split(' ').Select(ulong.Parse) : null, confirmed);
        if (Path.Combine(directory, "official_keys.txt") is var official && File.Exists(official))
        {
            var wanted = File.ReadLines(official).Select(l => ushort.Parse(l.Split(' ')[1])).ToHashSet();
            log($"official confirmations: {wanted.Count(confirmed.Contains)}/{wanted.Count} also from Mint; missing [{string.Join(", ", wanted.Where(k => !confirmed.Contains(k)).Take(20))}]; extra {confirmed.Count(k => !wanted.Contains(k))} [{string.Join(", ", confirmed.Where(k => !wanted.Contains(k)).Take(12))}]");
        }
        File.WriteAllLines(Path.Combine(directory, "level_answers.txt"), levels.Select(level =>
        {
            var w = new BitWriter();
            WorldRpcRouter.WriteLevelAnswer(w, level);
            return $"{w.Position} {Convert.ToHexString(w.ToRawBytes())}";
        }));
        log($"levels to hide={levels.Count}");
        log($"capture: packets={packets.Count} moves={moves.Count} switches={switches.Count} [{string.Join(", ", switches)}] other RPC kinds={lines.Count(l => !l.StartsWith("request", StringComparison.Ordinal))}");
        foreach (string line in lines.Where(l => l.StartsWith("request", StringComparison.Ordinal))) log($"  {line}");
    }

    static async Task<(List<(int Channel, float TimeStamp)> Moves, List<string> Switches, List<string> Lines)> DispatchAsync(
        IEnumerable<byte[]> packets, IReadOnlyList<FormationPawnEntry> formation, List<LevelRequest>? levels = null, IEnumerable<ulong>? components = null, HashSet<ushort>? confirmed = null)
    {
        var moves = new List<(int, float)>();
        (double X, double Y, double Z)? last = null;
        int near = 0;
        var costs = new Dictionary<float, int>();
        int tried = 0, read = 0, keys = 0;
        var switches = new List<string>();
        var lines = new List<string>();
        var router = new WorldRpcRouter(lines.Add,
            onSwitchCharacter: (_, _, _, id) => { switches.Add(id); return Task.CompletedTask; },
            onMove: (s, channel, time) =>
            {
                if (s.Position is { } p)
                {
                    if (last is { } before && Math.Abs(p.X - before.X) + Math.Abs(p.Y - before.Y) < 3000 && Math.Abs(p.X) + Math.Abs(p.Y) > 1000) near++;
                    last = p;
                }
                moves.Add((channel, time));
                return Task.CompletedTask;
            },
            onAbilities: (_, _, calls) =>
            {
                foreach (var call in calls)
                {
                    if (StaminaSystem.Cost(call.Packet, call.HeaderStart, call.TotalBits) is > 0 and var cost) costs[cost] = costs.GetValueOrDefault(cost) + 1;
                    if (call.Function == 49) { tried++; if (AbilitySystem.Activation(call) is { Key: not null }) read++; }
                    foreach (ushort key in AbilitySystem.Keys(call)) { keys++; confirmed?.Add(key); }
                }
                return Task.CompletedTask;
            },
            onKeys: (_, _, more) => { keys += more.Count; confirmed?.UnionWith(more); return Task.CompletedTask; },
            onRequest: (_, channel, function, args) =>
            {
                if ((channel, function) == (3, CombatSystem.HitFn))
                {
                    try { if (CombatSystem.ReadKey(args.Raw, args.Left) is { } key) { keys++; confirmed?.Add(key); } } catch (InvalidDataException) { }
                    return Task.FromResult(true);
                }
                string? text = (channel, function) switch
                {
                    (3, ExplorationSystem.InteractFn) => $"interact {args.Actor()} index={args.Int32()} confirm={args.Bool()}",
                    (3, ExplorationSystem.SetCurrentTeleportFn) => $"near teleport {args.Actor()}",
                    (3, ExplorationSystem.ActivateTeleportFn) => $"activate {args.Name()}",
                    (4, ExplorationSystem.AddDropItemFn) => $"loot {args.Name()} {args.Name()}",
                    (4, QuestSystem.CancelTrackFn) => "cancel tracking",
                    (4, QuestSystem.SetTrackFn) => $"track {args.Name()} main={args.Bool()}",
                    (4, ShopSystem.CommonFn) when WorldText(args) is { } point => $"world object {point}",
                    (4, ShopSystem.CommonFn) => $"store message type={args.HottaMessageType()} target={args.Actor()}",
                    (4, QuestSystem.AcceptFn) => $"accept {args.Name()}",
                    (4, QuestSystem.UpdateProgressFn) => $"progress {args.Name()} {args.Name()} {args.Int32()} add={args.Bool()}",
                    _ => null,
                };
                if (text is null) return Task.FromResult(false);
                lines.Add($"request {text} complete={args.AtEnd}");
                return Task.FromResult(true);
            },
            onLevels: (_, requests) => { levels?.AddRange(requests); return Task.CompletedTask; });
        var session = new WorldSession(new IPEndPoint(IPAddress.Loopback, 1), null!, 1) { FormationPawns = formation };
        foreach (ulong component in components ?? [])
        {
            session.Abilities[component] = new AbilitySystem.State("", component, 0, []);
            session.StateComponents[component] = component + 4; // how the official server numbers them
        }
        foreach (byte[] packet in packets) await router.DispatchPacketAsync(session, packet);
        if (moves.Count > 0 && session.TakeGround() is { } ground) Console.WriteLine($"last place on the ground: {ground}");
        if (near > 0 || costs.Count > 0) Console.WriteLine($"places that follow the previous one: {near} of {moves.Count}; stamina: {string.Join(", ", costs.Select(c => $"{c.Value} x {c.Key}"))}; abilities answered: {read} of {tried}, keys to confirm: {keys}");
        Console.WriteLine($"unreadable: {session.UnreadLogged}");
        foreach (string line in lines.Where(l => l.Contains("unreadable")).Take(4)) Console.WriteLine(line.Length > 700 ? line[..700] : line);
        return (moves, switches, lines);
    }

    /// <summary>The same function carries the pick up of a world object, with one name instead of a store message.</summary>
    static string? WorldText(RpcReader args)
    {
        int start = args.Raw.Position;
        try { return args.HottaText(out _, 15); }
        catch (InvalidDataException) { args.Raw.Position = start; return null; }
    }

    static byte[] BuildClientPacket(float timeStamp, string characterId, uint solt, uint serial)
    {
        var move = new BitWriter();
        move.WriteBit(true);
        move.WritePackedUInt32(101); // bits that follow
        move.WriteBits(0b10, 2); // three optional 16-bit angles: only the second one here
        move.WriteBits(0x5A5A, 16);
        move.WriteBit(false);
        move.WriteBits(64 + 1, 7); // a vector of 3 x 1 bits
        move.WriteBits(0, 3);
        move.WriteUInt32(BitConverter.SingleToUInt32Bits(timeStamp));
        move.WriteBits(0, 40);

        var change = new BitWriter();
        change.WriteBit(true);
        change.WriteUInt32(solt);
        change.WriteUInt32(serial);
        change.WriteBit(true);
        byte[] name = Encoding.UTF8.GetBytes(characterId + "\0");
        change.WriteBit(false);
        change.WriteInt32(name.Length);
        change.WriteBytes(name);
        change.WriteInt32(0);

        var w = new BitWriter();
        w.WriteBits(0, 6);         // connection prefix
        w.WriteUInt32(0);          // packed header: one history word
        w.WriteUInt32(0);
        w.WriteBit(true);          // packet info
        w.WriteSerializeInt(5, 1024);
        w.WriteBit(true);          // hasServerFrameTime, without the byte
        WriteBunch(w, 5, reliable: false, WorldRpcRouter.ServerMovePackedFn, move);
        WriteBunch(w, 5, reliable: true, 194, change);
        w.WriteBits(1, 2);
        return w.ToRawBytes();
    }

    /// <summary>ServerUpdateLevelVisibility as the client writes it.</summary>
    public static byte[] BuildLevelRequest(string level, bool visible, uint transaction, int sequence) =>
        BuildRequest(3, sequence, WorldRpcRouter.ServerUpdateLevelVisibilityFn, CharacterSystem.PlayerControllerFunctionCount, rpc =>
        {
            var w = rpc.Raw;
            w.WriteBits(visible ? 0b0111u : 0b0011u, 4);
            RpcWriter.RawName(w, level);
            w.WriteBit(transaction != 0);
            w.WritePackedUInt32(transaction);
        });

    /// <summary>A client packet with one reliable call.</summary>
    public static byte[] BuildRequest(int channel, int sequence, int function, int functionCount, Action<RpcWriter> writeArgs)
    {
        var args = new BitWriter();
        writeArgs(new RpcWriter(args));
        var w = new BitWriter();
        w.WriteBits(0, 6);
        w.WriteUInt32(0);
        w.WriteUInt32(0);
        w.WriteBit(true);
        w.WriteSerializeInt(5, 1024);
        w.WriteBit(true);
        WriteBunch(w, channel, true, function, args, functionCount, sequence);
        w.WriteBits(1, 2);
        return w.ToRawBytes();
    }

    /// <summary>A request to the AchievementComponent: client blocks carry its NetGUID and size.</summary>
    public static byte[] BuildComponentRequest(int sequence, int function, Action<RpcWriter> writeArgs,
        ulong component = CharacterSystem.AchievementComponentGuid, int functionCount = AchievementSystem.FunctionCount)
    {
        var args = new BitWriter();
        writeArgs(new RpcWriter(args));
        var call = new BitWriter();
        WriteFunction(call, function, functionCount);
        call.WritePackedUInt32((uint)args.Position);
        call.WriteBitsFrom(args.ToRawBytes(), args.Position);
        var block = new BitWriter();
        block.WriteBits(0, 2);
        block.WritePackedUInt64(component);
        block.WritePackedUInt32((uint)call.Position);
        block.WriteBitsFrom(call.ToRawBytes(), call.Position);
        return BuildPacket(4, sequence, block);
    }

    static byte[] BuildMergedTracking(string quest)
    {
        var track = new BitWriter();
        new RpcWriter(track).Name(quest).Bool(false);
        var blocks = WriteBlock(QuestSystem.CancelTrackFn, new BitWriter(), CharacterSystem.PlayerStateFunctionCount);
        var second = WriteBlock(QuestSystem.SetTrackFn, track, CharacterSystem.PlayerStateFunctionCount);
        blocks.WriteBitsFrom(second.ToRawBytes(), second.Position);
        var w = new BitWriter();
        w.WriteBits(0, 6);
        w.WriteUInt32(0);
        w.WriteUInt32(0);
        w.WriteBit(true);
        w.WriteSerializeInt(5, 1024);
        w.WriteBit(true);
        WriteBlocks(w, 4, true, 1, blocks);
        w.WriteBits(1, 2);
        return w.ToRawBytes();
    }

    static void WriteBunch(BitWriter w, int channel, bool reliable, int function, BitWriter args,
        int functionCount = CharacterSystem.PawnFunctionCount, int sequence = 1) =>
        WriteBlocks(w, channel, reliable, sequence, WriteBlock(function, args, functionCount));

    /// <summary>FArchive::SerializeInt stops as soon as the next bit could not fit (BitWriter.WriteSerializeInt is fixed-width).</summary>
    static void WriteFunction(BitWriter w, int function, int functionCount)
    {
        int written = 0;
        for (int mask = 1; written + mask < functionCount; mask <<= 1)
        {
            w.WriteBit((function & mask) != 0);
            written |= function & mask;
        }
    }

    static byte[] BuildPacket(int channel, int sequence, BitWriter blocks)
    {
        var w = new BitWriter();
        w.WriteBits(0, 6);
        w.WriteUInt32(0);
        w.WriteUInt32(0);
        w.WriteBit(true);
        w.WriteSerializeInt(5, 1024);
        w.WriteBit(true);
        WriteBlocks(w, channel, true, sequence, blocks);
        w.WriteBits(1, 2);
        return w.ToRawBytes();
    }

    static BitWriter WriteBlock(int function, BitWriter args, int functionCount)
    {
        var rpc = new BitWriter();
        WriteFunction(rpc, function, functionCount);
        rpc.WritePackedUInt32((uint)args.Position);
        rpc.WriteBitsFrom(args.ToRawBytes(), args.Position);
        var block = new BitWriter();
        block.WriteBit(false);
        block.WriteBit(true);
        block.WritePackedUInt32((uint)rpc.Position);
        block.WriteBitsFrom(rpc.ToRawBytes(), rpc.Position);
        return block;
    }

    static void WriteBlocks(BitWriter w, int channel, bool reliable, int sequence, BitWriter block)
    {
        w.WriteBit(false);
        w.WriteBit(false);
        w.WriteBit(reliable);
        w.WritePackedUInt32((uint)channel);
        w.WriteBit(false);
        w.WriteBit(false);
        w.WriteBit(false);
        if (reliable)
        {
            w.WriteBits((uint)sequence, 10);
            w.WriteBit(true);
            w.WritePackedUInt32(102);
        }
        w.WriteSerializeInt(block.Position, 8192);
        w.WriteBitsFrom(block.ToRawBytes(), block.Position);
    }
}
