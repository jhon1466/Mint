using System.Text;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>
/// Arguments of a client RPC. Every parameter except bool is preceded by a bit that says whether it differs
/// from its default; bools are a single raw bit (F-157, checked against the 27/12 capture).
/// </summary>
internal sealed class RpcReader(BitReader reader, int bits)
{
    readonly int _end = reader.Position + bits;

    public bool AtEnd => reader.Position == _end;
    public bool Bool() => Bits(1).ReadBit();
    public int Int32() => Present() ? Bits(32).ReadInt32() : 0;
    public long Int64() => Present() ? unchecked((long)Bits(64).ReadBits(64)) : 0;
    public string Name() => Present() ? RawName() : "None";
    /// <summary>An enum travels in the bits that its MAX needs, MAX itself included: with MAX = 4 they are 3 (RVA 0x18CBA00 and 0x1800E90).</summary>
    public int Enum(int bits) => Present() ? (int)Bits(bits).ReadBits(bits) : 0;
    public (uint Solt, uint Serial) ItemId() => Present() ? (Bits(64).ReadUInt32(), reader.ReadUInt32()) : default;
    /// <summary>
    /// Name of a placed actor. The client writes objects that the server has not named as a path: NetGUID 1, flags,
    /// the outer object, the name and a checksum. Others are a bare NetGUID ("#n").
    /// </summary>
    public string Actor()
    {
        _path.Clear();
        Target = null;
        if (!Present()) return "None";
        string name = Object(0);
        if (name == "None") return name;
        ulong guid = name[0] == '#' ? ulong.Parse(name.AsSpan(1)) : 0;
        Target = new ActorRef(guid, [.. _path]);
        return guid != 0 && NameOf?.Invoke(guid) is { } known ? known : name;
    }
    readonly List<(string Name, uint Checksum)> _path = [];
    /// <summary>The actor of the last <see cref="Actor"/>, to answer about it.</summary>
    public ActorRef? Target { get; private set; }
    /// <summary>Name of an actor to which the session gave a NetGUID.</summary>
    public Func<ulong, string?>? NameOf { get; init; }

    string Object(int depth)
    {
        if (depth > 8) throw new InvalidDataException("Object path is too deep.");
        ulong guid = 0;
        for (int shift = 0; ; shift += 7)
        {
            if (shift > 63) throw new InvalidDataException("NetGUID is too long.");
            uint next = (uint)Bits(8).ReadBits(8);
            guid |= (ulong)(next >> 1) << shift;
            if ((next & 1) == 0) break;
        }
        if (guid == 0) return "None";
        if (guid != 1) return $"#{guid}";
        uint flags = (uint)Bits(8).ReadBits(8);
        if ((flags & 1) == 0) return "#1";
        Object(depth + 1);
        int length = Bits(32).ReadInt32();
        if (length is <= 0 or > 512) throw new InvalidDataException($"Object name length {length}.");
        string name = Encoding.UTF8.GetString(Bits(length * 8).ReadBytes(length), 0, length - 1);
        _path.Add((name, (flags & 4) != 0 ? Bits(32).ReadUInt32() : 0));
        return name;
    }

    /// <summary>FString: UTF-8, or UTF-16 if its length is negative.</summary>
    public string Text(int most = 256)
    {
        if (!Present()) return "";
        int length = Bits(32).ReadInt32();
        if (length is 0) return "";
        if (length < -most || length > most) throw new InvalidDataException($"Text length {length}.");
        return length > 0 ? Encoding.UTF8.GetString(Bits(length * 8).ReadBytes(length), 0, length - 1)
            : Encoding.Unicode.GetString(Bits(-length * 16).ReadBytes(-length * 2), 0, (-length - 1) * 2);
    }

    public List<(uint Solt, uint Serial)> ItemIds()
    {
        var list = new List<(uint, uint)>();
        for (int count = Count(1000); count > 0; count--) list.Add((Bits(64).ReadUInt32(), reader.ReadUInt32()));
        return list;
    }

