using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.Gate;

namespace Mint.GameServer.Systems;

/// <summary>
/// Marks that the player puts on the map and which icons it shows (F-249). The game has no code of the server for this and no
/// capture has it: the columns are those that the client reads (0x84D1FE0, 0x9289330 and 0x84D88E0), and what each request does
/// comes from its name. The notices 273 and 274 carry a transform whose size was never seen: the row of the table is enough.
/// </summary>
internal static class MapMarkSystem
{
    const int AddFn = 566, DeleteAllFn = 624, DeleteFn = 625, ModifyFn = 709, AllFiltersFn = 878, FiltersFn = 879, SearchFiltersFn = 880;
    public const string MarksTable = "MiniMapCustomIconRecord", FiltersTable = "MiniMapIconFilterStateRecord", SearchTable = "MiniMapIconSearchTypeFilterStateRecord";
    public static readonly IReadOnlySet<string> Tables = new HashSet<string> { MarksTable, FiltersTable, SearchTable };
    /// <summary>Rows that the client reserves for the table; its own window has a lower limit.</summary>
    const int MaxMarks = 1000, MaxNames = 2000, MaxText = 256;

    static PlayerMapView Of(PlayerProfile player) => player.Events?.MapView ?? PlayerMapView.Empty;
    static PlayerProfile With(PlayerProfile player, PlayerMapView view) => player with { Events = (player.Events ?? PlayerEvents.Empty) with { MapView = view } };

    public static List<RecordValue[]> Rows(string table, PlayerProfile player)
    {
        var view = Of(player);
        static RecordValue W(string s) => RecordValue.Wide(s);
        return table switch
        {
            MarksTable => [.. view.Marks.Select(m => new[] { W(m.Id), W(m.Icon), W(m.Text), W(m.Level), W(Place(m)), W(""), W(m.Area), m.Floor, W(m.FloorArea) })],
            FiltersTable => [.. view.Hidden.Select(id => new[] { W(id), (RecordValue)0 })],
            _ => [.. view.HiddenTypes.Select(id => new[] { W(id), (RecordValue)0 })],
        };
    }

    static string Place(MapMark m) => FormattableString.Invariant($"X={m.X:F3} Y={m.Y:F3} Z={m.Z:F3}");

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (channel != 4 || function is not (AddFn or DeleteAllFn or DeleteFn or ModifyFn or AllFiltersFn or FiltersFn or SearchFiltersFn)) return null;
        var view = Of(player);
        switch (function)
        {
            case AddFn:
            {
                string level = args.Text(), area = args.Name(), floorArea = args.Name();
                int floor = args.Int32();
                if (args.VectorAnd(r => (Icon: r.Int32(), Text: r.Text())) is not { } read) return Outcome.Refuse("mark: place cannot be read");
                var ((x, y, z), (icon, text)) = read;
                if (view.Marks.Count >= MaxMarks) return Outcome.Refuse("too many marks");
                if (icon < 0 || icon >= data.MapIcons.Custom.Count || text.Length > MaxText || level.Length is 0 or > MaxText) return Outcome.Refuse("mark: icon or text");
                var mark = new MapMark(Guid.NewGuid().ToString("N").ToUpperInvariant(), data.MapIcons.Custom[icon], text, level, x, y, z, area, floor, floorArea);
                return new Outcome(With(player, view with { Marks = [.. view.Marks, mark] }), $"map mark {mark.Icon} at {Place(mark)}", []);
            }
            case ModifyFn:
            {
                string id = args.Text();
                int icon = args.Int32();
                string text = args.Text();
                if (view.Marks.All(m => m.Id != id) || icon < 0 || icon >= data.MapIcons.Custom.Count || text.Length > MaxText) return Outcome.Refuse("unknown mark or icon");
                return new Outcome(With(player, view with { Marks = [.. view.Marks.Select(m => m.Id == id ? m with { Icon = data.MapIcons.Custom[icon], Text = text } : m)] }), $"map mark {id} changed", []);
            }
            case DeleteFn:
            {
                string id = args.Text();
                if (view.Marks.FirstOrDefault(m => m.Id == id) is not { } mark) return Outcome.Refuse("unknown mark");
                return new Outcome(With(player, view with { Marks = [.. view.Marks.Where(m => m.Id != id)] }), $"map mark {id} deleted", []);
            }
            case DeleteAllFn:
                if (view.Marks.Count == 0) return Outcome.Refuse("there are no marks");
                return new Outcome(With(player, view with { Marks = [] }), $"{view.Marks.Count} map marks deleted", []);
            case AllFiltersFn:
            {
                // One button for everything: if something is hidden all comes back, and if not all goes away.
                bool show = view.Hidden.Count + view.HiddenTypes.Count > 0;
                return new Outcome(With(player, view with { Hidden = show ? [] : data.MapIcons.Filtered, HiddenTypes = show ? [] : data.MapIcons.Types }), $"map icons: {(show ? "all" : "none")}", []);
            }
            default:
            {
                bool types = function == SearchFiltersFn;
                var known = types ? data.MapIcons.Types : data.MapIcons.Icons;
                var ids = args.Names(MaxNames).Distinct(StringComparer.OrdinalIgnoreCase).Select(id => known.FirstOrDefault(k => k.Equals(id, StringComparison.OrdinalIgnoreCase))).ToList();
                if (ids.Count == 0 || ids.Contains(null)) return Outcome.Refuse("unknown map icon");
                var hidden = types ? view.HiddenTypes : view.Hidden;
                List<string> next = [.. hidden.Where(h => !ids.Contains(h)), .. ids.OfType<string>().Where(id => !hidden.Contains(id))];
                return new Outcome(With(player, types ? view with { HiddenTypes = next } : view with { Hidden = next }), $"{ids.Count} map icons changed", []);
            }
        }
    }
}
