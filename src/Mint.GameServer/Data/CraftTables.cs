using System.Text.Json;

namespace Mint.GameServer.Data;

/// <summary>A recipe. <paramref name="Rate"/> is its worth in pieces of the first level of its family.</summary>
public sealed record CraftInfo(string Id, IReadOnlyList<ItemCost> Pieces, string Base, int Level, int Rate);
/// <summary>A common material or a box that gives <paramref name="Count"/>, or of which that many are asked (conversions).</summary>
public readonly record struct CraftBox(string Id, int Count);

/// <summary>Tables of the workshop (F-246).</summary>
public sealed class CraftTables
{
    static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    public Dictionary<string, CraftInfo> Compose { get; } = new(Ids);
    public Dictionary<string, CraftInfo> TakeApart { get; } = new(Ids);
    public Dictionary<string, (string Kind, IReadOnlyList<CraftBox> Boxes)> Conversions { get; } = new(Ids);
    public Dictionary<string, (int Rate, int Weekly)> Rates { get; } = new(Ids);
    public Dictionary<string, IReadOnlyList<CraftBox>> Boxes { get; } = new(Ids);

    /// <summary>Boxes of the bag: their drop, and if the player chooses what comes out.</summary>
    public Dictionary<string, (string Drop, bool Choose)> Treasure { get; } = new(Ids);

    public static CraftTables Load(string directory)
    {
        var t = new CraftTables();
        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? (int)v.GetDouble() : 0;
        static IEnumerable<JsonElement> Items(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray()] : [];
        static List<CraftBox> Sources(JsonElement e) => [.. Items(e, "SourceOptionalBox").Select(b => new CraftBox(Text(b, "OptionalBoxID"), Int(b, "CanExchangeCount"))).Where(b => b.Count > 0)];
        void Recipes(string file, Dictionary<string, CraftInfo> into) => ProgressionTables.Rows(directory, file, (id, v) => into[id] = new CraftInfo(id,
            [.. Items(v, "PieceItems").Select(p => new ItemCost(Text(p, "PieceItemID"), Int(p, "PieceAmount")))], Text(v, "BaseItemID"), Int(v, "GroupIndex"), Int(v, "ExchangeRate")));
        Recipes("Inventory/DT_ComposeItem", t.Compose);
        Recipes("Inventory/DT_DeComposeItem", t.TakeApart);
        ProgressionTables.Rows(directory, "Inventory/DT_ConversionItem", (id, v) => t.Conversions[id] = (Text(v, "ConversionType"), Sources(v)));
        ProgressionTables.Rows(directory, "Inventory/DT_ConversionType", (id, v) => t.Rates[id] = (Int(v, "ExchangeRate"), Int(v, "MaxExchangeAmountWeekly")));
        ProgressionTables.Rows(directory, "Inventory/DT_ComposeOptionalBox", (id, v) => t.Boxes[id] = Sources(v));
        ProgressionTables.Rows(directory, "Inventory/DT_ItemConfig", (id, v) =>
        {
            foreach (var tool in Items(v, "ToolDatas"))
                if (tool.ValueKind == JsonValueKind.Object && Text(tool, "TreasureBoxType") is { Length: > 0 } type) t.Treasure[id] = (Text(tool, "DropID"), type.EndsWith("_OPTIONAL", StringComparison.Ordinal));
        });
        return t;
    }
}
