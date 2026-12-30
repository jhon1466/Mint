using Google.FlatBuffers;

namespace Mint.Protocol.Gate;

/// <summary>Gate message ids observed in the 2026-10-24 capture (docs/protocol.md).</summary>
public static class GateMessageId
{
    public const uint LoginRequest = 0x452;
    /// <summary>Characters of the account (S>C). An empty list makes the client open the protagonist choice (F-170).</summary>
    public const uint RoleList = 0x453;
    public const uint CreateRole = 0x45A;
    public const uint EnterWorld = 0x45D;
    public const uint ServerInfo = 0x460;
    public const uint Heartbeat = 0x461;
    public const uint HeartbeatReply = 0x462;
    public const uint SessionHash = 0x7DA;
    /// <summary>LZ4-compressed player data (entity id + serialized records); the client waits for it before joining the world.</summary>
    public const uint PlayerData = 0x671;
}

/// <summary>0x452 client login. Slot meanings inferred from the capture; unknown slots kept raw.</summary>
public sealed record LoginRequest(
    string? ProtocolDate, string? Uid, string? DeviceId, uint Unknown3, string? AppId,
    string? Region, string? Unknown7, string? Language, string? ClientIp, string? Token, string? Token2)
{
    public static LoginRequest Parse(byte[] payload)
    {
        var t = FbTable.Root(payload);
        return new(t.GetString(0), t.GetString(1), t.GetString(2), t.GetUInt32(3), t.GetString(5),
            t.GetString(6), t.GetString(7), t.GetString(8), t.GetString(9), t.GetString(10), t.GetString(11));
    }
}

/// <summary>Builders for server replies. Field slots/types mirror the official server's tables.</summary>
public static class GateReplies
{
    /// <summary>Server time is sent as .NET ticks: UTC and the server's local clock (UTC-4 in the capture).</summary>
    public static (long Utc, long Local) Clock(DateTime utcNow, TimeSpan serverOffset) =>
        (utcNow.Ticks, (utcNow + serverOffset).Ticks);

    public static byte[] HeartbeatReply(uint clientValue, DateTime utcNow, TimeSpan serverOffset)
    {
        var (utc, local) = Clock(utcNow, serverOffset);
        var b = new FlatBufferBuilder(64) { ForceDefaults = true };
        b.StartTable(3);
        b.AddLong(1, utc, 0);
        b.AddLong(2, local, 0);
        b.AddUint(0, clientValue, 0);
        b.Finish(b.EndTable());
        return b.SizedByteArray();
    }

    /// <summary>
    /// 0x460 ServerVersionCmd, sent right after login. The client reads it at fixed field offsets, so the
    /// physical layout must match the official server exactly (vtable + offsets from docs/protocol.md).
    /// Constants (15, 300, 23002, 49476) are protocol values; meaning unknown. Values are Mint's own.
    /// </summary>
    public static byte[] ServerInfo(string protocolDate, string serverIp, byte[] key32, DateTime utcNow, TimeSpan serverOffset)
    {
        var (utc, local) = Clock(utcNow, serverOffset);
        return new FaithfulTable(56)
            .String(8, protocolDate)   // slot 0
            .String(12, serverIp)      // slot 1
            .U32(16, 49476)            // slot 2
            .Byte(7, 1)                // slot 3
            .U32(20, 15)               // slot 4
            .U32(24, 300)              // slot 5
            .U32(28, 23002)            // slot 6
            .I64(40, utc)              // slot 7
            .I64(48, local)            // slot 8
            .Vector(32, key32)         // slot 9
            .Vector(36, [])            // slot 10
            // Heap order matches the official server: empty vector (slot10), IP (slot1), date (slot0), key (slot9).
            .Build([8, 12, 16, 7, 20, 24, 28, 40, 48, 32, 36], heapOrder: [36, 12, 8, 32]);
    }

