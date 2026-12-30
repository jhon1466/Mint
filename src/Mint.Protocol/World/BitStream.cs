namespace Mint.Protocol.World;

/// <summary>Unreal-style bit reader: bits are consumed least-significant first within each byte.</summary>
public sealed class BitReader(byte[] data, int bitLength)
{
    public BitReader(byte[] data) : this(data, data.Length * 8) { }

    public int Position { get; set; }
    public int BitsLeft => bitLength - Position;

    public bool ReadBit()
    {
        if (Position >= bitLength) throw new EndOfStreamException();
        bool b = ((data[Position >> 3] >> (Position & 7)) & 1) != 0;
        Position++;
        return b;
    }

    public ulong ReadBits(int count)
    {
        ulong v = 0;
        for (int i = 0; i < count; i++) if (ReadBit()) v |= 1UL << i;
        return v;
    }

    public byte ReadByte() => (byte)ReadBits(8);
    public ushort ReadUInt16() => (ushort)ReadBits(16);
    public uint ReadUInt32() => (uint)ReadBits(32);
    public uint ReadPackedUInt32()
    {
        uint value = 0;
        int shift = 0;
        while (shift < 35)
        {
            byte part = ReadByte();
            value |= (uint)(part >> 1) << shift;
            if ((part & 1) == 0) return value;
            shift += 7;
        }
        throw new InvalidDataException("packed uint32 is too long");
    }
    public ulong ReadPackedUInt64()
    {
        ulong value = 0;
        int shift = 0;
        while (shift < 70)
        {
            byte part = ReadByte();
            value |= (ulong)(part >> 1) << shift;
            if ((part & 1) == 0) return value;
            shift += 7;
        }
        throw new InvalidDataException("packed uint64 is too long");
    }
    public int ReadInt32() => unchecked((int)ReadUInt32());
    public double ReadDouble() => BitConverter.Int64BitsToDouble((long)ReadBits(64));

    public byte[] ReadBytes(int count)
    {
        var b = new byte[count];
        for (int i = 0; i < count; i++) b[i] = ReadByte();
        return b;
    }

    /// <summary>Bit length of a UE packet: everything before the last set bit (the termination bit).</summary>
    public static int PayloadBits(byte[] packet)
    {
        byte last = packet[^1];
        if (last == 0) throw new InvalidDataException("missing termination bit");
        int top = 7;
        while ((last & (1 << top)) == 0) top--;
        return (packet.Length - 1) * 8 + top;
    }
}

/// <summary>Unreal-style bit writer (least-significant bit first).</summary>
public sealed class BitWriter
{
    readonly List<byte> _bytes = [];
    public int Position { get; private set; }

    public void WriteBit(bool b)
    {
        if ((Position & 7) == 0) _bytes.Add(0);
        if (b) _bytes[^1] |= (byte)(1 << (Position & 7));
        Position++;
    }

    public void WriteBits(ulong value, int count)
    {
        for (int i = 0; i < count; i++) WriteBit(((value >> i) & 1) != 0);
    }

    public void WriteByte(byte v) => WriteBits(v, 8);
    public void WriteUInt16(ushort v) => WriteBits(v, 16);
    public void WriteUInt32(uint v) => WriteBits(v, 32);
    public void WriteUInt64(ulong v) => WriteBits(v, 64);
    public void WriteInt32(int v) => WriteUInt32(unchecked((uint)v));
    public void WriteDouble(double v) => WriteBits((ulong)BitConverter.DoubleToInt64Bits(v), 64);
    public void WriteBytes(ReadOnlySpan<byte> b) { foreach (var x in b) WriteByte(x); }

    public void WriteSerializeInt(int value, int valueMax)
    {
        if (valueMax < 2) throw new ArgumentOutOfRangeException(nameof(valueMax));
        value = Math.Clamp(value, 0, valueMax - 1);
        int mask = 1;
        while (mask != 0 && mask < valueMax)
        {
            WriteBit((value & mask) != 0);
            mask <<= 1;
        }
    }

    public void WritePackedUInt32(uint value, int minBytes = 1)
    {
        var words = new List<byte>();
        do
        {
            uint chunk = value & 0x7F;
            value >>= 7;
            words.Add((byte)((chunk << 1) | (value != 0 ? 1u : 0u)));
        } while (value != 0);

        while (words.Count < minBytes)
        {
            words[^1] |= 1;
            words.Add(0);
        }
        foreach (byte word in words) WriteByte(word);
    }

    public void WritePackedUInt64(ulong value)
    {
        do
        {
            byte chunk = (byte)(value & 0x7F);
            value >>= 7;
            WriteByte((byte)((chunk << 1) | (value != 0 ? 1 : 0)));
        } while (value != 0);
    }

    public void WriteBitsFrom(byte[] source, int bitCount)
    {
        for (int i = 0; i < bitCount; i++) WriteBit(((source[i >> 3] >> (i & 7)) & 1) != 0);
    }

    public byte[] ToRawBytes() => _bytes.ToArray();

    /// <summary>Appends the UE termination bit and returns the packet bytes.</summary>
    public byte[] ToPacket()
    {
        WriteBit(true);
        return _bytes.ToArray();
    }
}
