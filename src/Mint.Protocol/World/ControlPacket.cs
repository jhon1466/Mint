using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Mint.Protocol.World;

/// <summary>Minimal UE5 packet-notify and control-channel serializer for the initial NMT exchange.</summary>
public static class ControlPacket
{
    const int SequenceMask = 0x3FFF;
    const int ReliableSequenceMask = 0x03FF;
    const byte ChallengeFrameTime = 49;

    public readonly record struct PacketHeader(int ConnectionPrefix, int Sequence, int Ack, int HistoryWordCount, uint FirstHistoryWord);

    public static PacketHeader ReadPacketHeader(byte[] packet)
    {
        if (packet.Length < 9) throw new InvalidDataException("UE packet is too short for its header");
        var reader = new BitReader(packet);
        int prefix = (int)reader.ReadBits(6);
        uint packed = reader.ReadUInt32();
        int historyWordCount = (int)(packed & 0xF) + 1;
        uint firstHistoryWord = reader.ReadUInt32();
        for (int i = 1; i < historyWordCount; i++) reader.ReadUInt32();
        return new PacketHeader(prefix, (int)((packed >> 18) & SequenceMask),
            (int)((packed >> 4) & SequenceMask), historyWordCount, firstHistoryWord);
    }

    /// <summary>Every history word of a packet: bit n of word w says whether packet Ack - (32w + n) was received.</summary>
    public static uint[] ReadHistory(byte[] packet)
    {
        var reader = new BitReader(packet) { Position = 6 };
        var words = new uint[(int)(reader.ReadUInt32() & 0xF) + 1];
        for (int i = 0; i < words.Length; i++) words[i] = reader.ReadUInt32();
        return words;
    }

    /// <summary>
    /// Returns a copy of a Mint-generated S2C UE5 packet (6-bit prefix + 32-bit Seq/Ack/1-word-history + 32-bit History)
    /// with a fresh PacketSequence, ClientAck, and ClientHistory stamped into bits 6..69 for reliable retransmission.
    /// </summary>
    public static byte[] RestampHeader(byte[] packet, int newServerSequence, int newClientAck, uint newClientHistory)
    {
        ArgumentNullException.ThrowIfNull(packet);
        if (packet.Length < 10) throw new InvalidDataException("UE packet is too short to restamp");
        byte[] copy = (byte[])packet.Clone();
        uint packed = ((uint)(newServerSequence & SequenceMask) << 18) |
                      ((uint)(newClientAck & SequenceMask) << 4);
        WriteBitsAt(copy, 6, packed, 32);
        WriteBitsAt(copy, 38, newClientHistory, 32);
        return copy;
    }

    static void WriteBitsAt(byte[] buffer, int bitOffset, uint value, int bitCount)
    {
        for (int i = 0; i < bitCount; i++)
        {
            int pos = bitOffset + i;
            int byteIdx = pos >> 3;
            int bitMask = 1 << (pos & 7);
            if (((value >> i) & 1u) != 0)
                buffer[byteIdx] |= (byte)bitMask;
            else
                buffer[byteIdx] &= (byte)~bitMask;
        }
    }

    public static int FirstReliableSequence(ReadOnlySpan<byte> connectionCookie)
    {
        if (connectionCookie.Length < 2) throw new InvalidDataException("stateless-connect cookie is too short");
        int initialSequence = BinaryPrimitives.ReadUInt16LittleEndian(connectionCookie) & SequenceMask;
        return (initialSequence + 1) & ReliableSequenceMask;
    }

