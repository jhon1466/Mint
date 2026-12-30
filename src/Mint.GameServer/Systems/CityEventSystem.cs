using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Street events (F-238). The client places them and fights them; the server says whether one is available and pays it. When the
/// last enemy falls the client leaves the event with the list of its enemies: that is the end that is paid.
/// </summary>
internal static class CityEventSystem
{
    public const int IsReadyFn = 765, ReadyFn = 249, StateFn = 815, CompleteFn = 260;
    const int Reason = 101, PlainStateBits = 41;
    /// <summary>The rewards "drop_CityEvent_NUMn" are not in the client tables: NUM2 gave 2 of this item (capture 27/12).</summary>
    const string Prize = "Item_reduce_sin", DropPrefix = "drop_CityEvent_NUM";

    public static IReadOnlyList<RewardSystem.Reward> Rewards(CityEvent info) =>
        info.DropId.StartsWith(DropPrefix, StringComparison.OrdinalIgnoreCase) && int.TryParse(info.DropId.AsSpan(DropPrefix.Length), out int amount)
            ? [new RewardSystem.Reward(Prize, amount)] : [];

    /// <param name="ready">When each finished event can appear again, in milliseconds of the session clock.</param>
    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, IDictionary<string, double> ready, double clock)
    {
        if (channel != 4) return null;
        if (function == IsReadyFn)
        {
            string id = args.Name();
            if (!data.City.Events.ContainsKey(id)) return Outcome.Refuse($"street event {id} is not known");
            return ready.TryGetValue(Key(id), out double at) && at > clock ? Outcome.Refuse($"street event {id} waits {(at - clock) / 1000:F0} s")
                : new Outcome(player, $"street event {id} is available", [new StateRpc(ReadyFn, w => w.Name(id))]);
        }
        if (function != StateFn) return null;
        var (name, playing, withEnemies) = Read(args);
        if (playing || !withEnemies) return new Outcome(player, $"street event {name} {(playing ? "entered" : "left")}", []);
        if (!data.City.Events.TryGetValue(name, out var info)) return Outcome.Refuse($"street event {name} is not known");
        if (ready.TryGetValue(Key(name), out double wait) && wait > clock) return Outcome.Refuse($"street event {name} was already paid");
        if (Rewards(info) is not { Count: > 0 } rewards) return Outcome.Refuse($"street event {name}: unknown content {info.DropId}");
        ready[Key(name)] = clock + info.ResetSeconds * 1000.0;
        var after = TycoonSystem.Add(RewardSystem.Apply(data, player, rewards), "CityEvent");
        var messages = new List<Outgoing> { new StateRpc(CompleteFn, w => w.Name(name)) };
        ProgressionSystem.AddStacks(messages, player, after, Reason, toast: true);
        return new Outcome(after, $"street event {name} finished", messages);
    }

    static string Key(string id) => "city:" + id;

    /// <summary>[character][name][2 enums][playing][priority][arguments]: only the end of an event has arguments.</summary>
    internal static (string Name, bool Playing, bool WithEnemies) Read(RpcReader args)
    {
        if (!args.Bool()) throw new InvalidDataException("The street event has no parameters.");
        while ((args.Raw.ReadBits(8) & 1) != 0) { }
        string name = args.RawName();
        bool more = args.Left > PlainStateBits;
        args.Raw.ReadBits(5);
        return (name, args.Raw.ReadBit(), more);
    }
}
