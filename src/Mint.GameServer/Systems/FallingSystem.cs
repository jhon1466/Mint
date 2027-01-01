using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Falling into the void (F-213). The client only says which box it touched; without an answer it falls forever. The rules are
/// those of the server code that HTGame.exe still carries: quest of the box, then the start of highest priority, the nearest if they tie.
/// </summary>
internal static class FallingSystem
{
    public const int BoxFn = 723, NearStartFn = 206; // PlayerState and PlayerController
    const string TransferId = "FallingBoxTransferData";
    /// <summary>Half the capsule of a start point, and that of the player: the pawn is placed by its centre.</summary>
    const double StartHalfHeight = 92;

    /// <param name="place">Last place that the client reported.</param>
    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, (double X, double Y, double Z)? place)
    {
        bool box = channel == 4 && function == BoxFn;
        if (!box && !(channel == 3 && function == NearStartFn)) return null;
        string map = QuestSystem.MapOf(player), name = "start";
        int loading = 0;
        FallingBox? touched = null;
        if (box)
        {
            name = args.Actor();
            touched = data.StartPoints.GetValueOrDefault(map)?.Boxes.GetValueOrDefault(name);
            if (touched?.Quests is { Length: > 0 } quests && !quests.Any(q => q[0] is { } id && QuestSystem.IsDoing(data, player, id, q.ElementAtOrDefault(1))))
                return Outcome.Refuse($"{name} belongs to a quest that is not in progress");
            loading = touched?.Loading ?? 0;
        }
        else if (args.Bool()) loading = (int)args.Raw.ReadBits(args.Left);

        // Three places of a later quest are not in the tables: like the boxes without a place, they use the nearest start.
        var order = touched is { Near: false, Restart: { } restart } && TutorialSystem.Transfer(data, restart, loading) is { } fixedPlace ? fixedPlace
            : Start(data, player, map, place ?? Place(player.Transform)) is { } point ? new TransferOrder(TransferId, loading, point) : null;
        return order is null ? Outcome.Refuse($"{name}: {map} has no place to come back") : new Outcome(player, $"fell into {name}: back to {order.Point.Transform.Split('|')[0]}", [order]);
    }

    internal static TransferPoint? Start(GameDataManager data, PlayerProfile player, string map, (double X, double Y, double Z) place)
    {
        double Far(double x, double y, double z) => (x - place.X) * (x - place.X) + (y - place.Y) * (y - place.Y) + (z - place.Z) * (z - place.Z);
        if (data.StartPoints.TryGetValue(map, out var starts) &&
            starts.Starts.Where(s => IsOn(starts, s, player, place)).OrderByDescending(s => s.Priority).ThenBy(s => Far(s.At[0], s.At[1], s.At[2])).FirstOrDefault() is { } start)
            return new TransferPoint(map, FormattableString.Invariant(
                $"{start.At[0]:F6},{start.At[1]:F6},{start.At[2] + WorldSession.FeetToCentre - StartHalfHeight:F6}|0.000000,{start.Yaw:F6},0.000000|1.000000,1.000000,1.000000"));
        // Maps without an active start: the nearest known entrance, so that nobody stays in the void.
        return data.World.Transfers.Values.Where(t => t.Level.Equals(map, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => { var p = Place(t.Transform); return Far(p.X, p.Y, p.Z); }).FirstOrDefault();
    }

    static bool IsOn(MapStarts map, StartPoint start, PlayerProfile player, (double X, double Y, double Z) place)
    {
        if (start.Always || (start.Quest is { } quest && QuestSystem.IsDone(player, quest) && Inside())) return true;
        if (start.Between is not { Length: > 0 } between) return start.InVolume && Inside();
        return Inside() && between.Any(b => QuestSystem.HasBegun(player, b[0]) && !QuestSystem.IsDone(player, b[1]));
        bool Inside() => !start.InVolume || (start.Tag is { } tag && map.Volumes.Any(v => v.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase) && v.Contains(place)));
    }

    internal static double Distance(string from, string to)
    {
        var (a, b) = (Place(from), Place(to));
        return Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2) + Math.Pow(a.Z - b.Z, 2));
    }

    static (double X, double Y, double Z) Place(string transform)
    {
        double[] p = [.. transform.Split('|')[0].Split(',').Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture))];
        return (p[0], p[1], p[2]);
    }
}
