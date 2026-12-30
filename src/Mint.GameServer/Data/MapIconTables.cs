namespace Mint.GameServer.Data;

/// <summary>Icons of the map: the pins that the player can put and those of the filter window (F-249).</summary>
public sealed record MapIconTables(IReadOnlyList<string> Custom, IReadOnlyList<string> Icons, IReadOnlyList<string> Filtered, IReadOnlyList<string> Types)
{
    public static readonly MapIconTables Empty = new([], [], [], []);

    public static MapIconTables Load(string directory)
    {
        List<string> custom = [], icons = [], filtered = [], types = [];
        static bool On(System.Text.Json.JsonElement row, string name) => row.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True;
        ProgressionTables.Rows(directory, Path.Combine("MiniMap", "DT_MiniMapCustomIcon"), (id, _) => custom.Add(id));
        ProgressionTables.Rows(directory, Path.Combine("MiniMap", "DT_MapIconSearchType"), (id, row) => { if (On(row, "ShowInFilterList")) types.Add(id); });
        ProgressionTables.Rows(directory, Path.Combine("MiniMap", "DT_MiniMapIcon"), (id, row) =>
        {
            if (!On(row, "ShowInFilterList")) return;
            icons.Add(id);
            // Icons without a type are also the arrow of the player and what the map itself draws: "hide all" leaves them.
            if (ProgressionTables.Text(row, "SearchType") is not ("" or "None")) filtered.Add(id);
        });
        return new MapIconTables(custom, icons, filtered, types);
    }
}
