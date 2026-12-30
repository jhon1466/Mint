using System.Text;

namespace Mint.Protocol.Gate;

/// <summary>Column/value types of NTE's record serialization (docs/protocol.md § 0x671).</summary>
public enum RecordType : byte
{
    Int32 = 2,
    Int64 = 3,
    /// <summary>8 raw bytes (meaning not decoded yet).</summary>
    Raw8 = 4,
    Float = 5,
    Double = 6,
    AnsiString = 7,
    WideString = 8,
}

/// <summary>A value in a property or table cell.</summary>
public readonly record struct RecordValue(RecordType Type, long Int = 0, string? Text = null, double Real = 0)
{
    public static implicit operator RecordValue(int v) => new(RecordType.Int32, v);
    public static RecordValue Long(long v) => new(RecordType.Int64, v);
    public static RecordValue Single(float v) => new(RecordType.Float, Real: v);
    public static RecordValue Dbl(double v) => new(RecordType.Double, Real: v);
    public static RecordValue Wide(string s) => new(RecordType.WideString, Text: s);
    public static RecordValue Ansi(string s) => new(RecordType.AnsiString, Text: s);
}

public sealed record RecordTable(string Name, int MaxRows, RecordType[] Columns, List<RecordValue[]> Rows);

/// <summary>
/// Writer for the records stream carried by 0x671:
/// u32 propertyCount, properties (name, u32 type, value, u8 flag), u32 tableCount,
/// tables (name, u32 maxRows, u32 rowCount, u32 columnCount, u8 flag, column types, rows of values).
/// </summary>
public sealed class RecordStream
{
    readonly List<(string Name, RecordValue Value)> _properties = [];
    readonly List<RecordTable> _tables = [];

    public RecordStream Property(string name, RecordValue value) { _properties.Add((name, value)); return this; }
    public RecordStream Table(RecordTable table) { _tables.Add(table); return this; }

    public byte[] ToArray()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(_properties.Count);
        foreach (var (name, value) in _properties)
        {
            WriteAnsi(w, name);
            w.Write((int)value.Type);
            WriteValue(w, value);
            w.Write((byte)0);
        }
        w.Write(_tables.Count);
        foreach (var t in _tables)
        {
            WriteAnsi(w, t.Name);
            w.Write(t.MaxRows);
            w.Write(t.Rows.Count);
            w.Write(t.Columns.Length);
            w.Write((byte)0);
            foreach (var c in t.Columns) w.Write((byte)c);
            foreach (var row in t.Rows)
                foreach (var cell in row) WriteValue(w, cell);
        }
        return ms.ToArray();
    }

    static void WriteValue(BinaryWriter w, RecordValue v)
    {
        switch (v.Type)
        {
            case RecordType.Int32: w.Write((int)v.Int); break;
            case RecordType.Int64: w.Write(v.Int); break;
            case RecordType.Raw8: w.Write(v.Int); break;
            case RecordType.Float: w.Write((float)v.Real); break;
            case RecordType.Double: w.Write(v.Real); break;
            case RecordType.AnsiString: WriteAnsi(w, v.Text ?? ""); break;
            case RecordType.WideString:
                var bytes = Encoding.Unicode.GetBytes((v.Text ?? "") + "\0");
                w.Write(bytes.Length);
                w.Write(bytes);
                break;
            default: throw new NotSupportedException($"record type {v.Type}");
        }
    }

    /// <summary>ASCII string: u32 length including the terminating zero, bytes, zero.</summary>
    static void WriteAnsi(BinaryWriter w, string s)
    {
        var bytes = Encoding.ASCII.GetBytes(s);
        w.Write(bytes.Length + 1);
        w.Write(bytes);
        w.Write((byte)0);
    }
}
