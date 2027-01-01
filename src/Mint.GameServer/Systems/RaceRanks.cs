using System.Text;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// The list of drivers (TArray of FRacingPlayerRankInfo). The client that raced makes it and sends it inside a wrapper; the result goes
/// back as a normal parameter, where the same fields are written in another way.
/// </summary>
internal static class RaceRanks
{
    public const string TypeName = "FRacingPlayerRankInfo";
    /// <param name="Name">FText as it is stored; its only names are those of a string table.</param>
    internal sealed record Text(uint Flags, sbyte History, string Table, IReadOnlyList<byte[]> Parts)
    {
        public static readonly Text Empty = new(0, -1, "", [BitConverter.GetBytes(0)]);
    }
    internal sealed record Driver(int Seat, long Role, string DriverId, string Robot, string Vehicle, Text Name, IReadOnlyList<string> Avatar, long TitleValue, int TitleBlueprint,
        byte Status, byte Prepare, int Rank, bool Complete, float Seconds, bool Record, float MaxSpeed, int Checkpoint, float Distance, float Progress, byte Battle, int Kills,
        IReadOnlyList<long> Riders, IReadOnlyList<Wrapper> Extra);

    /// <summary>The player alone, for a list that could not be read.</summary>
    public static Driver Alone(long role, string vehicle, int rank, bool complete, float seconds) =>
        new(0, role, "None", "None", vehicle, Text.Empty, ["None", "None", "None", "None"], 0, 0, 6, 0, rank, complete, seconds, false, 0, 0, 0, complete ? 1 : 0, 0, 0, [], []);

    /// <summary>
    /// Null when it does not end where it should. Enums go by their name and a structure inside the driver as named properties;
    /// for its extra values, which no capture shows, both forms are tried.
    /// </summary>
    public static List<Driver>? Read(byte[] data) => Read(data, false) ?? Read(data, true);

    static readonly string[] Statuses = ["None", "Waiting", "Preparing", "PlayingStartSequence", "Ready", "Gaming", "Result", "End"];
    static readonly string[] Prepares = ["None", "Waiting", "Preparing", "Ready", "Refused"];
    static readonly string[] Battles = ["PS_Normal", "PS_Dead", "PS_Exited"];

