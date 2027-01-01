namespace Mint.GameServer.Systems;

/// <summary>
/// Clock of the server as the client knows it (F-349). The login gives it two hours, UTC and local, and it compares most times of the
/// account with the local one: in the official captures the cafes, anomalies, achievements, chats and staminas are local, and only items
/// and enemies are UTC. Mint saves UTC and turns it into local when it is written. The server runs on the player's PC, so its zone is that one.
/// </summary>
public static class ServerTime
{
    public static TimeZoneInfo Zone { get; internal set; } = TimeZoneInfo.Local;
    public static TimeSpan Offset(DateTime utc) => Zone.GetUtcOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

    /// <summary>Local ticks of a moment saved in UTC ticks. 0 is "never" and stays so.</summary>
    public static long Local(long utcTicks) => utcTicks <= 0 ? utcTicks : utcTicks + Offset(new DateTime(utcTicks, DateTimeKind.Utc)).Ticks;
    public static long LocalOfUnix(long seconds) => seconds == 0 ? 0 : Local(DateTimeOffset.FromUnixTimeSeconds(seconds).UtcTicks);
}