    /// <summary>
    /// Builds a fresh NMT_Challenge in response to a client's first NMT_Hello packet.
    /// Packet sequence values are taken from that packet; the challenge text is newly generated.
    /// </summary>
    public static byte[] CreateChallenge(byte[] hello, byte[] connectionCookie)
    {
        if (hello.Length < 16) throw new InvalidDataException("normal UE packet is too short");
        if (connectionCookie.Length < 2) throw new InvalidDataException("stateless-connect cookie is too short");
        var header = ReadPacketHeader(hello);
        // The first 5 bits are the connection's cached travel-count/client-id prefix,
        // followed by bHandshake=false. Preserve it: it is connection state, not a
        // fixed packet marker (e.g. client id 4 yields 0x10, id 5 yields 0x14).
        int serverSeq = (header.Ack + 1) & SequenceMask;
        int serverAck = (header.Sequence - 1) & SequenceMask;
        int reliableSequence = FirstReliableSequence(connectionCookie);

        var w = new BitWriter();
        w.WriteUInt32(((uint)serverSeq << 18) | ((uint)serverAck << 4)); // one history word
        w.WriteUInt32(0); // no received-packet history yet
        w.WriteBit(true); // packet jitter info
        w.WriteSerializeInt(1023, 1024);
        w.WriteBit(true); // bHasServerFrameTime
        w.WriteByte(ChallengeFrameTime); // value observed in the official NMT_Challenge

        // The client already opened control channel 0 in NMT_Hello.
        w.WriteBit(false); // bOpen || bClose
        w.WriteBit(false); // replication paused
        w.WriteBit(true);  // reliable
        w.WritePackedUInt32(0); // ChIndex
        w.WriteBit(false); // package-map exports
        w.WriteBit(false); // must-be-mapped GUIDs
        w.WriteBit(false); // not a partial bunch
        w.WriteBits((uint)reliableSequence, 10); // first reliable sequence derived from the Ack cookie
        w.WriteBit(true); // hardcoded channel name
        w.WritePackedUInt32(255); // official Control channel wire name index

        string challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
        var message = new BitWriter();
        message.WriteByte(3); // NMT_Challenge
        message.WriteInt32(9); // FString byte count including NUL
        message.WriteBytes(Encoding.ASCII.GetBytes(challenge + "\0"));
        w.WriteSerializeInt(message.Position, 8192);
        w.WriteBitsFrom(message.ToRawBytes(), message.Position);

        w.WriteBit(true); // FlushNet terminator

        var packet = new BitWriter();
        packet.WriteBits((uint)header.ConnectionPrefix, 6); // echo cached travel-count/client-id; normal packet bit stays 0
        packet.WriteBitsFrom(w.ToRawBytes(), w.Position);
        packet.WriteBit(true); // handler outgoing terminator
        return packet.ToRawBytes();
    }

    /// <summary>Builds a PacketNotify ACK-only packet with a fresh sequence and delivery history.</summary>
    public static byte[] CreateAck(byte[] basisPacket, int serverSequence, int clientAck, uint clientHistory,
        byte? serverFrameTime = null, int jitterClockMs = 1023)
    {
        var header = ReadPacketHeader(basisPacket);
        var body = new BitWriter();
        body.WriteUInt32(((uint)(serverSequence & SequenceMask) << 18) |
                         ((uint)(clientAck & SequenceMask) << 4));
        body.WriteUInt32(clientHistory);
        body.WriteBit(serverFrameTime.HasValue);
        if (serverFrameTime.HasValue)
        {
            body.WriteSerializeInt(jitterClockMs & 0x3FF, 1024); // millisecond jitter clock, modulo 1024
            body.WriteBit(true);
            body.WriteByte(serverFrameTime.Value);
        }
        body.WriteBit(true); // FlushNet terminator

        var packet = new BitWriter();
        packet.WriteBits((uint)header.ConnectionPrefix, 6);
        packet.WriteBitsFrom(body.ToRawBytes(), body.Position);
        packet.WriteBit(true); // handler outgoing terminator
        return packet.ToRawBytes();
    }

    /// <summary>Builds a fresh NMT_Welcome after a client's Login bunch.</summary>
    public static byte[] CreateWelcome(byte[] login, byte[] connectionCookie)
    {
        if (login.Length < 20) throw new InvalidDataException("UE Login packet is too short");
        if (connectionCookie.Length < 2) throw new InvalidDataException("stateless-connect cookie is too short");
        var header = ReadPacketHeader(login);
        return CreateWelcome(login, connectionCookie, (header.Ack + 1) & SequenceMask,
            header.Sequence, 0, ChallengeFrameTime);
    }

