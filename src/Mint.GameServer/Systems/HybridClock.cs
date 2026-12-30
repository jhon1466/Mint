using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// ReplicatedTimeSecondsInHybrid (F-222). The client stops the fight during an ultimate and says so with GameRS_GP; the official
/// clock stands still meanwhile (12 of 12 pauses, 2.3 to 4.2 s), while the one of the game state goes on.
/// </summary>
internal sealed class HybridClock
{
    public const int PauseFn = 159;
    /// <summary>Longest stop without the message that ends it. The longest official one is 4.2 s: this is only a safeguard.</summary>
    const double LongestStop = 15;
    readonly object _lock = new();
    double _lost;
    double? _stopped;

    public double Now(double server)
    {
        lock (_lock)
        {
            if (_stopped is { } since && server - since > LongestStop) { _lost += LongestStop; _stopped = null; }
            return (_stopped ?? server) - _lost;
        }
    }

    public void Set(bool stop, double server)
    {
        Now(server);
        lock (_lock)
        {
            if (stop) _stopped ??= server;
            else if (_stopped is { } since) { _lost += server - since; _stopped = null; }
        }
    }

    /// <summary>GameRS_GP([stop, kind]): true stops, false goes on, null is another message.</summary>
    public static bool? ReadPause(BitReader r, int bits)
    {
        int end = r.Position + bits;
        if (bits < 33 || !r.ReadBit()) return null;
        return CombatSystem.ReadWrappers(r, end) is [{ Type: 1 } stop, { Type: 6, Data.Length: 4 } kind, ..] && BitConverter.ToInt32(kind.Data) is 2 or 3
            ? stop.Data.Any(b => b != 0) : null;
    }
}