    public static byte[] SessionHash(string hex32)
    {
        var b = new FlatBufferBuilder(64);
        var s = b.CreateString(hex32);
        b.StartTable(1);
        b.AddOffset(0, s.Value, 0);
        b.Finish(b.EndTable());
        return b.SizedByteArray();
    }

    /// <summary>
    /// 0x671 payload: LZ4 block of a FlatBuffer table { slot0 u64 entityId, slot1 [ubyte] records }.
    /// The records stream is NTE's own property/record serialization (still being decoded, docs/protocol.md);
    /// Mint generates it from its own player state.
    /// </summary>
    public static byte[] PlayerData(ulong entityId, byte[] records)
    {
        var b = new FlatBufferBuilder(records.Length + 64) { ForceDefaults = true };
        var data = b.CreateVectorBlock(records);
        b.StartTable(2);
        b.AddUlong(0, entityId, 0);
        b.AddOffset(1, data.Value, 0);
        b.Finish(b.EndTable());
        var raw = b.SizedByteArray();
        // Wire format: LZ4 block followed by the uncompressed size (u32 LE).
        var compressed = new byte[K4os.Compression.LZ4.LZ4Codec.MaximumOutputSize(raw.Length) + 4];
        int n = K4os.Compression.LZ4.LZ4Codec.Encode(raw, compressed, K4os.Compression.LZ4.LZ4Level.L00_FAST);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(compressed.AsSpan(n), (uint)raw.Length);
        return compressed[..(n + 4)];
    }

    /// <summary>Inverse of <see cref="PlayerData"/> (for tests and analysis).</summary>
    public static (ulong EntityId, byte[] Records) ParsePlayerData(byte[] payload)
    {
        int size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(payload.Length - 4));
        var raw = new byte[size];
        int n = K4os.Compression.LZ4.LZ4Codec.Decode(payload.AsSpan(0, payload.Length - 4), raw);
        if (n != size) throw new InvalidDataException($"LZ4 decode failed ({n} of {size})");
        var t = FbTable.Root(raw);
        return (t.GetUInt64(0), t.GetVector(1) ?? []);
    }

    /// <summary>
    /// 0x45D ClientTravelCmd: tells the client which world server (UDP) to join and where to spawn. The client
    /// reads it at fixed field offsets, so the physical layout matches the official server exactly
    /// (vtable + offsets from docs/protocol.md). Values are Mint's own.
    /// </summary>
    public static byte[] EnterWorld(string uid, string worldAddress, string transform, string playerBlueprint, ulong entityId, ulong unknown0, string saveInfo = "TagOthers", bool changingMap = false)
    {
        return new FaithfulTable(68)
            .U64(48, unknown0)          // slot 0
            .String(8, uid)             // slot 1
            .Vector(12, [])             // slot 2
            .String(16, saveInfo)       // slot 3
            .String(20, worldAddress)   // slot 4
            .String(24, transform)      // slot 5
            .Vector(28, [])             // slot 6
            .U64(56, entityId)          // slot 7
            .String(32, playerBlueprint)// slot 8
            .U32(36, 0)                 // slot 10
            .U32(40, changingMap ? 3u : 1u) // slot 11: 1 on login, 3 in the two official changes of map (F-205)
            .Byte(7, 1)                 // slot 12
            .U32(44, 0)                 // slot 13
            // Heap order of the official server, which differs between a login and a change of map.
            .Build([48, 8, 12, 16, 20, 24, 28, 56, 32, 0, 36, 40, 7, 44], heapOrder: changingMap ? [32, 28, 24, 20, 16, 12, 8] : [16, 32, 20, 28, 24, 12, 8]) is var bytes && bytes.Length % 4 != 0
                ? [.. bytes, .. new byte[4 - bytes.Length % 4]] : bytes; // the last text is padded too
    }
}

