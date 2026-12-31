namespace Mint.Protocol.World;

/// <summary>Builds a reliable Actor-channel RPC bunch from Mint-owned session state.</summary>
public static class ActorRpcPacket
{
    const int SequenceMask = 0x3FFF;
    const int MaxBunchPayloadBits = 8192;

    public static byte[] Create(byte[] basisPacket, int packetSequence, int clientAck, uint clientHistory,
        int channelIndex, int reliableSequence, int functionIndex, int functionCount, ulong pawnGuid,
        int jitterClockMs = 0, byte frameTime = 50)
    {
        if (pawnGuid == 0) throw new ArgumentOutOfRangeException(nameof(pawnGuid));
        return Create(basisPacket, packetSequence, clientAck, clientHistory, channelIndex, reliableSequence,
            functionIndex, functionCount, w => w.WritePackedUInt64(pawnGuid), jitterClockMs, frameTime);
    }

    public static byte[] Create(byte[] basisPacket, int packetSequence, int clientAck, uint clientHistory,
        int channelIndex, int reliableSequence, int functionIndex, int functionCount,
        Action<BitWriter>? writeArgs = null, int jitterClockMs = 0, byte frameTime = 50,
        int defaultParamCount = 0, ulong subobjectGuid = 0,
        (ulong ObjectGuid, ulong OuterGuid, string ObjectName)? subobjectExport = null, bool reliable = true,
        bool firstPresenceBit = true, IReadOnlyList<Action<BitWriter>>? moreCalls = null, Action<BitWriter>? pathExport = null, int pathExportCount = 1)
    {
        ArgumentNullException.ThrowIfNull(basisPacket);
        if (basisPacket.Length < 9) throw new InvalidDataException("UE basis packet is too short");
        if (channelIndex <= 0) throw new ArgumentOutOfRangeException(nameof(channelIndex));
        if (functionCount < 2 || functionIndex < 0 || functionIndex >= functionCount)
            throw new ArgumentOutOfRangeException(nameof(functionIndex));
        if (defaultParamCount < 0) throw new ArgumentOutOfRangeException(nameof(defaultParamCount));

        // UE5 Actor RPC format (verified against official capture ch3 fn=42 / fn=50 / fn=24 and 1.5.5 live logs):
        // SerializeInt(functionIndex, functionCount), packed argBits, then:
        // - 0 bits for 0-param RPCs (writeArgs == null && defaultParamCount == 0)
        // - N zero bits for N-param RPCs where every parameter uses its default value (ReceivePropertiesForRPC reads 1 bit/param)
        // - 1 one bit followed by serialized parameter values when writeArgs is provided.
        var rpcArgument = new BitWriter();
        if (writeArgs is not null)
        {
            if (firstPresenceBit) rpcArgument.WriteBit(true); // otherwise writeArgs writes every presence bit
            writeArgs(rpcArgument);
        }
        else if (defaultParamCount > 0)
        {
            rpcArgument.WriteBits(0, defaultParamCount);
        }

        var rpc = new BitWriter();
        WriteSerializeInt(rpc, functionIndex, functionCount);
        rpc.WritePackedUInt32((uint)rpcArgument.Position);
        if (rpcArgument.Position > 0)
            rpc.WriteBitsFrom(rpcArgument.ToRawBytes(), rpcArgument.Position);
        foreach (var writeCall in moreCalls ?? []) // more calls of the same function in one block, with all their presence bits
        {
            var arguments = new BitWriter();
            writeCall(arguments);
            WriteSerializeInt(rpc, functionIndex, functionCount);
            rpc.WritePackedUInt32((uint)arguments.Position);
            rpc.WriteBitsFrom(arguments.ToRawBytes(), arguments.Position);
        }

        var block = new BitWriter();
        if (subobjectExport is { } exp)
        {
            block.WriteBit(false); // no NetFieldExport layout table
            block.WriteInt32(1);   // 1 subobject NetGUID export
            block.WritePackedUInt64(exp.ObjectGuid);
            block.WriteByte(1);    // ExportFlags = bHasPath
            block.WritePackedUInt64(exp.OuterGuid);
            block.WriteByte(0);    // OuterGuid (already spawned actor) ExportFlags = 0 (no path)
            byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(exp.ObjectName + "\0");
            block.WriteInt32(nameBytes.Length);
            block.WriteBytes(nameBytes);
        }
        else if (pathExport is not null)
        {
            block.WriteBit(false);
            block.WriteInt32(pathExportCount);
            pathExport(block);
        }
        block.WriteBit(false); // no RepLayout property block
        if (subobjectGuid == 0)
        {
            block.WriteBit(true); // actor content block
        }
        else
        {
            block.WriteBit(false); // subobject content block
            block.WritePackedUInt64(subobjectGuid);
            block.WriteBit(true);  // bStablyNamed
        }
        block.WritePackedUInt32((uint)rpc.Position);
        block.WriteBitsFrom(rpc.ToRawBytes(), rpc.Position);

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
        body.WriteBit(subobjectExport is not null || pathExport is not null); // package-map exports when exporting subobject NetGUID
        body.WriteBit(false); // no must-be-mapped GUID list
        body.WriteBit(false); // not partial
        if (reliable) // only reliable (or opening) bunches carry a channel sequence and the channel name
        {
            body.WriteBits((uint)reliableSequence & 0x3FF, 10);
            body.WriteBit(true); // hardcoded EName.Actor
            body.WritePackedUInt32(102);
        }
        if (block.Position >= MaxBunchPayloadBits)
            throw new InvalidDataException($"Bunch payload of {block.Position} bits does not fit in one packet.");
        body.WriteSerializeInt(block.Position, MaxBunchPayloadBits);
        body.WriteBitsFrom(block.ToRawBytes(), block.Position);
        return Finish(header.ConnectionPrefix, body);
    }

