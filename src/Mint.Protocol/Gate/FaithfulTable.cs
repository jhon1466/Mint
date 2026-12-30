using System.Buffers.Binary;
using System.Text;

namespace Mint.Protocol.Gate;

/// <summary>
/// Emits a FlatBuffers table with an exact, caller-chosen physical field layout. The official NTE server
/// places fields in ascending field-id order within each size class, but Google.FlatBuffers reverses them;
/// the client's ServerVersionCmd/ClientTravelCmd parsers read fixed offsets, so Mint must match the official
/// layout byte for byte (field offsets and vtable). Values are Mint's own — only the layout is copied.
/// </summary>
public sealed class FaithfulTable(int tableSize)
{
    public abstract record Field(int Offset);
    public sealed record Inline(int Offset, byte[] Bytes) : Field(Offset);
    public sealed record Str(int Offset, string Value) : Field(Offset);
    public sealed record Vec(int Offset, byte[] Value) : Field(Offset);

    readonly List<Field> _fields = [];

    public FaithfulTable U32(int offset, uint v) { _fields.Add(new Inline(offset, BitConverter.GetBytes(v))); return this; }
    public FaithfulTable I64(int offset, long v) { _fields.Add(new Inline(offset, BitConverter.GetBytes(v))); return this; }
    public FaithfulTable U64(int offset, ulong v) { _fields.Add(new Inline(offset, BitConverter.GetBytes(v))); return this; }
    public FaithfulTable Byte(int offset, byte v) { _fields.Add(new Inline(offset, [v])); return this; }
    public FaithfulTable String(int offset, string v) { _fields.Add(new Str(offset, v)); return this; }
    public FaithfulTable Vector(int offset, byte[] v) { _fields.Add(new Vec(offset, v)); return this; }

    /// <summary>
    /// vtable slot → table offset (0 = absent). <paramref name="heapOrder"/> lists the field offsets of
    /// string/vector fields in the order the official server appends them to the heap (so Mint's bytes match
    /// the official structure); fields not listed keep field order.
    /// </summary>
    public byte[] Build(IReadOnlyList<int> slotOffsets, IReadOnlyList<int>? heapOrder = null)
    {
        if (heapOrder is not null)
            _fields.Sort((a, b) =>
            {
                int ia = heapOrder.ToList().IndexOf(a.Offset), ib = heapOrder.ToList().IndexOf(b.Offset);
                return (ia < 0 ? int.MaxValue : ia).CompareTo(ib < 0 ? int.MaxValue : ib);
            });
        int vtableSize = 4 + slotOffsets.Count * 2;
        // The payload begins on an 8-byte boundary. The official layout aligns the table by putting
        // any padding between the root uoffset and the vtable, so the vtable ends exactly at tableStart.
        // Do not put this padding after the vtable: the client reads these messages at fixed offsets.
        int tableStart = (4 + vtableSize + 7) & ~7;   // [root uoffset][pad][vtable][table][heap]
        int vtableStart = tableStart - vtableSize;
        int heapStart = tableStart + tableSize;

        var heap = new List<byte>();
        var strPos = new Dictionary<int, int>();  // field offset -> absolute position in buffer
        foreach (var f in _fields)
        {
            void Align() { while ((heapStart + heap.Count) % 4 != 0) heap.Add(0); }
            if (f is Str s)
            {
                Align();
                strPos[s.Offset] = heapStart + heap.Count;
                var b = Encoding.UTF8.GetBytes(s.Value);
                heap.AddRange(BitConverter.GetBytes((uint)b.Length));
                heap.AddRange(b);
                heap.Add(0);                       // FlatBuffers strings are null-terminated
            }
            else if (f is Vec v)
            {
                Align();
                strPos[v.Offset] = heapStart + heap.Count;
                heap.AddRange(BitConverter.GetBytes((uint)v.Value.Length));
                heap.AddRange(v.Value);
                // In the official FlatBuffers output, an empty vector reserves an additional aligned
                // 4-byte word before the next heap object. Preserve that physical layout as well.
                if (v.Value.Length == 0) heap.AddRange(new byte[4]);
            }
        }

        var buf = new byte[heapStart + heap.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)tableStart);          // root uoffset
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(vtableStart), (ushort)vtableSize);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(vtableStart + 2), (ushort)tableSize);
        for (int i = 0; i < slotOffsets.Count; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(vtableStart + 4 + i * 2), (ushort)slotOffsets[i]);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(tableStart), tableStart - vtableStart); // table -> vtable

        foreach (var f in _fields)
        {
            int at = tableStart + f.Offset;
            if (f is Inline inl) inl.Bytes.CopyTo(buf, at);
            else BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at), (uint)(strPos[f.Offset] - at)); // uoffset
        }
        heap.CopyTo(buf, heapStart);
        return buf;
    }
}
