namespace Mint.Protocol.World;

/// <summary>Initial replicated fields sent after all dynamically referenced actors are open.</summary>
public static class ActorPropertyPacket
{
    const int SequenceMask = 0x3FFF;
    const int MaxBunchPayloadBits = 8192;

    public static byte[] Create(byte[] basisPacket, int packetSequence, int clientAck, uint clientHistory,
        int channelIndex, int reliableSequence,
        IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> fields,
        int jitterClockMs = 0, byte frameTime = 50, bool reliable = true)
    {
        ArgumentNullException.ThrowIfNull(basisPacket);
        ArgumentNullException.ThrowIfNull(fields);
        if (basisPacket.Length < 9) throw new InvalidDataException("UE basis packet is too short");
        if (channelIndex <= 0) throw new ArgumentOutOfRangeException(nameof(channelIndex));

        var block = new BitWriter();
        WriteActorContentBlock(block, fields);

        var header = ControlPacket.ReadPacketHeader(basisPacket);
        var body = new BitWriter();
        body.WriteUInt32(((uint)(packetSequence & SequenceMask) << 18) |
                         ((uint)(clientAck & SequenceMask) << 4));
        body.WriteUInt32(clientHistory);
        body.WriteBit(true); // packet info
        body.WriteSerializeInt(jitterClockMs & 0x3FF, 1024);
        body.WriteBit(true); // server frame time
        body.WriteByte(frameTime);

        body.WriteBit(false); // not open or close
        body.WriteBit(false); // not paused
        body.WriteBit(reliable);
        body.WritePackedUInt32((uint)channelIndex);
        body.WriteBit(false); // no package-map exports
        body.WriteBit(false); // no must-be-mapped GUID list
        body.WriteBit(false); // not partial
        if (reliable) // only reliable (or opening) bunches carry a channel sequence and the channel name
        {
            body.WriteBits((uint)reliableSequence & 0x3FF, 10);
            body.WriteBit(true); // channel name is the hardcoded EName.Actor
            body.WritePackedUInt32(102);
        }
        if (block.Position >= MaxBunchPayloadBits)
            throw new InvalidDataException($"Bunch payload of {block.Position} bits does not fit in one packet.");
        body.WriteSerializeInt(block.Position, MaxBunchPayloadBits);
        body.WriteBitsFrom(block.ToRawBytes(), block.Position);
        body.WriteBit(true); // FlushNet terminator

        var packet = new BitWriter();
        packet.WriteBits((uint)header.ConnectionPrefix, 6);
        packet.WriteBitsFrom(body.ToRawBytes(), body.Position);
        packet.WriteBit(true); // stateless handler output terminator
        return packet.ToRawBytes();
    }

