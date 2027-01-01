using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Clocks of the player (F-356): UHTTimerClockComponent "TimerClock", handle 3 = AllActiveTimers. The client reads from them how long
/// is left for the daily tasks and the rest; without them it counts from the year 1 and the time comes out negative.
/// Names and order of the official server (27/12); hours of DT_TimerClock.
/// </summary>
internal static class ClockSystem
{
    public const ulong Component = 951;
    public const string Name = "TimerClock";
    public const uint Handle = 3;
    public sealed record Clock(string Name, DateTime Target, DateTime Next);

    public static IReadOnlyList<Clock> At(DateTime now)
    {
        DateTime five = now.Date.AddHours(ShopSystem.ResetHour), daily = now < five ? five : five.AddDays(1);
        DateTime Hourly(int minute) { var t = now.Date.AddHours(now.Hour).AddMinutes(minute); return now < t ? t : t.AddHours(1); }
        DateTime Later(DateTime first, Func<DateTime, DateTime> following) => now < first ? first : following(first);
        var monday = five.AddDays(-(((int)now.DayOfWeek + 6) % 7));
        // Of those that are more than a day away the official server gives one day as the target, and the real moment beside it.
        Clock Far(string name, DateTime next) => new(name, next < now.AddDays(1) ? next : now.AddDays(1), next);
        DateTime half = Hourly(30), whole = Hourly(0);
        return
        [
            new("DailyReset", daily, daily),
            new("CrossDayOnline", now.Date.AddDays(1), now.Date.AddDays(1)),
            new("SleepValueReset", half < whole ? half : whole, half < whole ? half : whole),
            Far("WeeklyReset", Later(monday, d => d.AddDays(7))),
            Far("MonthlyReset", Later(five.AddDays(1 - now.Day), d => d.AddMonths(1))),
            Far("YearlyReset", Later(new DateTime(now.Year, 1, 1, ShopSystem.ResetHour, 0, 0), d => d.AddYears(1))),
            new("AuctionReset", daily, daily),
            new("Hourly5thMinTimer", Hourly(5), Hourly(5)),
        ];
    }

    public static void Write(BitWriter w, DateTime now)
    {
        var clocks = At(now);
        w.WriteUInt16((ushort)clocks.Count);
        uint handle = 1;
        foreach (var clock in clocks)
        {
            w.WritePackedUInt32(handle++);
            byte[] name = System.Text.Encoding.ASCII.GetBytes(clock.Name + "\0");
            w.WriteInt32(name.Length);
            w.WriteBytes(name);
            foreach (long ticks in new[] { now.Ticks, clock.Target.Ticks, clock.Next.Ticks })
            {
                w.WritePackedUInt32(handle++);
                w.WriteUInt64((ulong)ticks);
            }
        }
        w.WritePackedUInt32(0);
    }
}
