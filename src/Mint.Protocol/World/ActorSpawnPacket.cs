using System.Text;

namespace Mint.Protocol.World;

/// <summary>Spawn transform from Mint's player profile, in Unreal world units/degrees.</summary>
public sealed record ActorSpawnTransform(
    double X, double Y, double Z,
    double Pitch, double Yaw, double Roll,
    double ScaleX = 1, double ScaleY = 1, double ScaleZ = 1);

/// <summary>Fresh server-owned actor identity and asset references for one UE Actor channel.</summary>
public sealed record ActorSpawnDefinition(
    int ChannelIndex,
    int ReliableSequence,
    ulong ActorGuid,
    ulong PackageGuid,
    ulong ArchetypeGuid,
    ulong LevelGuid,
    string ClassPath,
    string ArchetypePath,
    string LevelPath,
    ActorSpawnTransform? Transform = null);

/// <summary>Builds a new UE5 Actor-channel open bunch from Mint state and local game asset paths.</summary>
public static class ActorSpawnPacket
{
    const int SequenceMask = 0x3FFF;
    const int MaxBunchPayloadBits = 8192;
    public const string WelcomeMapPath = "/Game/Maps/Map_bigworld/XL_map_bigworld_test";

    public static byte[] Create(byte[] basisPacket, int packetSequence, int clientAck, uint clientHistory,
        ActorSpawnDefinition actor, int jitterClockMs = 0, byte frameTime = 50,
        IReadOnlyList<ulong>? mustBeMappedGuids = null,
        IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)>? initialActorFields = null,
        int extraOpenZeroBits = 0,
        IReadOnlyList<(ulong ObjectGuid, ulong PackageGuid, string ObjectName, string PackagePath)>? extraExports = null)
    {
        ArgumentNullException.ThrowIfNull(basisPacket);
        ArgumentNullException.ThrowIfNull(actor);
        if (basisPacket.Length < 9) throw new InvalidDataException("UE basis packet is too short");
        if (actor.ChannelIndex <= 0) throw new ArgumentOutOfRangeException(nameof(actor.ChannelIndex));
        if (actor.ActorGuid == 0 || (actor.ActorGuid & 1) != 0)
            throw new ArgumentException("Dynamic Actor NetGUID must be nonzero and even", nameof(actor));
        if (actor.PackageGuid == 0 || actor.ArchetypeGuid == 0 || actor.LevelGuid == 0)
            throw new ArgumentException("Class, archetype, and level NetGUIDs must be nonzero", nameof(actor));
        ArgumentException.ThrowIfNullOrWhiteSpace(actor.ClassPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor.ArchetypePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor.LevelPath);

        var exports = extraExports ?? [];
        var payload = new BitWriter();
        payload.WriteBit(false); // no NetFieldExport layout table
        payload.WriteInt32(1 + exports.Count); // archetype CDO export (+ optional extra class exports like BP_HTHUD_C)
        string classPackage = GetPackagePath(actor.ClassPath);
        WriteObjectExport(payload, actor.ArchetypeGuid, actor.PackageGuid,
            GetObjectName(actor.ArchetypePath), classPackage);
        foreach (var exp in exports)
        {
            if (string.IsNullOrEmpty(exp.PackagePath))
            {
                // Stably-named subobject of an already-exported actor (e.g. InventoryComponent on PlayerState).
                payload.WritePackedUInt64(exp.ObjectGuid);
                payload.WriteByte(1); // ExportFlags = bHasPath
                payload.WritePackedUInt64(exp.PackageGuid); // OuterGuid = owning actor NetGUID
                payload.WriteByte(0); // the owner is already open: no path
                WriteFString(payload, exp.ObjectName);
            }
            else
            {
                WriteObjectExport(payload, exp.ObjectGuid, exp.PackageGuid, exp.ObjectName, exp.PackagePath);
            }
        }

        // Must-be-mapped GUIDs (read by UActorChannel::ReceivedBunch after the exports, before the actor
        // content). The client blocks the spawn until these NetGUIDs are loaded; this lets async-loaded
        // classes (e.g. the player character blueprint) resolve their archetype instead of failing with
        // "Unresolved Archetype GUID". Empty when every referenced class is already loaded.
        var mustBeMapped = mustBeMappedGuids ?? [];
        if (mustBeMapped.Count > 0) // present only when bHasMustBeMappedGUIDs is set in the bunch header
        {
            payload.WriteUInt16((ushort)mustBeMapped.Count);
            foreach (var guid in mustBeMapped) payload.WritePackedUInt64(guid);
        }

        payload.WritePackedUInt64(actor.ActorGuid);
        payload.WritePackedUInt64(actor.ArchetypeGuid);
        // Actor level: a null reference places the actor in the client's persistent level. Exporting the
        // map package here made the client read it as a UPackage where a ULevel was expected
        // ("Forged object ... expecting Class /Script/Engine.Level"), corrupting the rest of the bunch.
        payload.WritePackedUInt64(0);
        WriteSpawnVector(payload, actor.Transform is not null, actor.Transform?.X ?? 0,
            actor.Transform?.Y ?? 0, actor.Transform?.Z ?? 0);
        WriteSpawnRotation(payload, actor.Transform);
        WriteSpawnVector(payload, actor.Transform is not null, actor.Transform?.ScaleX ?? 1,
            actor.Transform?.ScaleY ?? 1, actor.Transform?.ScaleZ ?? 1);
        WriteSpawnVector(payload, false, 0, 0, 0); // velocity defaults to zero
        // Class-specific OnActorChannelOpen prefix before any content block:
        // - ch3 (AHTPlayerController): 40 zero bits (uint8 NetPlayerIndex + uint32, verified in capture + 1.5.5 live)
        // - ch4 (AHTPlayerState in 1.5.5): 1 zero bit (verified by live offset-5 NetGUID 683 trace)
        for (int i = 0; i < extraOpenZeroBits; i++)
            payload.WriteBit(false);

        // Initial actor properties belong to the open bunch after SerializeNewActor. For the
        // PlayerController this can carry role state and references to other Mint-generated actors.
        if (initialActorFields is { Count: > 0 })
            ActorPropertyPacket.WriteActorContentBlock(payload, initialActorFields);

        if (payload.Position > MaxBunchPayloadBits)
            throw new InvalidDataException($"Actor spawn bunch exceeds {MaxBunchPayloadBits} bits");

        var header = ControlPacket.ReadPacketHeader(basisPacket);
        var body = new BitWriter();
        body.WriteUInt32(((uint)(packetSequence & SequenceMask) << 18) |
                         ((uint)(clientAck & SequenceMask) << 4));
        body.WriteUInt32(clientHistory);
        body.WriteBit(true); // packet info
        body.WriteSerializeInt(jitterClockMs & 0x3FF, 1024);
        body.WriteBit(true); // server frame time
        body.WriteByte(frameTime);

        body.WriteBit(true);  // bOpen || bClose
        body.WriteBit(true);  // bOpen
        body.WriteBit(false); // not close
        body.WriteBit(false); // not paused
        body.WriteBit(true);  // reliable
        body.WritePackedUInt32((uint)actor.ChannelIndex);
        body.WriteBit(true);  // package-map exports
        body.WriteBit(mustBeMapped.Count > 0); // bHasMustBeMappedGUIDs
        body.WriteBit(false); // not partial
        body.WriteBits((uint)actor.ReliableSequence & 0x3FF, 10);
        body.WriteBit(true);  // hardcoded EName.Actor
        body.WritePackedUInt32(102);
        if (payload.Position >= MaxBunchPayloadBits)
            throw new InvalidDataException($"Bunch payload of {payload.Position} bits does not fit in one packet.");
        body.WriteSerializeInt(payload.Position, MaxBunchPayloadBits);
        body.WriteBitsFrom(payload.ToRawBytes(), payload.Position);
        body.WriteBit(true); // FlushNet terminator

        var packet = new BitWriter();
        packet.WriteBits((uint)header.ConnectionPrefix, 6);
        packet.WriteBitsFrom(body.ToRawBytes(), body.Position);
        packet.WriteBit(true); // stateless handler output terminator
        return packet.ToRawBytes();
    }

    public static byte[] CreateStatic(byte[] basisPacket, int packetSequence, int clientAck, uint clientHistory,
        int channelIndex, int reliableSequence, ulong staticActorGuid,
        IReadOnlyList<(ulong Guid, ulong OuterGuid, string Path)> exports,
        IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)>? initialActorFields = null,
        int jitterClockMs = 0, byte frameTime = 50)
    {
        ArgumentNullException.ThrowIfNull(basisPacket);
        ArgumentNullException.ThrowIfNull(exports);
        if (basisPacket.Length < 9) throw new InvalidDataException("UE basis packet is too short");
        if (channelIndex <= 0) throw new ArgumentOutOfRangeException(nameof(channelIndex));
        if (staticActorGuid == 0 || (staticActorGuid & 1) == 0)
            throw new ArgumentException("Static Actor NetGUID must be odd", nameof(staticActorGuid));

        var payload = new BitWriter();
        payload.WriteBit(false); // no NetFieldExport layout table
        payload.WriteInt32(exports.Count);
        foreach (var exp in exports)
        {
            payload.WritePackedUInt64(exp.Guid);
            payload.WriteByte(1); // ExportFlags = bHasPath
            payload.WritePackedUInt64(exp.OuterGuid);
            if (exp.OuterGuid != 0)
                payload.WriteByte(0); // OuterGuid already exported earlier in the chain
            WriteFString(payload, exp.Path);
        }

        // Static actor: IsDynamic() is false, so SerializeNewActor only reads the odd ActorGuid.
        payload.WritePackedUInt64(staticActorGuid);

        if (initialActorFields is { Count: > 0 })
            ActorPropertyPacket.WriteActorContentBlock(payload, initialActorFields);

        if (payload.Position > MaxBunchPayloadBits)
            throw new InvalidDataException($"Static actor spawn bunch exceeds {MaxBunchPayloadBits} bits");

        var header = ControlPacket.ReadPacketHeader(basisPacket);
        var body = new BitWriter();
        body.WriteUInt32(((uint)(packetSequence & SequenceMask) << 18) |
                         ((uint)(clientAck & SequenceMask) << 4));
        body.WriteUInt32(clientHistory);
        body.WriteBit(true); // packet info
        body.WriteSerializeInt(jitterClockMs & 0x3FF, 1024);
        body.WriteBit(true); // server frame time
        body.WriteByte(frameTime);

        body.WriteBit(true);  // bOpen || bClose
        body.WriteBit(true);  // bOpen
        body.WriteBit(false); // not close
        body.WriteBit(false); // not paused
        body.WriteBit(true);  // reliable
        body.WritePackedUInt32((uint)channelIndex);
        body.WriteBit(exports.Count > 0); // package-map exports
        body.WriteBit(false); // no must-be-mapped GUIDs
        body.WriteBit(false); // not partial
        body.WriteBits((uint)reliableSequence & 0x3FF, 10);
        body.WriteBit(true);  // hardcoded EName.Actor
        body.WritePackedUInt32(102);
        if (payload.Position >= MaxBunchPayloadBits)
            throw new InvalidDataException($"Bunch payload of {payload.Position} bits does not fit in one packet.");
        body.WriteSerializeInt(payload.Position, MaxBunchPayloadBits);
        body.WriteBitsFrom(payload.ToRawBytes(), payload.Position);
        body.WriteBit(true); // FlushNet terminator

        var packet = new BitWriter();
        packet.WriteBits((uint)header.ConnectionPrefix, 6);
        packet.WriteBitsFrom(body.ToRawBytes(), body.Position);
        packet.WriteBit(true); // stateless handler output terminator
        return packet.ToRawBytes();
    }

    static string GetPackagePath(string objectPath)
    {
        int separator = objectPath.LastIndexOf('.');
        if (separator <= 0 || separator == objectPath.Length - 1)
            throw new InvalidDataException($"Actor class path must contain package and object name: {objectPath}");
        return objectPath[..separator];
    }

    static string GetObjectName(string objectPath)
    {
        int separator = objectPath.LastIndexOf('.');
        if (separator <= 0 || separator == objectPath.Length - 1)
            throw new InvalidDataException($"Actor archetype path must contain package and object name: {objectPath}");
        return objectPath[(separator + 1)..];
    }

    static void WriteObjectExport(BitWriter writer, ulong guid, ulong outerGuid, string path, string? outerPath = null)
    {
        writer.WritePackedUInt64(guid);
        writer.WriteByte(1); // HasPath, no checksum
        if (outerGuid == 0)
            writer.WritePackedUInt64(0);
        else
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(outerPath);
            WriteObjectExport(writer, outerGuid, 0, outerPath);
        }
        WriteFString(writer, path);
    }

    static void WriteFString(BitWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value + "\0");
        writer.WriteInt32(bytes.Length);
        writer.WriteBytes(bytes);
    }

    static void WriteSpawnVector(BitWriter writer, bool serialize, double x, double y, double z)
    {
        writer.WriteBit(serialize);
        if (!serialize) return;
        writer.WriteBit(false); // FVector3d, not quantized
        writer.WriteDouble(x);
        writer.WriteDouble(y);
        writer.WriteDouble(z);
    }

    static void WriteSpawnRotation(BitWriter writer, ActorSpawnTransform? transform)
    {
        bool serialize = transform is not null;
        writer.WriteBit(serialize);
        if (!serialize) return;
        WriteCompressedAxis(writer, transform!.Pitch);
        WriteCompressedAxis(writer, transform.Yaw);
        WriteCompressedAxis(writer, transform.Roll);
    }

    static void WriteCompressedAxis(BitWriter writer, double angle)
    {
        bool nonzero = angle != 0;
        writer.WriteBit(nonzero);
        if (!nonzero) return;
        ushort compressed = unchecked((ushort)Math.Round(angle * (65536.0 / 360.0), MidpointRounding.AwayFromZero));
        writer.WriteUInt16(compressed);
    }
}