    static List<Driver>? Read(byte[] data, bool namedExtra)
    {
        try
        {
            int at = 0;
            byte[] Take(int n) { if (n < 0 || at + n > data.Length) throw new InvalidDataException(); at += n; return data[(at - n)..at]; }
            int Int() => BitConverter.ToInt32(Take(4));
            long Long() => BitConverter.ToInt64(Take(8));
            float Real() => BitConverter.ToSingle(Take(4));
            byte Byte() => Take(1)[0];
            byte[] Raw()
            {
                int length = Int();
                if (length is < -1024 or > 4096) throw new InvalidDataException();
                return [.. BitConverter.GetBytes(length), .. Take(length < 0 ? -length * 2 : length)];
            }
            string Name() { var raw = Raw(); return raw.Length <= 5 ? "None" : Encoding.UTF8.GetString(raw, 4, raw.Length - 5); }
            byte OneOf(string[] names)
            {
                int index = Array.IndexOf(names, Name().Split("::")[^1]);
                return index >= 0 ? (byte)index : throw new InvalidDataException();
            }
            void Kind() { Name(); for (int inner = Int(); inner > 0; inner--) Kind(); }
            Dictionary<string, byte[]> Named()
            {
                var found = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                while (Name() is not "None" and var key)
                {
                    Kind();
                    int size = Int();
                    byte flags = Byte();
                    if ((flags & 1) != 0) Int();    // place in a fixed array
                    if ((flags & 2) != 0) Take(16); // its own ID
                    found[key] = Take(size);
                }
                return found;
            }
            Text Words()
            {
                uint flags = (uint)Int();
                var history = (sbyte)Byte();
                switch (history)
                {
                    case -1:
                        int own = Int();
                        return new(flags, history, "", own == 0 ? [BitConverter.GetBytes(0)] : [BitConverter.GetBytes(own), Raw()]);
                    case 0: return new(flags, history, "", [Raw(), Raw(), Raw()]);
                    case 11: string table = Name(); return new(flags, history, table, [Raw()]);
                    default: throw new InvalidDataException();
                }
            }
            int count = Int();
            if (count is < 0 or > 64) return null;
            var drivers = new List<Driver>();
            for (int i = 0; i < count; i++)
            {
                var (seat, role, who, robot, vehicle, name) = (Int(), Long(), Name(), Name(), Name(), Words());
                var look = Named();
                string Of(string key) => look.TryGetValue(key, out var raw) && raw.Length > 5 ? Encoding.UTF8.GetString(raw, 4, raw.Length - 5) : "None";
                string[] avatar = [Of("ID"), Of("FrameId"), Of("BackGroundId"), Of("TitleId")];
                long value = look.TryGetValue("TitleCustomNameValue", out var custom) && custom.Length == 8 ? BitConverter.ToInt64(custom) : 0;
                int blueprint = look.TryGetValue("TitleBlueprintIndex", out var drawn) && drawn.Length == 4 ? BitConverter.ToInt32(drawn) : 0;
                var (status, prepare, rank, complete, seconds, record, speed) = (OneOf(Statuses), OneOf(Prepares), Int(), Byte(), Real(), Byte(), Real());
                var (checkpoint, distance, progress, battle, kills) = (Int(), Real(), Real(), OneOf(Battles), Int());
                int riders = Int();
                if (riders is < 0 or > 16) return null;
                long[] roles = [.. Enumerable.Range(0, riders).Select(_ => Long())];
                var extra = new List<Wrapper>();
                if (namedExtra) Named();
                int extras = namedExtra ? 0 : Int();
                if (extras is < 0 or > 32) return null;
                for (int e = 0; e < extras; e++)
                {
                    byte type = Byte();
                    string? kind = type is 36 or 38 ? Name() : null;
                    extra.Add(new Wrapper(type, Take(Int()), kind));
                }
                drivers.Add(new Driver(seat, role, who, robot, vehicle, name, avatar, value, blueprint, status, prepare, rank, complete != 0, seconds, record != 0, speed, checkpoint, distance, progress, battle, kills, roles, extra));
            }
            return at == data.Length ? drivers : null;
        }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>As a parameter: enums take the bits that their MAX needs and bools one.</summary>
    public static void Write(RpcWriter rpc, IReadOnlyList<Driver> drivers)
    {
        var w = rpc.Raw;
        w.WriteBit(drivers.Count > 0);
        if (drivers.Count == 0) return;
        w.WriteUInt16((ushort)drivers.Count);
        void Real(float value) => w.WriteUInt32(BitConverter.SingleToUInt32Bits(value));
        foreach (var d in drivers)
        {
            w.WriteInt32(d.Seat);
            w.WriteUInt64(unchecked((ulong)d.Role));
            foreach (string id in (string[])[d.DriverId, d.Robot, d.Vehicle]) RpcWriter.RawName(w, id);
            w.WriteUInt32(d.Name.Flags);
            w.WriteByte(unchecked((byte)d.Name.History));
            if (d.Name.History == 11) RpcWriter.RawName(w, d.Name.Table);
            foreach (var part in d.Name.Parts) w.WriteBytes(part);
            foreach (string id in d.Avatar) RpcWriter.RawName(w, id);
            w.WriteUInt64(unchecked((ulong)d.TitleValue));
            w.WriteInt32(d.TitleBlueprint);
            w.WriteBits(d.Status, 4);  // ERacingPlayerStatus, MAX = 8
            w.WriteBits(d.Prepare, 3); // ERacingPlayerPrepareState, MAX = 5
            w.WriteInt32(d.Rank);
            w.WriteBit(d.Complete);
            Real(d.Seconds);
            w.WriteBit(d.Record);
            Real(d.MaxSpeed);
            w.WriteInt32(d.Checkpoint);
            Real(d.Distance);
            Real(d.Progress);
            w.WriteBits(d.Battle, 2);  // EPlayerBattleStatus, MAX = 3
            w.WriteInt32(d.Kills);
            w.WriteUInt16((ushort)d.Riders.Count);
            foreach (long rider in d.Riders) w.WriteUInt64(unchecked((ulong)rider));
            RpcWriter.RawWrappers(w, d.Extra);
        }
    }
}
