using System.Text.Json;

namespace Mint.GameServer.Data;

/// <param name="Price">Item and amount of a try. <paramref name="Other"/> pays it when the first one is missing.</param>
/// <param name="Chance">Percent of tries in which the claw holds the doll.</param>
/// <param name="Consolation">BaodiAwards: what a try without a doll gives.</param>
public sealed record ClawMachine(string Id, (string Item, long Amount) Price, (string Item, long Amount) Other, int Chance, IReadOnlyList<string> Dolls,
    IReadOnlyList<(string Item, long Amount)> Consolation);

/// <summary>Tables of the claw machines (F-302).</summary>
public sealed class ClawTables
{
    public Dictionary<string, ClawMachine> Machines { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Doll -> item that it gives.</summary>
    public Dictionary<string, string> Dolls { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static ClawTables Load(string directory)
    {
        var t = new ClawTables();
        static string Text(JsonElement v, string name) => ProgressionTables.Text(v, name) is var s && s == "None" ? "" : ProgressionTables.Text(v, name);
        static long Number(JsonElement v, string name) => v.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number ? (long)n.GetDouble() : 0;
        static IEnumerable<JsonElement> Items(JsonElement v, string name) => v.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : [];
        ProgressionTables.Rows(directory, "ClawMachine/DT_DollData", (id, v) => t.Dolls[id] = Text(v, "ItemID"));
        ProgressionTables.Rows(directory, "ClawMachine/DT_ClawMachineData", (id, v) => t.Machines[id] = new(id, (Text(v, "CurrencyID"), Number(v, "CurrencyNum")),
            (Text(v, "ReplacementID"), Number(v, "ReplacementNum")), (int)Number(v, "ClawProb"), [.. Items(v, "DollArr").Select(d => Text(d, "DollID"))],
            [.. Items(v, "BaodiAwards").Select(a => (Text(a, "ItemID"), Number(a, "Amount"))).Where(a => a.Item1.Length > 0 && a.Item2 > 0)]));
        return t;
    }
}
