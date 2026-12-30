using System.Buffers.Binary;

namespace Mint.Protocol.Gate;

/// <summary>
/// Outer FlatBuffers table of every gate message (docs/protocol.md):
/// slot 0 = u32 message id, slot 1 = optional u32, slot 2 = u32 payload size followed inline by the payload
/// (itself a FlatBuffer). The official server aligns the payload to 8 bytes (offset 0x20).
/// </summary>
public readonly record struct GateEnvelope(uint MessageId, uint? Extra, byte[] Payload)
{
    public static GateEnvelope Parse(byte[] message)
    {
        var root = new FbTable(message, (int)BinaryPrimitives.ReadUInt32LittleEndian(message));
        uint id = root.GetUInt32(0);
        uint? extra = root.Has(1) ? root.GetUInt32(1) : null;
        int sizePos = root.FieldPosition(2);
        if (sizePos < 0) return new GateEnvelope(id, extra, []);
        int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(sizePos));
        return new GateEnvelope(id, extra, message.AsSpan(sizePos + 4, size).ToArray());
    }

    public byte[] Serialize()
    {
        // Layouts copied byte for byte from the official server:
        //  no extra:   14000000 00000000 0000 | vtable 0a00 0c00 0400 0000 0800 | table 0a000000 <id> <size> | payload
        //  with extra: 10000000 0000          | vtable 0a00 1000 0400 0800 0c00 | table 0a000000 <id> <extra> <size> | payload
        var buf = new byte[0x20 + Payload.Length];
        var s = buf.AsSpan();
        if (Extra is null)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s, 0x14);
            WriteVTable(s[0x0A..], 0x0C, 4, 0, 8);
            BinaryPrimitives.WriteInt32LittleEndian(s[0x14..], 0x0A);
            BinaryPrimitives.WriteUInt32LittleEndian(s[0x18..], MessageId);
            BinaryPrimitives.WriteUInt32LittleEndian(s[0x1C..], (uint)Payload.Length);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s, 0x10);
            WriteVTable(s[0x06..], 0x10, 4, 8, 12);
            BinaryPrimitives.WriteInt32LittleEndian(s[0x10..], 0x0A);
            BinaryPrimitives.WriteUInt32LittleEndian(s[0x14..], MessageId);
            BinaryPrimitives.WriteUInt32LittleEndian(s[0x18..], Extra.Value);
            BinaryPrimitives.WriteUInt32LittleEndian(s[0x1C..], (uint)Payload.Length);
        }
        Payload.CopyTo(s[0x20..]);
        return buf;
    }

    static void WriteVTable(Span<byte> s, ushort tableSize, ushort f0, ushort f1, ushort f2)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(s, 0x0A);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..], tableSize);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..], f0);
        BinaryPrimitives.WriteUInt16LittleEndian(s[6..], f1);
        BinaryPrimitives.WriteUInt16LittleEndian(s[8..], f2);
    }
}