    /// <summary>TArray of {item id, amount}: int64 for characters, int32 for Forks and modules.</summary>
    public List<((uint Solt, uint Serial) Id, long Amount)> Materials(bool wide)
    {
        if (!Present()) return [];
        int count = Bits(16).ReadUInt16();
        var list = new List<((uint, uint), long)>();
        for (int i = 0; i < count; i++)
            list.Add(((Bits(wide ? 128 : 96).ReadUInt32(), reader.ReadUInt32()), wide ? unchecked((long)reader.ReadBits(64)) : reader.ReadInt32()));
        return list;
    }

    /// <summary>Type of an FHottaRpcMessage with one parameter: [count u16][name bit, tag, type name][size, bytes][i32 0][type i32].</summary>
    /// <summary>FHottaRpcMessage: type and values. The name of a struct or array type is kept in the value.</summary>
    public (int Type, List<Wrapper> Values) HottaMessage()
    {
        var values = new List<Wrapper>();
        if (Present())
        {
            int count = Bits(16).ReadUInt16();
            if (count > 64) throw new InvalidDataException($"{count} values.");
            for (int i = 0; i < count; i++)
            {
                byte type = Bits(8).ReadByte();
                string? name = type is 36 or 38 ? RawName() : null;
                int size = Bits(32).ReadInt32();
                if (size is < 0 or > 65536) throw new InvalidDataException($"Value size {size}.");
                values.Add(new Wrapper(type, Bits(size * 8).ReadBytes(size), name));
            }
            Bits(32).ReadInt32();
        }
        return (Bits(32).ReadInt32(), values);
    }

    public int HottaMessageType()
    {
        if (!Present() || Bits(16).ReadUInt16() != 1) return 0;
        Bits(9).ReadBits(9);
        int length = Bits(32).ReadInt32();
        if (length is <= 0 or > 256) throw new InvalidDataException($"Type name length {length}.");
        Bits(length * 8 + 32).ReadBytes(length);
        reader.ReadInt32();
        int size = Bits(32).ReadInt32();
        if (size is < 0 or > 4096) throw new InvalidDataException($"Parameter size {size}.");
        Bits(size * 8 + 64).ReadBytes(size);
        reader.ReadInt32();
        return reader.ReadInt32();
    }

    /// <summary>FHottaRpcMessage whose parameters are all int32: [count u16]{6, size 4, value}[i32 0][type i32].</summary>
    public List<int> HottaInts(out int type)
    {
        type = 0;
        if (!Present()) return [];
        int count = Bits(16).ReadUInt16();
        if (count > 16) throw new InvalidDataException($"{count} parameters.");
        var values = new List<int>();
        for (int i = 0; i < count; i++)
        {
            if (Bits(72).ReadByte() != 6 || reader.ReadInt32() != 4) throw new InvalidDataException("The parameters are not all int32.");
            values.Add(reader.ReadInt32());
        }
        Bits(64).ReadInt32();
        type = reader.ReadInt32();
        return values;
    }

    /// <summary>FHottaRpcMessage with one text: [1][14 = FString or 15 = FName, size, length, text][i32 0][type i32].</summary>
    public string HottaText(out int type, byte kind = 14)
    {
        type = 0;
        if (!Present()) return "";
        int count = Bits(16).ReadUInt16();
        if (count == 0)
        {
            Bits(64).ReadInt32();
            type = reader.ReadInt32();
            return "";
        }
        if (count != 1 || Bits(72).ReadByte() != kind) throw new InvalidDataException("The parameter is not one text.");
        int size = reader.ReadInt32(), length = Bits(32).ReadInt32();
        if (length is <= 0 or > 256 || size != length + 4) throw new InvalidDataException($"Text length {length} of {size}.");
        string text = Encoding.UTF8.GetString(Bits(length * 8).ReadBytes(length), 0, length - 1);
        Bits(64).ReadInt32();
        type = reader.ReadInt32();
        return text;
    }

