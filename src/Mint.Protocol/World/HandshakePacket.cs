using System.Security.Cryptography;

namespace Mint.Protocol.World;

public enum HandshakeType : byte { Initial = 0, Challenge = 1, Response = 2, Ack = 3 }

/// <summary>
/// NTE's UE5.6 stateless-connect handshake packet, layout decoded from the capture (docs/protocol.md):
/// magic(5-bit connection marker) bHandshake(1) bRestart(1) minVer(u8) curVer(u8) type(u8) count(u8) sideId(u32)
/// flags(u16) secretId(1) timestamp(double) cookie(20 bytes) random padding (termination bit is not present in all observed StatelessConnect packets).
/// </summary>
public sealed record HandshakePacket(HandshakeType Type, byte Count, uint SideId, ushort Flags, bool SecretId, double Timestamp, byte[] Cookie,
    bool Restart = false, byte MinVersion = 3, byte CurVersion = 4, uint MagicValue = 0x10)
{
    public const int MagicBits = 5;
    public const int CookieLength = 20;

    /// <summary>True when the packet carries the handshake flag right after the magic prefix.</summary>
    public static bool IsHandshake(byte[] packet)
    {
        if (packet.Length < 48) return false;
        try
        {
            var r = new BitReader(packet);
            r.ReadBits(MagicBits); // connection marker is selected by the client, not a fixed constant
            if (!r.ReadBit()) return false;
            r.ReadBit(); // restart
            byte min = r.ReadByte(), cur = r.ReadByte();
            byte type = r.ReadByte();
            r.ReadByte(); // count
            uint side = r.ReadUInt32();
            ushort flags = r.ReadUInt16(); // flags
            return min > 0 && min <= cur && cur <= 16 && type <= (byte)HandshakeType.Ack &&
                   side != 0 && flags == 0;
        }
        catch (EndOfStreamException) { return false; }
    }

    public static HandshakePacket Parse(byte[] packet)
    {
        // StatelessConnect pads the remainder of the final byte with arbitrary bits; unlike normal
        // UE packets it has no conventional high-bit termination marker.
        var r = new BitReader(packet);
        uint magic = (uint)r.ReadBits(MagicBits);
        if (!r.ReadBit()) throw new InvalidDataException("not a handshake packet");
        bool restart = r.ReadBit();
        byte min = r.ReadByte(), cur = r.ReadByte();
        var type = (HandshakeType)r.ReadByte();
        byte count = r.ReadByte();
        uint side = r.ReadUInt32();
        ushort flags = r.ReadUInt16();
        bool secret = r.ReadBit();
        double ts = r.ReadDouble();
        return new HandshakePacket(type, count, side, flags, secret, ts, r.ReadBytes(CookieLength), restart, min, cur, magic);
    }

    /// <summary>Serializes with random padding so the packet has the same size as the official ones.</summary>
    public byte[] Serialize(int totalBytes)
    {
        var w = new BitWriter();
        w.WriteBits(MagicValue, MagicBits);
        w.WriteBit(true);
        w.WriteBit(Restart);
        w.WriteByte(MinVersion);
        w.WriteByte(CurVersion);
        w.WriteByte((byte)Type);
        w.WriteByte(Count);
        w.WriteUInt32(SideId);
        w.WriteUInt16(Flags);
        w.WriteBit(SecretId);
        w.WriteDouble(Timestamp);
        w.WriteBytes(Cookie);
        int padBytes = Math.Max(0, totalBytes - 1 - (w.Position + 7) / 8);
        w.WriteBytes(RandomNumberGenerator.GetBytes(padBytes));
        return w.ToPacket();
    }
}