/// <summary>0x45A: the protagonist chosen by a new account. ERoleSex: 0 = Female, 1 = Male (a missing value is 0).</summary>
public sealed record CreateRoleRequest(string Uid, int Sex)
{
    /// <summary>{ uid, u32 (always 1 in the capture), [{ u8 type 1 = int32, table { value } }] }</summary>
    public static CreateRoleRequest Parse(byte[] payload)
    {
        var bb = new ByteBuffer(payload);
        var t = new Table(bb.GetInt(0), bb);
        static int Slot(Table x, int i) { int o = x.__offset(4 + 2 * i); return o == 0 ? 0 : o + x.bb_pos; }
        int uid = Slot(t, 0), values = Slot(t, 2);
        if (uid == 0 || values == 0) throw new InvalidDataException("Role creation without account or choice.");
        int vector = values + bb.GetInt(values);
        if (bb.GetInt(vector) != 1) throw new InvalidDataException($"Role creation with {bb.GetInt(vector)} values.");
        var value = new Table(t.__indirect(vector + 4), bb);
        int type = Slot(value, 0), content = Slot(value, 1);
        if (type == 0 || bb.Get(type) != 1 || content == 0) throw new InvalidDataException("The choice is not an int32.");
        int number = Slot(new Table(t.__indirect(content), bb), 0);
        return new(t.__string(uid), number == 0 ? 0 : bb.GetInt(number));
    }

    public byte[] Serialize()
    {
        var b = new FlatBufferBuilder(128);
        b.StartTable(1); b.AddInt(0, Sex, 0); int content = b.EndTable();
        b.StartTable(2); b.AddOffset(1, content, 0); b.AddByte(0, 1, 0); int value = b.EndTable();
        b.StartVector(4, 1, 4); b.AddOffset(value);
        int values = b.EndVector().Value, uid = b.CreateString(Uid).Value;
        b.StartTable(3); b.AddOffset(2, values, 0); b.AddUint(1, 1, 0); b.AddOffset(0, uid, 0);
        b.Finish(b.EndTable());
        return b.SizedByteArray();
    }
}

/// <summary>0x453 { uid, session hash, (unused), [{ uid, u64 role id, -, -, save info }] }.</summary>
public static class RoleList
{
    public static string SaveInfo(int sex) => $"\"Sex\":{sex}, \"LastMap\":\"XL_map_bigworld_test\"";

    public static byte[] Empty(string uid) => Build(uid, "", null);
    public static byte[] Single(string uid, string sessionHash, ulong roleId, int sex) => Build(uid, sessionHash, (roleId, SaveInfo(sex)));

    static byte[] Build(string uid, string hash, (ulong Id, string Info)? role)
    {
        var b = new FlatBufferBuilder(256);
        int entry = 0;
        if (role is { } r)
        {
            int owner = b.CreateString(uid).Value, info = b.CreateString(r.Info).Value;
            b.StartTable(5);
            b.AddUlong(1, r.Id, 0);
            b.AddOffset(4, info, 0);
            b.AddOffset(0, owner, 0);
            entry = b.EndTable();
            // The official server finishes the entry as a buffer of its own: its root offset stays before it.
            b.Prep(8, 4);
            b.AddOffset(entry);
        }
        int account = b.CreateString(uid).Value, session = b.CreateString(hash).Value;
        b.StartVector(4, role is null ? 0 : 1, 4);
        if (role is not null) b.AddOffset(entry);
        int roles = b.EndVector().Value;
        b.StartTable(4);
        b.AddOffset(3, roles, 0);
        b.AddOffset(1, session, 0);
        b.AddOffset(0, account, 0);
        b.Finish(b.EndTable());
        return b.SizedByteArray();
    }
}

static class FlatBufferBuilderExtensions
{
    /// <summary>Creates a [ubyte] vector (also used for empty vectors of unknown element type).</summary>
    public static VectorOffset CreateVectorBlock(this FlatBufferBuilder b, byte[] data)
    {
        b.StartVector(1, data.Length, 4);
        for (int i = data.Length - 1; i >= 0; i--) b.PutByte(data[i]);
        return b.EndVector();
    }
}
