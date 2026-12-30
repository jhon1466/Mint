using System.Text.Json;

namespace Mint.GameServer.Data;

/// <summary>HTPlayerStart of a map: where a player who falls comes back.</summary>
/// <param name="Quest">Finished quest that turns it on.</param>
/// <param name="Between">Pairs of quests: the first has begun and the second is not finished.</param>
/// <param name="InVolume">Only inside a volume with its <paramref name="Tag"/>.</param>
public sealed record StartPoint(double[] At, double Yaw = 0, int Priority = 0, bool Always = false, string? Quest = null, bool InVolume = false, string? Tag = null, string[][]? Between = null);
public sealed record StartVolume(string[] Tags, double[] At, double Yaw, double[] Min, double[] Max)
{
    public bool Contains((double X, double Y, double Z) p)
    {
        var (sin, cos) = Math.SinCos(-Yaw * Math.PI / 180);
        double x = p.X - At[0], y = p.Y - At[1], z = p.Z - At[2];
        (x, y) = (x * cos - y * sin, x * sin + y * cos);
        return x >= Min[0] && x <= Max[0] && y >= Min[1] && y <= Max[1] && z >= Min[2] && z <= Max[2];
    }
}
/// <summary>HTFallingTriggerBox: the void under a map.</summary>
/// <param name="Near">To the nearest start; otherwise to the transfer <paramref name="Restart"/>.</param>
/// <param name="Quests">Quest and objective in progress that it needs (any of them).</param>
public sealed record FallingBox(bool Near = false, string? Restart = null, int Loading = 0, string?[][]? Quests = null);
/// <summary>Read from the maps of the client with tools/Mint.LevelActors (F-213).</summary>
public sealed record MapStarts(StartPoint[] Starts, StartVolume[] Volumes, Dictionary<string, FallingBox> Boxes)
{
    public static Dictionary<string, MapStarts> Load(string directory)
    {
        string file = Path.Combine(directory, "Mint", "StartPoints.json");
        return File.Exists(file) ? new(JsonSerializer.Deserialize<Dictionary<string, MapStarts>>(File.ReadAllText(file))!, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
    }
}
