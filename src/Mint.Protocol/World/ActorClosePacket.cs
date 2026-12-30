namespace Mint.Protocol.World;

/// <summary>Builds the reliable bunch that closes an actor channel; the client then destroys the actor.</summary>
public static class ActorClosePacket
{
    const int SequenceMask = 0x3FFF;
    const int MaxBunchPayloadBits = 8192;

    public static byte[] Create(byte[] basisPacket, int packetSequence, int clientAck, uint clientHistory,
        int channelIndex, int reliableSequence, int jitterClockMs = 0, byte frameTime = 50)
    {
        ArgumentNullException.ThrowIfNull(basisPacket);
        if (channelIndex <= 0) throw new ArgumentOutOfRangeException(nameof(channelIndex));

        var header = ControlPacket.ReadPacketHeader(basisPacket);
        var body = new BitWriter();
        body.WriteUInt32(((uint)(packetSequence & SequenceMask) << 18) |
                         ((uint)(clientAck & SequenceMask) << 4));
        body.WriteUInt32(clientHistory);
        body.WriteBit(true); // packet info
        body.WriteSerializeInt(jitterClockMs & 0x3FF, 1024);
        body.WriteBit(true); // server frame time
        body.WriteByte(frameTime);

        body.WriteBit(true);  // opens or closes the channel
        body.WriteBit(false); // not open
        body.WriteBit(true);  // close
        body.WriteBits(0, 4); // EChannelCloseReason::Destroyed
        body.WriteBit(false); // not paused
        body.WriteBit(true);  // reliable
        body.WritePackedUInt32((uint)channelIndex);
        body.WriteBit(false); // no package-map exports
        body.WriteBit(false); // no must-be-mapped GUID list
        body.WriteBit(false); // not partial
        body.WriteBits((uint)reliableSequence & 0x3FF, 10);
        body.WriteBit(true);  // hardcoded EName.Actor
        body.WritePackedUInt32(102);
        body.WriteSerializeInt(0, MaxBunchPayloadBits);
        body.WriteBit(true);  // FlushNet terminator

        var packet = new BitWriter();
        packet.WriteBits((uint)header.ConnectionPrefix, 6);
        packet.WriteBitsFrom(body.ToRawBytes(), body.Position);
        packet.WriteBit(true);
        return packet.ToRawBytes();
    }
}
