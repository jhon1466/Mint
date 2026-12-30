using System.Buffers.Binary;
using System.Text;

namespace Mint.Protocol.Gate;

/// <summary>Schemaless FlatBuffers table reader addressed by vtable slot (we have no .fbs schemas).</summary>
public readonly struct FbTable(byte[] buffer, int position)
{
    public byte[] Buffer { get; } = buffer;
    public int Position { get; } = position;

    public static FbTable Root(byte[] buffer) => new(buffer, (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer));

    int VTable => Position - BinaryPrimitives.ReadInt32LittleEndian(Buffer.AsSpan(Position));
    public int SlotCount => (BinaryPrimitives.ReadUInt16LittleEndian(Buffer.AsSpan(VTable)) - 4) / 2;

    /// <summary>Absolute position of a field, or -1 when absent.</summary>
    public int FieldPosition(int slot)
    {
        if (slot >= SlotCount) return -1;
        int off = BinaryPrimitives.ReadUInt16LittleEndian(Buffer.AsSpan(VTable + 4 + slot * 2));
        return off == 0 ? -1 : Position + off;
    }

    public bool Has(int slot) => FieldPosition(slot) >= 0;
    public byte GetByte(int slot, byte def = 0) => FieldPosition(slot) is var p and >= 0 ? Buffer[p] : def;
    public uint GetUInt32(int slot, uint def = 0) => FieldPosition(slot) is var p and >= 0 ? BinaryPrimitives.ReadUInt32LittleEndian(Buffer.AsSpan(p)) : def;
    public ulong GetUInt64(int slot, ulong def = 0) => FieldPosition(slot) is var p and >= 0 ? BinaryPrimitives.ReadUInt64LittleEndian(Buffer.AsSpan(p)) : def;
    public long GetInt64(int slot, long def = 0) => (long)GetUInt64(slot, (ulong)def);

    public string? GetString(int slot)
    {
        var bytes = GetVector(slot);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    public byte[]? GetVector(int slot)
    {
        int p = FieldPosition(slot);
        if (p < 0) return null;
        int target = p + (int)BinaryPrimitives.ReadUInt32LittleEndian(Buffer.AsSpan(p));
        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(Buffer.AsSpan(target));
        return Buffer.AsSpan(target + 4, len).ToArray();
    }
}