    /// <summary>Builds Welcome from the connection's packet-notify state, not the client's possibly stale ACK.</summary>
    public static byte[] CreateWelcome(byte[] login, byte[] connectionCookie, int serverSequence,
        int clientAck, uint clientHistory, byte serverFrameTime, string mapPath = ActorSpawnPacket.WelcomeMapPath)
    {
        if (login.Length < 20) throw new InvalidDataException("UE Login packet is too short");
        if (connectionCookie.Length < 2) throw new InvalidDataException("stateless-connect cookie is too short");
        var header = ReadPacketHeader(login);
        int reliableSequence = (FirstReliableSequence(connectionCookie) + 1) & ReliableSequenceMask;

        var payload = new BitWriter();
        payload.WriteByte(1); // NMT_Welcome
        WriteFString(payload, mapPath);
        WriteFString(payload, "/Game/Blueprints/GameMode/BP_HTGameMode.BP_HTGameMode_C");
        // Preserve the trailing space: it is part of the official travel-options FString.
        WriteFString(payload, " -HybridMode=1 ");

        var body = new BitWriter();
        body.WriteUInt32(((uint)(serverSequence & SequenceMask) << 18) | ((uint)(clientAck & SequenceMask) << 4));
        body.WriteUInt32(clientHistory);
        body.WriteBit(true); // packet jitter info
        body.WriteSerializeInt(1023, 1024);
        body.WriteBit(true); // bHasServerFrameTime
        body.WriteByte(serverFrameTime);

        body.WriteBit(false); // bOpen || bClose; control channel already exists
        body.WriteBit(false); // replication paused
        body.WriteBit(true); // reliable
        body.WritePackedUInt32(0); // control channel
        body.WriteBit(false); // package-map exports
        body.WriteBit(false); // must-be-mapped GUIDs
        body.WriteBit(false); // not a partial bunch
        body.WriteBits((uint)reliableSequence, 10);
        body.WriteBit(true); // hardcoded channel name
        body.WritePackedUInt32(255); // Control channel wire name
        body.WriteSerializeInt(payload.Position, 8192);
        body.WriteBitsFrom(payload.ToRawBytes(), payload.Position);
        body.WriteBit(true); // FlushNet terminator

        var packet = new BitWriter();
        packet.WriteBits((uint)header.ConnectionPrefix, 6);
        packet.WriteBitsFrom(body.ToRawBytes(), body.Position);
        packet.WriteBit(true); // handler outgoing terminator
        return packet.ToRawBytes();
    }