    /// <summary>Builds a reliable RepLayout update for a stably-named subobject (e.g. AttributeSet, AbilitySystemComponent).</summary>
    public static byte[] CreateSubobject(byte[] basisPacket, int packetSequence, int clientAck, uint clientHistory,
        int channelIndex, int reliableSequence, ulong subobjectGuid, ulong outerActorGuid, string subobjectName,
        IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> fields,
        int jitterClockMs = 0, byte frameTime = 50,
        IReadOnlyList<(ulong ObjectGuid, ulong PackageGuid, string ObjectName, string PackagePath)>? extraExports = null,
        Action<BitWriter>? writeAfterRepLayout = null,
        Action<BitWriter>? fieldStreamOnly = null, IReadOnlyList<ulong>? mustBeMapped = null)
    {
        ArgumentNullException.ThrowIfNull(basisPacket);
        ArgumentNullException.ThrowIfNull(fields);
        if (basisPacket.Length < 9) throw new InvalidDataException("UE basis packet is too short");
        if (channelIndex <= 0) throw new ArgumentOutOfRangeException(nameof(channelIndex));
        if (subobjectGuid == 0 || outerActorGuid == 0) throw new ArgumentOutOfRangeException(nameof(subobjectGuid));

        var properties = new BitWriter();
        if (fieldStreamOnly is not null)
        {
            // No RepLayout part: the block payload is only a field stream (custom delta / RPC fields).
            fieldStreamOnly(properties);
        }
        else
        {
            properties.WriteBit(false); // no checksum
            foreach (var (handle, writePayload) in fields)
            {
                properties.WritePackedUInt32(handle);
                writePayload(properties);
            }
            properties.WritePackedUInt32(0);
            writeAfterRepLayout?.Invoke(properties);
        }

        var exports = extraExports ?? [];
        var block = new BitWriter();
        // Package-map export for stably-named subobject under outerActorGuid (+ optional CDO/class exports)
        block.WriteBit(false); // no NetFieldExport layout table
        block.WriteInt32(1 + exports.Count);
        block.WritePackedUInt64(subobjectGuid);
        block.WriteByte(1);    // ExportFlags = bHasPath
        block.WritePackedUInt64(outerActorGuid);
        block.WriteByte(0);    // outerActorGuid already spawned, no path
        byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(subobjectName + "\0");
        block.WriteInt32(nameBytes.Length);
        block.WriteBytes(nameBytes);

        foreach (var (objGuid, pkgGuid, objName, pkgPath) in exports)
        {
            block.WritePackedUInt64(objGuid);
            block.WriteByte(1); // ExportFlags = bHasPath
            block.WritePackedUInt64(pkgGuid);
            block.WriteByte(1); // package ExportFlags = bHasPath
            block.WritePackedUInt64(0); // package Outer = null
            byte[] pkgBytes = System.Text.Encoding.UTF8.GetBytes(pkgPath + "\0");
            block.WriteInt32(pkgBytes.Length);
            block.WriteBytes(pkgBytes);
            byte[] objBytes = System.Text.Encoding.UTF8.GetBytes(objName + "\0");
            block.WriteInt32(objBytes.Length);
            block.WriteBytes(objBytes);
        }

        // After the exports, as in ActorSpawnPacket: the client loads these before it reads the rest.
        if (mustBeMapped is { Count: > 0 })
        {
            block.WriteUInt16((ushort)mustBeMapped.Count);
            foreach (ulong guid in mustBeMapped) block.WritePackedUInt64(guid);
        }

        block.WriteBit(fieldStreamOnly is null); // has RepLayout
        block.WriteBit(false); // subobject content block
        block.WritePackedUInt64(subobjectGuid);
        block.WriteBit(true);  // bStablyNamed
        block.WritePackedUInt32((uint)properties.Position);
        block.WriteBitsFrom(properties.ToRawBytes(), properties.Position);

        var header = ControlPacket.ReadPacketHeader(basisPacket);
        var body = new BitWriter();
        body.WriteUInt32(((uint)(packetSequence & SequenceMask) << 18) |
                         ((uint)(clientAck & SequenceMask) << 4));
        body.WriteUInt32(clientHistory);
        body.WriteBit(true); // packet info
        body.WriteSerializeInt(jitterClockMs & 0x3FF, 1024);
        body.WriteBit(true); // server frame time
        body.WriteByte(frameTime);

        body.WriteBit(false); // not open or close
        body.WriteBit(false); // not paused
        body.WriteBit(true);  // reliable
        body.WritePackedUInt32((uint)channelIndex);
        body.WriteBit(true);  // has package-map exports
        body.WriteBit(mustBeMapped is { Count: > 0 }); // bHasMustBeMappedGUIDs
        body.WriteBit(false); // not partial
        body.WriteBits((uint)reliableSequence & 0x3FF, 10);
        body.WriteBit(true);  // hardcoded EName.Actor
        body.WritePackedUInt32(102);
        if (block.Position >= MaxBunchPayloadBits)
            throw new InvalidDataException($"Bunch payload of {block.Position} bits does not fit in one packet.");
        body.WriteSerializeInt(block.Position, MaxBunchPayloadBits);
        body.WriteBitsFrom(block.ToRawBytes(), block.Position);
        body.WriteBit(true); // FlushNet terminator

        var packet = new BitWriter();
        packet.WriteBits((uint)header.ConnectionPrefix, 6);
        packet.WriteBitsFrom(body.ToRawBytes(), body.Position);
        packet.WriteBit(true);
        return packet.ToRawBytes();
    }

    /// <summary>Appends one generated actor RepLayout content block to an open bunch payload.</summary>
    public static void WriteActorContentBlock(BitWriter bunchPayload,
        IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> fields)
    {
        ArgumentNullException.ThrowIfNull(bunchPayload);
        ArgumentNullException.ThrowIfNull(fields);

        // Legacy RepLayout stream: optional-checksum marker, packed handle, native property value,
        // then handle zero. Property serializers carry their own lengths (for example FString).
        var properties = new BitWriter();
        properties.WriteBit(false);
        foreach (var (handle, writePayload) in fields)
        {
            properties.WritePackedUInt32(handle);
            writePayload(properties);
        }
        properties.WritePackedUInt32(0);

        bunchPayload.WriteBit(true); // has RepLayout
        bunchPayload.WriteBit(true); // actor content block
        bunchPayload.WritePackedUInt32((uint)properties.Position);
        bunchPayload.WriteBitsFrom(properties.ToRawBytes(), properties.Position);
    }
}