    /// <summary>FHottaRpcMessage whose parameters are all FName: [count u16]{15, size, length, text}[i32 0][type i32].</summary>
    public List<string> HottaNames(out int type)
    {
        type = 0;
        if (!Present()) return [];
        int count = Bits(16).ReadUInt16();
        if (count > 16) throw new InvalidDataException($"{count} parameters.");
        var values = new List<string>();
        for (int i = 0; i < count; i++)
        {
            if (Bits(72).ReadByte() != 15) throw new InvalidDataException("The parameters are not all names.");
            int size = reader.ReadInt32(), length = Bits(32).ReadInt32();
            if (length is <= 0 or > 256 || size != length + 4) throw new InvalidDataException($"Name length {length} of {size}.");
            values.Add(Encoding.UTF8.GetString(Bits(length * 8).ReadBytes(length), 0, length - 1));
        }
        Bits(64).ReadInt32();
        type = reader.ReadInt32();
        return values;
    }

    /// <summary>FVarList: [count u32]{type u8, value}. Types: 1 bool as int32, 4 int32, 5 int64, 12 FString (F-231).</summary>
    public List<object> VarList()
    {
        var values = new List<object>();
        if (!Present()) return values;
        uint count = Bits(32).ReadUInt32();
        if (count > 256) throw new InvalidDataException($"{count} values.");
        for (uint i = 0; i < count; i++)
        {
            byte type = Bits(8).ReadByte();
            switch (type)
            {
                case 1 or 4: values.Add(Bits(32).ReadInt32()); break;
                case 5: values.Add(unchecked((long)Bits(64).ReadBits(64))); break;
                case 11 or 12 or 13:
                    int length = Bits(32).ReadInt32();
                    if (length is < -256 or > 256) throw new InvalidDataException($"Text length {length}.");
                    values.Add(length == 0 ? "" : length > 0 ? Encoding.UTF8.GetString(Bits(length * 8).ReadBytes(length), 0, length - 1)
                        : Encoding.Unicode.GetString(Bits(-length * 16).ReadBytes(-length * 2), 0, (-length - 1) * 2));
                    break;
                default: throw new InvalidDataException($"Value type {type}.");
            }
        }
        return values;
    }

    /// <summary>FTransform: rotation without W, place and scale, in doubles. W is never negative.</summary>
    public Data.Place Transform()
    {
        if (!Present()) return new() { Qw = 1 };
        Bits(576);
        var v = new double[9];
        for (int i = 0; i < 9; i++) v[i] = BitConverter.UInt64BitsToDouble(reader.ReadBits(64));
        return new() { Qx = v[0], Qy = v[1], Qz = v[2], Qw = Math.Sqrt(Math.Max(0, 1 - v[0] * v[0] - v[1] * v[1] - v[2] * v[2])), X = v[3], Y = v[4], Z = v[5] };
    }

    /// <summary>Unread bits, for formats that belong to one system.</summary>
    public BitReader Raw => reader;
    public int Left => _end - reader.Position;

    /// <summary>TArray&lt;FEquippedQuickBarData&gt;: slot and item. An empty slot is NAME_None and is left out.</summary>
    public List<(int Slot, string ItemId)> QuickBarSlots(int max)
    {
        var list = new List<(int, string)>();
        for (int count = Count(max); count > 0; count--)
        {
            int slot = Bits(32).ReadInt32();
            if (NameOrNone() is { } id) list.Add((slot, id));
        }
        return list;
    }
    public List<Mint.Database.QuickBarItem> QuickBar(int max) => [.. QuickBarSlots(max).Select(i => new Mint.Database.QuickBarItem(i.Slot, i.ItemId))];
    /// <summary>TArray&lt;FName&gt;.</summary>
    /// <summary>A place followed by the rest of the parameters. No capture has one: it is read as three doubles, or as three floats
    /// if only so everything ends where it should.</summary>
    public ((double X, double Y, double Z) Place, T After)? VectorAnd<T>(Func<RpcReader, T> rest)
    {
        if (!Present()) { var after = rest(this); return AtEnd ? ((0, 0, 0), after) : null; }
        int start = reader.Position;
        foreach (int width in (int[])[64, 32])
        {
            reader.Position = start;
            try
            {
                double Axis() => width == 64 ? BitConverter.Int64BitsToDouble((long)Bits(64).ReadBits(64)) : BitConverter.UInt32BitsToSingle(Bits(32).ReadUInt32());
                var place = (Axis(), Axis(), Axis());
                if (!Sound(place.Item1) || !Sound(place.Item2) || !Sound(place.Item3)) continue;
                var after = rest(this);
                if (AtEnd) return (place, after);
            }
            catch (InvalidDataException) { }
        }
        return null;
        static bool Sound(double v) => double.IsFinite(v) && Math.Abs(v) < 1e8 && (v == 0 || Math.Abs(v) > 1e-6);
    }

