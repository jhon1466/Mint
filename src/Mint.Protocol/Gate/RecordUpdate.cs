using Google.FlatBuffers;

namespace Mint.Protocol.Gate;

/// <summary>
/// Live changes of a record table (F-161). 0x669 { u64 entity, name, u32 row, u32 column, value } changes one cell and
/// 0x666 { u64 entity, name, u32 row, [value] } adds a row; 0x66A, with the same fields, replaces one (achievements). A value is { u8 type, table { value } }.
/// </summary>
public static class RecordUpdate
{
    public const uint AddRow = 0x666, SetCell = 0x669, SetRow = 0x66A, DeleteRow = 0x667, SetProperty = 0x661;

    /// <summary>0x667 { u64 entity, name, u32 row }: the rows after it move up (110 official deletions).</summary>
    public static byte[] Delete(ulong entity, string table, int row)
    {
        var b = new FlatBufferBuilder(128);
        var name = b.CreateString(table);
        b.StartTable(3);
        b.AddUlong(0, entity, 0);
        b.AddOffset(1, name.Value, 0);
        b.AddUint(2, (uint)row, 0);
        b.Finish(b.EndTable());
        return b.SizedByteArray();
    }

    public static byte[] Cell(ulong entity, string table, int row, int column, RecordValue value)
    {
        var b = new FlatBufferBuilder(128);
        var v = Value(b, value);
        var name = b.CreateString(table);
        b.StartTable(5);
        b.AddUlong(0, entity, 0);
        b.AddOffset(1, name.Value, 0);
        b.AddUint(2, (uint)row, 0);
        b.AddUint(3, (uint)column, 0);
        b.AddOffset(4, v, 0);
        b.Finish(b.EndTable());
        return b.SizedByteArray();
    }

    public static byte[] Row(ulong entity, string table, int row, IReadOnlyList<RecordValue> cells)
    {
        var b = new FlatBufferBuilder(256);
        var offsets = cells.Select(c => Value(b, c)).ToArray();
        b.StartVector(4, offsets.Length, 4);
        for (int i = offsets.Length - 1; i >= 0; i--) b.AddOffset(offsets[i]);
        var values = b.EndVector();
        var name = b.CreateString(table);
        b.StartTable(4);
        b.AddUlong(0, entity, 0);
        b.AddOffset(1, name.Value, 0);
        b.AddUint(2, (uint)row, 0);
        b.AddOffset(3, values.Value, 0);
        b.Finish(b.EndTable());
        return b.SizedByteArray();
    }

    /// <summary>0x661 { u64 entity, u8 type, name, value }: a property of the player such as the experience of the store manager (capture 27/12).</summary>
    public static byte[] Property(ulong entity, string property, RecordValue value)
    {
        var b = new FlatBufferBuilder(128);
        var v = Value(b, value);
        var name = b.CreateString(property);
        b.StartTable(4);
        b.AddUlong(0, entity, 0);
        b.AddOffset(3, v, 0);
        b.AddOffset(2, name.Value, 0);
        b.AddByte(1, (byte)value.Type, 0);
        b.Finish(b.EndTable());
        return b.SizedByteArray();
    }

    // Types on this message: 8 = float, 1 = int32, 3 = int64, 4 = raw 8 bytes, 6 = text of 8-bit characters, 7 = wide string (u16 units, with its final zero).
    static int Value(FlatBufferBuilder b, RecordValue v)
    {
        byte type;
        int inner;
        switch (v.Type)
        {
            case RecordType.Int32:
                b.StartTable(1); b.AddInt(0, (int)v.Int, 0); inner = b.EndTable(); type = 1; break;
            case RecordType.Int64 or RecordType.Raw8:
                b.StartTable(1); b.AddLong(0, v.Int, 0); inner = b.EndTable(); type = v.Type == RecordType.Raw8 ? (byte)4 : (byte)3; break;
            case RecordType.Float:
                b.StartTable(1); b.AddFloat(0, (float)v.Real, 0); inner = b.EndTable(); type = 8; break;
            case RecordType.AnsiString:
                int ansi = b.CreateString(v.Text ?? "").Value;
                b.StartTable(1); b.AddOffset(0, ansi, 0); inner = b.EndTable(); type = 6; break;
            case RecordType.WideString:
                string text = (v.Text ?? "") + "\0";
                b.StartVector(2, text.Length, 2);
                for (int i = text.Length - 1; i >= 0; i--) b.AddUshort(text[i]);
                int units = b.EndVector().Value;
                b.StartTable(1); b.AddOffset(0, units, 0); inner = b.EndTable(); type = 7; break;
            default: throw new NotSupportedException($"live record type {v.Type}");
        }
        b.StartTable(2);
        b.AddByte(0, type, 0);
        b.AddOffset(1, inner, 0);
        return b.EndTable();
    }

    /// <summary>Reads both messages back (tests and comparison with a capture).</summary>
    public static (string Table, int Row, int Column, List<RecordValue> Values) Parse(uint messageId, byte[] payload)
    {
        var bb = new ByteBuffer(payload);
        var t = new Table(bb.GetInt(0), bb);
        int Slot(Table x, int i) { int o = x.__offset(4 + 2 * i); return o == 0 ? 0 : o + x.bb_pos; }
        RecordValue Read(int position)
        {
            var v = new Table(position, bb);
            byte type = bb.Get(Slot(v, 0));
            var inner = new Table(v.__indirect(Slot(v, 1)), bb);
            int at = Slot(inner, 0);
            if (type == 1) return new(RecordType.Int32, at == 0 ? 0 : bb.GetInt(at));
            if (type is 3 or 4) return new(type == 4 ? RecordType.Raw8 : RecordType.Int64, at == 0 ? 0 : bb.GetLong(at));
            if (type == 8) return RecordValue.Single(at == 0 ? 0 : bb.GetFloat(at));
            if (type == 6) return RecordValue.Ansi(at == 0 ? "" : inner.__string(at));
            if (type != 7) throw new NotSupportedException($"live record type {type}");
            int vector = at + bb.GetInt(at), length = bb.GetInt(vector);
            return RecordValue.Wide(new string(Enumerable.Range(0, length - 1).Select(i => (char)bb.GetUshort(vector + 4 + 2 * i)).ToArray()));
        }
        if (messageId == SetProperty) return (t.__string(Slot(t, 2)), -1, -1, [Read(t.__indirect(Slot(t, 3)))]);
        int name = Slot(t, 1), row = Slot(t, 2);
        string table = t.__string(name);
        int index = row == 0 ? 0 : bb.GetInt(row);
        if (messageId == SetCell)
        {
            int column = Slot(t, 3);
            return (table, index, column == 0 ? 0 : bb.GetInt(column), [Read(t.__indirect(Slot(t, 4)))]);
        }
        if (messageId == DeleteRow) return (table, index, -1, []);
        int cells = Slot(t, 3);
        int start = cells + bb.GetInt(cells);
        return (table, index, -1, Enumerable.Range(0, bb.GetInt(start)).Select(i => Read(t.__indirect(start + 4 + 4 * i))).ToList());
    }
}