    static void WriteFString(BitWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value + "\0");
        writer.WriteInt32(bytes.Length);
        writer.WriteBytes(bytes);
    }

    public static bool IsLogin(byte[] packet)
        => TryParseLogin(packet, out _);

    /// <summary>Reports only structural control-channel fields and the NMT id, never message contents.</summary>
    public static string DiagnoseControlPacket(byte[] packet)
    {
        try
        {
            var reader = new BitReader(packet);
            ulong prefix = reader.ReadBits(6);
            uint header = reader.ReadUInt32();
            int seq = (int)((header >> 18) & SequenceMask), ack = (int)((header >> 4) & SequenceMask);
            int historyWords = (int)(header & 0xF) + 1;
            reader.Position += historyWords * 32;
            bool hasPacketInfo = reader.ReadBit();
            bool hasFrameTime = false;
            if (hasPacketInfo)
            {
                reader.Position += 10;
                hasFrameTime = reader.ReadBit();
                // The NTE client profile marks frame time but omits the server-only byte.
            }
            bool openClose = reader.ReadBit();
            bool paused = reader.ReadBit();
            bool reliable = reader.ReadBit();
            uint channel = reader.ReadPackedUInt32();
            bool exports = reader.ReadBit(), mapped = reader.ReadBit(), partial = reader.ReadBit();
            if (reliable) reader.Position += 10;
            bool hardcoded = reader.ReadBit();
            uint name = hardcoded ? reader.ReadPackedUInt32() : 0;
            int payloadBits = (int)reader.ReadBits(13);
            if (channel != 0)
            {
                string extra = "";
                if (payloadBits > 2 && reader.BitsLeft >= payloadBits)
                {
                    bool hasRepLayout = reader.ReadBit();
                    bool isActorBlock = reader.ReadBit();
                    int blockBits = (int)reader.ReadPackedUInt32();
                    int previewBytes = Math.Min(8, (Math.Min(blockBits, reader.BitsLeft) + 7) / 8);
                    var preview = new byte[previewBytes];
                    for (int i = 0; i < previewBytes && reader.BitsLeft >= 8; i++)
                        preview[i] = reader.ReadByte();
                    extra = $" repLayout={hasRepLayout} isActor={isActorBlock} blockBits={blockBits} hex={Convert.ToHexString(preview).ToLowerInvariant()}";
                }
                return $"Actor channel={channel} prefix={prefix:x} seq={seq} ack={ack} reliable={reliable} openClose={openClose} exports={exports} mapped={mapped} partial={partial} name={(hardcoded ? name : 0)} payloadBits={payloadBits}{extra}";
            }
            if (payloadBits < 8 || reader.BitsLeft < payloadBits) return "control-truncated";
            byte nmt = reader.ReadByte();
            string type = nmt switch
            {
                0 => "NMT_Hello", 1 => "NMT_Welcome", 2 => "NMT_Upgrade", 3 => "NMT_Challenge",
                4 => "NMT_Netspeed", 5 => "NMT_Login", 6 => "NMT_Failure", 9 => "NMT_Join",
                10 => "NMT_JoinSplit", 12 => "NMT_Skip", 13 => "NMT_Abort", 15 => "NMT_PCSwap",
                23 => "NMT_CloseReason", _ => $"NMT_{nmt}"
            };
            return $"{type} prefix={prefix:x} seq={seq} ack={ack} channel={channel} reliable={reliable} openClose={openClose} paused={paused} exports={exports} mapped={mapped} partial={partial} name={(hardcoded ? name : 0)} payloadBits={payloadBits} frameFlag={hasFrameTime}";
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException)
        {
            return "not-control";
        }
    }

    public static string DiagnoseLogin(byte[] packet)
    {
        TryParseLogin(packet, out var result);
        return result;
    }

    static bool TryParseLogin(byte[] packet, out string result)
    {
        string stage = "start";
        try
        {
            var reader = new BitReader(packet);
            stage = $"prefix={reader.ReadBits(6):x}";
            uint header = reader.ReadUInt32();
            int seq = (int)((header >> 18) & SequenceMask), ack = (int)((header >> 4) & SequenceMask);
            int historyWords = (int)(header & 0xF) + 1;
            reader.Position += historyWords * 32;
            bool hasPacketInfo = reader.ReadBit();
            bool hasFrameTime = false;
            if (hasPacketInfo)
            {
                reader.Position += 10; // jitter clock
                hasFrameTime = reader.ReadBit();
                // NTE's client->server profile sets this marker but omits the server-only byte.
                // The 127-byte captured Login bunch begins immediately after this bit.
            }

            stage = $"seq={seq},ack={ack},history={historyWords},info={hasPacketInfo},frame={hasFrameTime}";
            bool openClose = reader.ReadBit();
            bool paused = reader.ReadBit();
            bool reliable = reader.ReadBit();
            stage += $",oc={openClose},pause={paused},rel={reliable}";
            if (openClose) { result = stage + ",open-close"; return false; }
            if (!reliable) { result = stage + ",unreliable"; return false; }
            uint channelIndex = reader.ReadPackedUInt32();
            if (channelIndex != 0) { result = stage + $",channel={channelIndex}"; return false; }
            if (reader.ReadBit() || reader.ReadBit() || reader.ReadBit()) { result = stage + ",exports-mapped-partial"; return false; }
            reader.Position += 10; // reliable sequence
            bool hardcoded = reader.ReadBit();
            uint name = hardcoded ? reader.ReadPackedUInt32() : 0;
            if (!hardcoded || name != 255) { result = stage + $",name={name},hardcoded={hardcoded}"; return false; }
            int payloadBits = (int)reader.ReadBits(13);
            if (payloadBits < 8) { result = stage + $",payload-bits={payloadBits}"; return false; }
            byte message = reader.ReadByte();
            result = stage + $",payload-bits={payloadBits},nmt={message}";
            return message == 5; // NMT_Login
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException)
        {
            result = stage + ",parse-error=" + ex.GetType().Name;
            return false;
        }
    }
}