    /// <summary>TArray of FOfferInfoSet: an item and how many.</summary>
    public List<Mint.GameServer.Data.ItemCost> Props(int max)
    {
        var list = new List<Mint.GameServer.Data.ItemCost>();
        for (int count = Count(max); count > 0; count--) { string id = NameOrNone() ?? "None"; list.Add(new(id, Bits(32).ReadInt32())); }
        return list;
    }

    /// <summary>TArray of int32, or of a struct with nothing else.</summary>
    public List<int> Ints(int max)
    {
        var list = new List<int>();
        for (int count = Count(max); count > 0; count--) list.Add(Bits(32).ReadInt32());
        return list;
    }

    public List<string> Names(int max)
    {
        var list = new List<string>();
        for (int count = Count(max); count > 0; count--)
            if (NameOrNone() is { } id) list.Add(id);
        return list;
    }
    int Count(int max)
    {
        if (!Present()) return 0;
        int count = Bits(16).ReadUInt16();
        return count <= max ? count : throw new InvalidDataException($"{count} elements.");
    }
    /// <summary>A name inside an array. The engine writes its own names as a bit and a number: None is 0.</summary>
    string? NameOrNone()
    {
        int start = reader.Position;
        if (!Bits(1).ReadBit()) { reader.Position = start; return RawName() is var name && name != "None" ? name : null; }
        return Bits(8).ReadBits(8) == 0 ? null : throw new InvalidDataException("Engine name in a list.");
    }

    /// <summary>FVector: three doubles.</summary>
    public (double X, double Y, double Z) Vector()
    {
        if (!Present()) return default;
        double Axis() => BitConverter.Int64BitsToDouble(unchecked((long)Bits(64).ReadBits(64)));
        return (Axis(), Axis(), Axis());
    }

    /// <summary>FRotator: per axis, a bit and 16 bits when it is not zero.</summary>
    public (double Pitch, double Yaw, double Roll) Rotator()
    {
        if (!Present()) return default;
        double Axis() => Bits(1).ReadBit() ? Bits(16).ReadBits(16) * 360.0 / 65536.0 : 0;
        return (Axis(), Axis(), Axis());
    }

    bool Present() => Bits(1).ReadBit();
    BitReader Bits(int count) => reader.Position + count <= _end ? reader : throw new InvalidDataException("RPC arguments are too short.");

    internal string RawName()
    {
        if (Bits(1).ReadBit()) throw new InvalidDataException("Hardcoded names are not expected here.");
        int length = Bits(32).ReadInt32();
        if (length is <= 0 or > 256) throw new InvalidDataException($"Name length {length}.");
        string text = Encoding.UTF8.GetString(Bits(length * 8).ReadBytes(length), 0, length - 1);
        int number = Bits(32).ReadInt32(); // FName number: k means the suffix "_{k-1}"
        return number == 0 ? text : $"{text}_{number - 1}";
    }
}

