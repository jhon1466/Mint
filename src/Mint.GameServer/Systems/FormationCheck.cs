using Mint.Database;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Offline check of the team requests, including the exact shape HTGame 1.6.0 sent on 27/12 (99 bits).</summary>
internal static class FormationCheck
{
    public static bool Run(Action<string> log)
    {
        string[] roster = ["1075", "1019", "1004", "1010", "1003", "1025"];
        string? CharacterOf(uint solt, uint serial) => solt == 1 && serial >= 1 && serial <= roster.Length ? roster[serial - 1] : null;
        var start = new FormationSystem.State([new PlayerFormation("", ["1075", "1019", "1004", "1010"])], 0);
        var failures = new List<string>();

        void Expect(string name, FormationSystem.State from, int function, Action<BitWriter> write, string? expected, int bits = 0)
        {
            var w = new BitWriter();
            write(w);
            var result = FormationSystem.Apply(from, function, new BitReader(w.ToRawBytes()), w.Position, CharacterOf, out _);
            string? got = result is null ? null
                : $"{result.Active}|" + string.Join("|", result.Formations.Select(f => $"{f.Name}:{string.Join(",", f.Characters)}"));
            if (got != expected || (bits != 0 && w.Position != bits)) failures.Add($"{name}: {got ?? "rejected"} ({w.Position} bits)");
        }
        static void Item(BitWriter w, uint serial) { w.WriteBit(true); w.WriteUInt32(1); w.WriteUInt32(serial); }
        static void Int(BitWriter w, int value) { w.WriteBit(value != 0); if (value != 0) w.WriteInt32(value); }

        Expect("replace", start, 589, w => { Item(w, 5); Int(w, 0); Int(w, 2); }, "0|:1075,1019,1003,1010", bits: 99);
        Expect("move inside the team", start, 589, w => { Item(w, 1); Int(w, 0); Int(w, 3); }, "0|:1010,1019,1004,1075");
        Expect("second team", start, 591, w => { Item(w, 6); Int(w, 1); }, "0|:1075,1019,1004,1010|:1025");
        Expect("remove", start, 597, w => { Int(w, 0); Int(w, 1); }, "0|:1075,1004,1010");
        Expect("exchange", start, 676, w => { Int(w, 0); Int(w, 0); Int(w, 2); }, "0|:1004,1019,1075,1010");
        Expect("activate an empty team", start, 555, w => Int(w, 1), null);
        Expect("unknown character", start, 589, w => { Item(w, 99); Int(w, 0); Int(w, 0); }, null);
        Expect("whole team", start, 583, w =>
        {
            Int(w, 0);
            w.WriteBit(true);
            w.WriteUInt16(2);
            foreach (uint serial in new uint[] { 6, 5 })
            {
                w.WriteBit(false); w.WriteInt32(5); w.WriteBytes("1003\0"u8); w.WriteInt32(0);
                w.WriteUInt32(1); w.WriteUInt32(serial);
            }
        }, "0|:1025,1003");
        Expect("name", start, 824, w => { Int(w, 0); w.WriteBit(true); w.WriteInt32(-4); w.WriteBytes(System.Text.Encoding.Unicode.GetBytes("Añí\0")); },
            "0|Añí:1075,1019,1004,1010");

        // The shape of a team with an empty place, as the official client sends it (598 bits).
        Expect("whole team with an empty place", start, 583, w =>
        {
            Int(w, 0);
            w.WriteBit(true);
            w.WriteUInt16(4);
            foreach (uint serial in new uint[] { 6, 5, 1 })
            {
                w.WriteBit(false); w.WriteInt32(5); w.WriteBytes("1003\0"u8); w.WriteInt32(0);
                w.WriteUInt32(1); w.WriteUInt32(serial);
            }
            w.WriteBit(true); w.WritePackedUInt32(0); w.WriteUInt32(0); w.WriteUInt32(0);
        }, "0|:1025,1003,1075", bits: 598);
        // The sixth team can be filled and used, and the ones in between stay empty.
        var sixth = new FormationSystem.State([.. start.Formations, .. Enumerable.Repeat(new PlayerFormation("", []), 4), new PlayerFormation("", ["1025"])], 0);
        Expect("sixth team", start, 591, w => { Item(w, 6); Int(w, 5); }, "0|:1075,1019,1004,1010|:|:|:|:|:1025");
        Expect("use the sixth team", sixth, 555, w => Int(w, 5), "5|:1075,1019,1004,1010|:|:|:|:|:1025");

        // All the teams with all their places go out (F-294). One character in the first team: 6667 bits officially.
        var list = new BitWriter();
        WorldServer.WriteFormations(list, [new("", ["1051"])], _ => 1);
        if (list.Position != 6667) failures.Add($"teams sent: {list.Position} bits");
        var read = new BitReader(list.ToRawBytes());
        int teams = read.ReadUInt16(), places = 0, used = 0;
        for (int i = 0; i < teams; i++)
        {
            read.ReadInt32(); read.ReadInt32(); read.ReadBit(); read.ReadBits(32); read.ReadBits(32);
            int size = read.ReadUInt16();
            places += size;
            for (int k = 0; k < size; k++)
            {
                if (read.ReadBit()) read.ReadPackedUInt32(); else { read.ReadBytes(read.ReadInt32()); read.ReadInt32(); }
                if (read.ReadUInt32() + read.ReadUInt32() > 0) used++;
            }
        }
        if (teams != 15 || places != 60 || used != 1 || read.Position != list.Position) failures.Add($"teams sent: {teams} teams, {places} places, {used} used");

        // The client only takes out items with a "cost" reason (F-295), whatever reason the system has.
        var bag = new PlayerProfile(1, 1, "", "") { Items = [new PlayerItem("DiceNormal", 10, 1)] };
        foreach (int reason in new[] { 0, 17, 27, 29, 86, 101, 0xA2, 2002, 2037 })
        {
            var told = new List<Outgoing>();
            ProgressionSystem.AddStacks(told, bag, bag with { Items = [] }, reason);
            if (told is not [ItemNotice { Type: 2, Parameters: [{ Number: >= 2000 } why] }] || reason >= 2000 && why.Number != reason) failures.Add($"removal with reason {reason}");
        }

        // Storage: teams, active team and leader survive reopening the file.
        string path = Path.Combine(Path.GetTempPath(), $"mint-formation-{Guid.NewGuid():N}.json");
        try
        {
            var db = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path);
            db.EnsureRoster("u", roster);
            db.SetFormations("u", [new("A", ["1003", "1075"]), new("B", ["1025"])], 1);
            var saved = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path).EnsureRoster("u", roster);
            if (saved.ActiveFormation != 1 || saved.Formations is not { Count: 2 } || saved.Formation is not ["1025"] ||
                !saved.Formations[0].Characters.SequenceEqual(["1003", "1075"]) || saved.ActiveCharacterId != "1025")
                failures.Add("storage round-trip");
        }
        finally { File.Delete(path); }

        foreach (string failure in failures) log($"  {failure}");
        log($"{(failures.Count == 0 ? "PASS" : "FAIL")} team requests and storage (12 requests)");
        return failures.Count == 0;
    }
}