    static byte[] Finish(int connectionPrefix, BitWriter body)
    {
        body.WriteBit(true); // FlushNet terminator
        var packet = new BitWriter();
        packet.WriteBits((uint)connectionPrefix, 6);
        packet.WriteBitsFrom(body.ToRawBytes(), body.Position);
        packet.WriteBit(true); // stateless handler output terminator
        return packet.ToRawBytes();
    }

    /// <summary>Content block of an actor call whose arguments write every presence bit, to be sent with <see cref="CreatePart"/>.</summary>
    /// <param name="subobjectGuid">Component that gets the call, already known by the client; 0: the actor.</param>
    public static BitWriter Block(int functionIndex, int functionCount, Action<BitWriter> writeArgs, ulong subobjectGuid = 0)
    {
        if (functionCount < 2 || functionIndex < 0 || functionIndex >= functionCount) throw new ArgumentOutOfRangeException(nameof(functionIndex));
        var arguments = new BitWriter();
        writeArgs(arguments);
        var rpc = new BitWriter();
        WriteSerializeInt(rpc, functionIndex, functionCount);
        rpc.WritePackedUInt32((uint)arguments.Position);
        rpc.WriteBitsFrom(arguments.ToRawBytes(), arguments.Position);
        var block = new BitWriter();
        block.WriteBit(false); // no RepLayout property block
        block.WriteBit(subobjectGuid == 0); // actor or subobject content block
        if (subobjectGuid != 0) { block.WritePackedUInt64(subobjectGuid); block.WriteBit(true); } // bStablyNamed
        block.WritePackedUInt32((uint)rpc.Position);
        block.WriteBitsFrom(rpc.ToRawBytes(), rpc.Position);
        return block;
    }

    const int PartBits = 7616; // size of the official pieces

    /// <summary>How many packets a block needs; each one takes one reliable sequence, all of them in a row.</summary>
    public static int Parts(BitWriter block) => block.Position < MaxBunchPayloadBits ? 1 : (block.Position + PartBits - 1) / PartBits;

    /// <summary>One packet of a block. A block that does not fit travels as partial bunches, as the official server sends them (F-189).</summary>
    public static byte[] CreatePart(byte[] basisPacket, int packetSequence, int clientAck, uint clientHistory,
        int channelIndex, int reliableSequence, BitWriter block, int part, int jitterClockMs, byte frameTime)
    {
        int parts = Parts(block), start = part * PartBits, bits = parts == 1 ? block.Position : Math.Min(PartBits, block.Position - start);
        var header = ControlPacket.ReadPacketHeader(basisPacket);
        var body = new BitWriter();
        body.WriteUInt32(((uint)(packetSequence & SequenceMask) << 18) | ((uint)(clientAck & SequenceMask) << 4));
        body.WriteUInt32(clientHistory);
        body.WriteBit(true); // packet info
        body.WriteSerializeInt(jitterClockMs & 0x3FF, 1024);
        body.WriteBit(true); // server frame time
        body.WriteByte(frameTime);
        body.WriteBit(false); // not open or close
        body.WriteBit(false); // not paused
        body.WriteBit(true);  // reliable
        body.WritePackedUInt32((uint)channelIndex);
        body.WriteBit(false); // no package-map exports
        body.WriteBit(false); // no must-be-mapped GUID list
        body.WriteBit(parts > 1);
        body.WriteBits((uint)reliableSequence & 0x3FF, 10);
        if (parts > 1) { body.WriteBit(part == 0); body.WriteBit(false); body.WriteBit(part == parts - 1); } // first, end of exports, last (F-189)
        body.WriteBit(true); // hardcoded EName.Actor
        body.WritePackedUInt32(102);
        body.WriteSerializeInt(bits, MaxBunchPayloadBits);
        body.WriteBitsFrom(block.ToRawBytes()[(start / 8)..], bits);
        return Finish(header.ConnectionPrefix, body);
    }

    static void WriteSerializeInt(BitWriter writer, int value, int valueMax)
    {
        if (valueMax < 2 || value < 0 || value >= valueMax)
            throw new ArgumentOutOfRangeException(nameof(value));

        int reconstructed = 0;
        for (int mask = 1; reconstructed + mask < valueMax; mask <<= 1)
        {
            bool set = (value & mask) != 0;
            writer.WriteBit(set);
            if (set) reconstructed |= mask;
        }
    }
}