/// <summary>Arguments of a server RPC, with the presence bits of every parameter (the first one included).</summary>
internal sealed class RpcWriter(BitWriter w)
{
    public BitWriter Raw => w;
    /// <summary>FHottaRpcMessage with one FName and its type (same form as the login layers).</summary>
    public RpcWriter HottaName(string value, int type)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value + "\0");
        w.WriteBit(true);
        w.WriteUInt16(1);
        w.WriteByte(0x0f);
        w.WriteInt32(bytes.Length + 4);
        w.WriteInt32(bytes.Length);
        w.WriteBytes(bytes);
        w.WriteInt32(0);
        w.WriteInt32(type);
        return this;
    }

    /// <summary>FVarList (see <see cref="RpcReader.VarList"/>): bool, int, long and string.</summary>
    public RpcWriter VarList(params object[] values)
    {
        w.WriteBit(values.Length > 0);
        if (values.Length == 0) return this;
        w.WriteInt32(values.Length);
        foreach (object value in values)
            switch (value)
            {
                case bool flag: w.WriteByte(1); w.WriteInt32(flag ? 1 : 0); break;
                case int number: w.WriteByte(4); w.WriteInt32(number); break;
                case long number: w.WriteByte(5); w.WriteUInt64(unchecked((ulong)number)); break;
                case string text:
                    bool wide = !text.All(char.IsAscii); // as FString: UTF-16 with a negative length (official event list, F-262)
                    byte[] bytes = text.Length == 0 ? [] : (wide ? Encoding.Unicode : Encoding.UTF8).GetBytes(text + "\0");
                    w.WriteByte(12); w.WriteInt32(wide ? -(text.Length + 1) : bytes.Length); w.WriteBytes(bytes); break;
                default: throw new ArgumentException($"{value.GetType().Name} cannot travel in a list.");
            }
        return this;
    }

    /// <summary>As the client sends them (used by the offline checks).</summary>
    public RpcWriter HottaInts(int type, params int[] values)
    {
        w.WriteBit(true);
        w.WriteUInt16((ushort)values.Length);
        foreach (int value in values) { w.WriteByte(6); w.WriteInt32(4); w.WriteInt32(value); }
        w.WriteInt32(0);
        w.WriteInt32(type);
        return this;
    }

    /// <summary>FHottaRpcMessage without parameters.</summary>
    public RpcWriter HottaNone(int type)
    {
        w.WriteBit(true);
        w.WriteUInt16(0);
        w.WriteInt32(0);
        w.WriteInt32(type);
        return this;
    }

    public RpcWriter HottaText(string value, int type)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value + "\0");
        w.WriteBit(true);
        w.WriteUInt16(1);
        w.WriteByte(14);
        w.WriteInt32(bytes.Length + 4);
        w.WriteInt32(bytes.Length);
        w.WriteBytes(bytes);
        w.WriteInt32(0);
        w.WriteInt32(type);
        return this;
    }

    /// <summary>FString: one byte per character if it is plain ASCII, UTF-16 otherwise (as the engine does).</summary>
    public RpcWriter Text(string value)
    {
        w.WriteBit(value.Length > 0);
        if (value.Length == 0) return this;
        bool ascii = value.All(char.IsAscii);
        byte[] bytes = (ascii ? Encoding.UTF8 : Encoding.Unicode).GetBytes(value + "\0");
        w.WriteInt32(ascii ? bytes.Length : -bytes.Length / 2);
        w.WriteBytes(bytes);
        return this;
    }
    public RpcWriter Object(ulong guid) { w.WriteBit(true); w.WritePackedUInt64(guid); return this; }
    public RpcWriter Bool(bool value) { w.WriteBit(value); return this; }
    public RpcWriter Int32(int value) { w.WriteBit(value != 0); if (value != 0) w.WriteInt32(value); return this; }
    /// <summary>In the bits that MAX needs, MAX itself included (see <see cref="RpcReader.Enum"/>).</summary>
    public RpcWriter Enum(int value, int bits) { w.WriteBit(value != 0); if (value != 0) w.WriteBits((ulong)value, bits); return this; }
    public RpcWriter Int64(long value) { w.WriteBit(value != 0); if (value != 0) w.WriteUInt64(unchecked((ulong)value)); return this; }
    public RpcWriter Name(string value)
    {
        bool present = value is not ("" or "None");
        w.WriteBit(present);
        if (present) RawName(w, value);
        return this;
    }
    /// <summary>A placed actor, as the client sends it (used by the offline checks).</summary>
    public RpcWriter Actor(params string[] path)
    {
        w.WriteBit(true);
        foreach (string _ in path) { w.WriteByte(2); w.WriteByte(5); }
        w.WriteByte(0);
        foreach (string name in path)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(name + "\0");
            w.WriteInt32(bytes.Length);
            w.WriteBytes(bytes);
            w.WriteUInt32(0);
        }
        return this;
    }
    public RpcWriter ItemId(uint solt, uint serial) { w.WriteBit(true); w.WriteUInt32(solt); w.WriteUInt32(serial); return this; }

    /// <summary>TArray of {item id, amount}, as the client sends it (used by the offline checks).</summary>
    public RpcWriter Materials(IReadOnlyList<(uint Solt, uint Serial, long Amount)> materials, bool wide)
    {
        w.WriteBit(true);
        w.WriteUInt16((ushort)materials.Count);
        foreach (var (solt, serial, amount) in materials)
        {
            w.WriteUInt32(solt);
            w.WriteUInt32(serial);
            w.WriteBits(unchecked((ulong)amount), wide ? 64 : 32);
        }
        return this;
    }

    /// <summary>FHottaRpcMessage with an empty TArray&lt;FName&gt; (see RpcReader.HottaMessageType).</summary>
    public RpcWriter HottaNoNames(int type)
    {
        w.WriteBit(true);
        w.WriteUInt16(1);
        w.WriteBit(false);
        w.WriteByte(0x12);
        w.WriteInt32(6);
        w.WriteBytes("FName\0"u8.ToArray());
        w.WriteInt32(0);
        w.WriteInt32(4); // parameter size: only the element count
        w.WriteInt32(0);
        w.WriteInt32(0);
        w.WriteInt32(type);
        return this;
    }

    /// <summary>A parameter left at its default value.</summary>
    public RpcWriter Default() { w.WriteBit(false); return this; }
    /// <summary>An empty array parameter.</summary>
    public RpcWriter EmptyArray() => Default();
    /// <summary>Explicit int32 0 (the official award window sends it).</summary>
    public RpcWriter ExplicitZero() { w.WriteBit(true); w.WriteInt32(0); return this; }

    /// <summary>TArray&lt;FGoodsNetData&gt;: GoodsID, Amount, bIsLock, Index, GoodSortLevel.</summary>
    public RpcWriter Goods(IReadOnlyList<(string Id, long Amount)> goods)
    {
        w.WriteBit(true);
        w.WriteUInt16((ushort)goods.Count);
        foreach (var (id, amount) in goods)
        {
            RawName(w, id);
            w.WriteUInt64(checked((ulong)amount));
            w.WriteBit(false);
            w.WriteInt32(0);
            w.WriteInt32(0);
        }
        return this;
    }

    /// <summary>TArray&lt;FAwardInfo&gt;: AwardItemType is a 7-bit enum, always 0 in the official messages.</summary>
    public RpcWriter Awards(IReadOnlyList<(string ItemId, long Amount)> awards)
    {
        w.WriteBit(awards.Count > 0);
        if (awards.Count == 0) return this;
        w.WriteUInt16((ushort)awards.Count);
        foreach (var (id, amount) in awards)
        {
            w.WriteUInt64(0);                          // UniqueID
            RawName(w, id);
            w.WriteUInt64(checked((ulong)amount));
            w.WriteBit(false);                         // bHiddenAmount
            w.WriteBit(false);                         // bIsReplaceItem
            w.WriteUInt16(0);                          // RandomBaseModifyData
            w.WriteUInt16(0);                          // RandomModifyData
            w.WriteBits(0, 7);                         // AwardItemType
        }
        return this;
    }
    /// <summary>FParameterWrapperArray.</summary>
    public RpcWriter Wrappers(params Wrapper[] values)
    {
        w.WriteBit(true);
        RawWrappers(w, values);
        return this;
    }

    internal static void RawWrappers(BitWriter w, IReadOnlyList<Wrapper> values)
    {
        w.WriteInt32(values.Count);
        foreach (var value in values)
        {
            w.WriteByte(value.Type);
            if (value.TypeName is not null) RawName(w, value.TypeName);
            w.WriteInt32(value.Data.Length);
            w.WriteBytes(value.Data);
        }
    }

    public static void RawName(BitWriter w, string name)
    {
        (name, int number) = SplitName(name);
        w.WriteBit(false);
        byte[] bytes = Encoding.UTF8.GetBytes(name + "\0");
        w.WriteInt32(bytes.Length);
        w.WriteBytes(bytes);
        w.WriteInt32(number);
    }

    /// <summary>
    /// An FName is text plus a number: "q100001_1" travels as "q100001" and 2 (F-164). Sent as one text the client
    /// builds a different name and does not find the row. Unreal keeps suffixes with leading zeros in the text.
    /// </summary>
    internal static (string Text, int Number) SplitName(string name)
    {
        int at = name.LastIndexOf('_');
        if (at <= 0 || at == name.Length - 1 || (name[at + 1] == '0' && at + 2 < name.Length)) return (name, 0);
        return name.AsSpan(at + 1).ContainsAnyExceptInRange('0', '9') || !int.TryParse(name.AsSpan(at + 1), out int number) || number == int.MaxValue
            ? (name, 0) : (name[..at], number + 1);
    }
}

