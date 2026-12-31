using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Claw machines (F-302). The client moves the claw; the server charges the try, decides whether the claw holds the doll (over 0) or drops
/// it on the way, and gives the doll that reached the hole or the consolation prize. Read in HTGame.exe: no capture has a try.
/// </summary>
internal static class ClawSystem
{
    public const int RequestFn = 610, ReplyFn = 251;
    public const int Begin = 0, Get = 1, Opened = 2;
    const int Reason = 75; // Add_ClawMachine
    const int MostHistory = 200;
    /// <summary>A try lasts 60 s (DT_ClawMachineBaseData.OverTime); the rest is for the claw to come back.</summary>
    static readonly TimeSpan Longest = TimeSpan.FromSeconds(120);

    /// <summary>A paid try that has not ended; it lasts as long as the connection.</summary>
    internal sealed record Try(string Machine, bool Holds, DateTimeOffset Ends);

    public static (Outcome Outcome, Try? Playing)? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Try? playing, DateTimeOffset now, Random random)
    {
        if (channel != 4 || function != RequestFn) return null;
        int type = args.Int32();
        var names = GachaSystem.Values(args).Where(v => v is { Type: 15, Data.Length: > 4 }).Select(v => GachaSystem.Name([v], 0)).ToList();
        switch (type)
        {
            case Begin:
            {
                if (names.Count != 1 || !data.Claw.Machines.TryGetValue(names[0], out var machine)) return (Outcome.Refuse($"unknown claw machine {string.Join(",", names)}"), playing);
                if (playing is not null && now < playing.Ends) return (Outcome.Refuse($"claw machine {playing.Machine}: the last try has not ended"), playing);
                PlayerProfile? Pay((string Item, long Amount) price) => price.Item.Length > 0 && price.Amount > 0 ? RewardSystem.Spend(player, [new(price.Item, price.Amount)]) : null;
                if ((Pay(machine.Price) ?? Pay(machine.Other)) is not { } paid) return (Outcome.Refuse($"claw machine {machine.Id}: not enough to pay"), playing);
                bool holds = random.Next(100) < machine.Chance;
                var messages = new List<Outgoing>();
                ProgressionSystem.AddStacks(messages, player, paid, Reason);
                messages.Add(Reply(Begin, Wrapper.Int32(holds ? 1 : 0)));
                return (new Outcome(paid, $"claw machine {machine.Id}: the claw {(holds ? "holds" : "slips")}", messages), new Try(machine.Id, holds, now + Longest));
            }
            case Get:
            {
                if (playing is null || !data.Claw.Machines.TryGetValue(playing.Machine, out var machine) || !names.Contains(machine.Id, StringComparer.OrdinalIgnoreCase))
                    return (Outcome.Refuse($"claw machine {string.Join(",", names)}: no try to end"), playing);
                string? doll = playing.Holds ? names.FirstOrDefault(n => machine.Dolls.Contains(n, StringComparer.OrdinalIgnoreCase)) : null;
                string item = doll is null ? "" : data.Claw.Dolls.GetValueOrDefault(doll, "");
                IReadOnlyList<(string Id, long Amount)> prize = item.Length > 0 ? [(item, 1)] : machine.Consolation;
                var after = RewardSystem.Apply(data, player, [.. prize.Select(p => new RewardSystem.Reward(p.Id, p.Amount))]);
                if (item.Length > 0)
                {
                    after = TycoonSystem.Add(after, Won);
                    var events = EventSystem.Of(after);
                    after = after with { Events = events with { Claw = [.. (events.Claw ?? []).TakeLast(MostHistory - 1), new PlayerDoll(item, now.UtcTicks)] } };
                }
                var messages = new List<Outgoing>();
                ProgressionSystem.AddStacks(messages, player, after, Reason);
                messages.Add(item.Length > 0 ? Reply(Get, Wrapper.Bool(false), Wrapper.Name(doll!), Wrapper.Name(item)) : Reply(Get, Wrapper.Bool(true), ForkLotterySystem.Awards(prize)));
                return (new Outcome(after, $"claw machine {machine.Id}: {(item.Length > 0 ? item : "consolation prize")}", messages), null);
            }
            case Opened: return (new Outcome(player, "claw machine: page open", []), playing);
            default: return (Outcome.Refuse($"claw machine message {type}"), playing);
        }
    }

    /// <summary>Counter of dolls won, for the achievements.</summary>
    public const string Won = "ClawGet";

    static StateRpc Reply(int type, params Wrapper[] values) => new(ReplyFn, w => w.Int32(type).Wrappers(values));
}
