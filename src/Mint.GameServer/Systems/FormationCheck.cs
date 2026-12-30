using Mint.Database;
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
        log($"{(failures.Count == 0 ? "PASS" : "FAIL")} team requests and storage (9 requests)");
        return failures.Count == 0;
    }
}