/// <summary>One FParameterWrapper: EParameterType, struct name for arrays and structs, and the value.</summary>
internal sealed record Wrapper(byte Type, byte[] Data, string? TypeName = null)
{
    public static Wrapper Bool(bool value) => new(1, BitConverter.GetBytes(value ? 1 : 0));
    public static Wrapper Int32(int value) => new(6, BitConverter.GetBytes(value));
    public static Wrapper Int64(long value) => new(7, BitConverter.GetBytes(value));
    public static Wrapper Enum(int value) => new(31, BitConverter.GetBytes(value));
    public static Wrapper Double(double value) => new(13, BitConverter.GetBytes(value));
    public static Wrapper Float(float value) => new(12, BitConverter.GetBytes(value));
    public static Wrapper Name(string value) => new(15, Text(value));
    /// <summary>A text (FString): type 14 (RVA 0x7AF0E10).</summary>
    public static Wrapper String(string value) => new(14, Text(value));
    public static Wrapper Guid(byte[] value) => new(29, value);
    /// <summary>A number of any size, or 0.</summary>
    public long Number => Data.Length switch { 1 => Data[0], 4 => BitConverter.ToInt32(Data), 8 => BitConverter.ToInt64(Data), _ => 0 };
    /// <summary>The text of a name or string.</summary>
    public string Word => Data.Length > 4 && BitConverter.ToInt32(Data) is > 0 and var n && n + 4 <= Data.Length ? Encoding.UTF8.GetString(Data, 4, n - 1) : "";
    /// <summary>A string typed by the player: the engine writes it in UTF-16, with the length negative, when it is not plain text.</summary>
    public string Typed => Data.Length > 4 && BitConverter.ToInt32(Data) is < 0 and > -1024 and var n && 4 - n * 2 <= Data.Length ? Encoding.Unicode.GetString(Data, 4, (-n - 1) * 2) : Word;
    public static Wrapper Names(IReadOnlyList<string> values) =>
        new(36, [.. BitConverter.GetBytes(values.Count), .. values.SelectMany(Text)], "FName");
    public static Wrapper Ints(IReadOnlyList<int> values) =>
        new(36, [.. BitConverter.GetBytes(values.Count), .. values.SelectMany(BitConverter.GetBytes)], "int32");
    public static Wrapper ItemId(uint solt, uint serial) =>
        new(38, [.. BitConverter.GetBytes(solt), .. BitConverter.GetBytes(serial)], "FHTItemNetID");
    public static Wrapper AwakenEffects(IReadOnlyList<(bool Unlocked, string Id)> effects) =>
        new(36, [.. BitConverter.GetBytes(effects.Count), .. effects.SelectMany(e => (byte[])[(byte)(e.Unlocked ? 1 : 0), .. Text(e.Id)])], "FAwakenEffectData");

    /// <summary>FTycoonRankAwardData: name, then whether it was claimed.</summary>
    public static Wrapper RankAwards(IReadOnlyList<(string Id, bool Claimed)> awards) =>
        new(36, [.. BitConverter.GetBytes(awards.Count), .. awards.SelectMany(a => (byte[])[.. Text(a.Id), (byte)(a.Claimed ? 1 : 0)])], "FTycoonRankAwardData");
    public static Wrapper Date(long ticks) => new(25, BitConverter.GetBytes(ticks));

    static byte[] Text(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value + "\0");
        return [.. BitConverter.GetBytes(bytes.Length), .. bytes];
    }
}
