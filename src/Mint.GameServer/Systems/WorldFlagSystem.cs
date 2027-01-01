using System.Text.RegularExpressions;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using static Mint.GameServer.Systems.RewardSystem;

namespace Mint.GameServer.Systems;

/// <summary>
/// Pickups and switches of the map (YaHaHa tables, F-192) and the random street items (DT_RandomItem, F-193).
/// Both live in <see cref="PlayerProfile.WorldFlags"/>: YaHaHa id, "spawn/" + point, "picked/" + point and "count/" + item.
/// </summary>
internal static class WorldFlagSystem
{
    public const int SetFlagFn = 174, CommonFn = 614;
    internal const int OpenSafeType = 130;
    const int PickUpRandomType = 110, FlagReason = 43, RandomReason = 86;
    const string Spawn = "spawn/", Picked = "picked/", Count = "count/", Safe = "safe/";
    /// <summary>The official record stores the reset in server time, UTC-5 for this region.</summary>
    const long ServerOffsetSeconds = -5 * 3600;

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, DateTimeOffset now, Random random)
    {
        if (channel == 3 && function == SetFlagFn) return Set(data, player, args.Name(), args.Bool(), now, random);
        if (channel != 4 || function != CommonFn) return null;
        int start = args.Raw.Position;
        try
        {
            string point = args.HottaText(out int type, 15);
            if (type == PickUpRandomType) return PickUp(data, player, point, now, random);
            if (type == OpenSafeType) return OpenSafe(data, player, point, now, random);
            if (ExplorationSystem.HandleCommon(data, player, type, args, random) is { } opened) return opened;
            if (ShopTheft.Handle(data, player, type, now) is { } theft) return theft;
        }
        catch (InvalidDataException) { }
        args.Raw.Position = start; // another message, for the shops
        return null;
    }

    public static bool Active(PlayerProfile player, string key, long now) =>
        player.WorldFlags?.GetValueOrDefault(key) is { } flag && (flag.ResetUnixSeconds == 0 || flag.ResetUnixSeconds > now);

    internal static PlayerProfile With(PlayerProfile player, Action<Dictionary<string, WorldFlag>> change)
    {
        var flags = new Dictionary<string, WorldFlag>(player.WorldFlags ?? [], StringComparer.OrdinalIgnoreCase);
        change(flags);
        return player with { WorldFlags = flags };
    }

    public static Outcome Set(GameDataManager data, PlayerProfile player, string id, bool value, DateTimeOffset at, Random random)
    {
        long now = at.ToUnixTimeSeconds();
        if (!data.World.Flags.TryGetValue(id, out var row)) return Outcome.Refuse($"unknown map flag {id}");
        bool rewarded = row.DropId is not ("" or "None");
        if (!value)
        {
            // A pickup comes back with its own timer, never because the client says so.
            if (rewarded || !Active(player, row.Id, now)) return Outcome.Refuse($"{row.Id} stays as it is");
            return new Outcome(With(player, f => f.Remove(row.Id)), $"{row.Id} off", []);
        }
        if (Active(player, row.Id, now)) return Outcome.Refuse($"{row.Id} already set");
        var messages = new List<Outgoing>();
        var after = player;
        if (rewarded)
        {
            if (ServerDrops.Resolve(data, row.DropId, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { } rewards) return Outcome.Refuse($"{row.Id}: reward {row.DropId} is not in the game tables");
            after = RewardSystem.Apply(data, player, rewards);
            ProgressionSystem.AddStacks(messages, player, after, FlagReason, toast: true);
        }
        return new Outcome(With(after, f => f[row.Id] = new WorldFlag(row.CooldownMinutes > 0 ? now + row.CooldownMinutes * 60L : 0)), $"{row.Id} on", messages);
    }

    /// <summary>YaHaHa id of a coupon placed in the map: its blueprint carries the number.</summary>
    public static string? CouponOf(string actor) =>
        Regex.Match(actor, @"^BP_(?:yahaha_)?(Coupon_\d+)_C(?:_|$)", RegexOptions.IgnoreCase) is { Success: true } m ? "yahaha_" + m.Groups[1].Value : null;

    static Outcome PickUp(GameDataManager data, PlayerProfile player, string point, DateTimeOffset at, Random random)
    {
        string? item = player.WorldFlags?.GetValueOrDefault(Spawn + point)?.Detail ?? Fixed(data, player, at).FirstOrDefault(f => f.Point.Equals(point, StringComparison.OrdinalIgnoreCase)).Item;
        if (item is null || !data.World.RandomDrops.TryGetValue(item, out var drop)) return Outcome.Refuse($"nothing to pick up at {point}");
        if (ServerDrops.Resolve(data, drop.DropId, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { } rewards) return Outcome.Refuse($"{item}: unknown reward {drop.DropId}");
        var after = RewardSystem.Apply(data, player, rewards);
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, RandomReason, toast: true);
        long now = at.ToUnixTimeSeconds(), reset = Renewal(data.World.RandomTypes[data.World.RandomPoints[point].Type], at);
        int count = Active(player, Count + item, now) ? int.Parse(player.WorldFlags![Count + item].Detail ?? "0") : 0;
        after = ShopTheft.Took(after, drop.Shop, rewards, at, messages);
        return new Outcome(With(after, f =>
        {
            f.Remove(Spawn + point);
            f[Picked + point] = new WorldFlag(reset);
            f[Count + item] = new WorldFlag(reset, (count + 1).ToString());
        }), $"picked up {item} at {point}", messages);
    }

    /// <summary>A safe of the street (HTPointTreasureBoxActor): once a week. Its record says that it is open.</summary>
    static Outcome OpenSafe(GameDataManager data, PlayerProfile player, string point, DateTimeOffset at, Random random)
    {
        if (!data.World.WeeklySafes.TryGetValue(point, out string? drop)) return Outcome.Refuse($"unknown safe {point}");
        if (Active(player, Safe + point, at.ToUnixTimeSeconds())) return Outcome.Refuse($"safe {point} is already open");
        if (ServerDrops.Resolve(data, drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { } rewards) return Outcome.Refuse($"{point}: unknown reward {drop}");
        var after = RewardSystem.Apply(data, player, rewards);
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, RandomReason, toast: true);
        return new Outcome(With(after, f => f[Safe + point] = new WorldFlag(NextPeriod(false, 5, at))), $"safe {point} opened", messages);
    }

    public static IEnumerable<string> OpenSafes(PlayerProfile player, long now) =>
        (player.WorldFlags ?? []).Where(f => f.Key.StartsWith(Safe, StringComparison.Ordinal) && f.Value.ResetUnixSeconds > now).Select(f => f.Key[Safe.Length..]);

    /// <summary>Resets of DT_RandomItemType: Monday or every day, at its hour.</summary>
    static long NextPeriod(bool daily, int hour, DateTimeOffset at) =>
        ShopSystem.PeriodStart(daily ? "Daily" : "Weekly", at, hour) + (daily ? 1 : 7) * 86400;

    static long Renewal(RandomType type, DateTimeOffset at) => NextPeriod(type.Daily, type.Hour, at);

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GameDataManager, System.Collections.Concurrent.ConcurrentDictionary<(string, long), (string Point, string Item)[]>> Layouts = [];

    /// <summary>
    /// Fixed types (wallets, shop goods, prison): in every period each item goes to as many points as its table says, one for each point.
    /// The official layout is random (601 rows, 27/12); here the period decides it, so nothing has to be stored.
    /// DEDUCIDO: wallets do not pile up from one week to the next.
    /// </summary>
    public static IEnumerable<(string Point, string Item)> Fixed(GameDataManager data, PlayerProfile player, DateTimeOffset at)
    {
        if (player.Sandbox) yield break;
        long now = at.ToUnixTimeSeconds();
        var cache = Layouts.GetOrCreateValue(data);
        foreach (var type in data.World.RandomTypes.Values.Where(t => !t.Dynamic))
        {
            long period = Renewal(type, at);
            foreach (var key in cache.Keys.Where(k => k.Item1 == type.Id && k.Item2 < period - 14 * 86400)) cache.TryRemove(key, out _);
            var layout = cache.GetOrAdd((type.Id, period), _ =>
            {
                var items = type.Items.Where(i => data.World.RandomDrops.TryGetValue(i, out var d) && ServerDrops.Resolve(data, d.DropId, 1, 0, new Random(1)) is not null)
                    .SelectMany(i => Enumerable.Repeat(i, data.World.RandomDrops[i].Count));
                return [.. data.World.RandomPoints.Values.Where(p => p.Type == type.Id).OrderBy(p => Mix(p.Id, period)).Zip(items, (p, i) => (p.Id, i))];
            });
            foreach (var row in layout)
                if (!Active(player, Picked + row.Point, now)) yield return row;
        }
    }

    static uint Mix(string text, long seed)
    {
        uint hash = 2166136261 ^ (uint)(seed / 86400 * 2654435761);
        foreach (char c in text) hash = (hash ^ c) * 16777619;
        return hash ^ hash >> 15;
    }

    /// <summary>
    /// Items around the player: one of each kind of the zone, within the range of its type; those left behind go away.
    /// Kinds whose reward is unknown (boxes, shop goods) are not placed. Null if nothing changes.
    /// </summary>
    public static Outcome? Refresh(GameDataManager data, PlayerProfile player, (double X, double Y, double Z) at, DateTimeOffset time, Random random)
    {
        if (player.Sandbox) return null;
        long now = time.ToUnixTimeSeconds();
        double Distance(RandomPoint p) => Math.Sqrt(Math.Pow(p.X - at.X, 2) + Math.Pow(p.Y - at.Y, 2));
        var flags = new Dictionary<string, WorldFlag>(player.WorldFlags ?? [], StringComparer.OrdinalIgnoreCase);
        int before = flags.Count, changes = 0;
        foreach (string key in flags.Keys.Where(k => k.Contains('/')).ToList())
        {
            bool gone = key.StartsWith(Spawn, StringComparison.Ordinal)
                ? !data.World.RandomPoints.TryGetValue(key[Spawn.Length..], out var p) || !data.World.RandomTypes.TryGetValue(p.Type, out var t) || Distance(p) > t.Range
                : flags[key].ResetUnixSeconds <= now;
            if (gone) { flags.Remove(key); changes++; }
        }
        foreach (var type in data.World.RandomTypes.Values.Where(t => t.Dynamic))
        {
            var near = data.World.RandomPoints.Values.Where(p => p.Type == type.Id && Distance(p) <= type.Range).ToList();
            if (near.Count == 0) continue;
            var placed = near.Select(p => flags.GetValueOrDefault(Spawn + p.Id)?.Detail).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var free = near.Where(p => !flags.ContainsKey(Spawn + p.Id) && !flags.ContainsKey(Picked + p.Id) && Distance(p) > p.ProtectDistance).ToList();
            foreach (string item in type.Items.Where(i => !placed.Contains(i)))
            {
                if (free.Count == 0) break;
                if (!data.World.RandomDrops.TryGetValue(item, out var drop) || ServerDrops.Resolve(data, drop.DropId, 1, 0, random) is null) continue;
                if (flags.GetValueOrDefault(Count + item) is { Detail: { } n } && int.Parse(n) >= drop.WeeklyLimit) continue;
                var point = free[random.Next(free.Count)];
                free.Remove(point);
                flags[Spawn + point.Id] = new WorldFlag(0, item);
                changes++;
            }
        }
        return changes == 0 ? null : new Outcome(player with { WorldFlags = flags },
            $"street items: {flags.Keys.Count(k => k.StartsWith(Spawn, StringComparison.Ordinal))} around the player", []);
    }

    public static IEnumerable<int> Bits(PlayerProfile player, GameDataManager data, string table, long now) =>
        (player.WorldFlags ?? []).Keys.Where(k => Active(player, k, now)).Select(k => data.World.Flags.GetValueOrDefault(k))
            .Where(r => r is not null && r.Table.Equals(table, StringComparison.OrdinalIgnoreCase)).Select(r => r!.Index).Distinct();

    public static IEnumerable<(string Id, long ServerTime)> Resets(PlayerProfile player, GameDataManager data, long now) =>
        (player.WorldFlags ?? []).Where(f => f.Value.ResetUnixSeconds > now && data.World.Flags.ContainsKey(f.Key))
            .Select(f => (data.World.Flags[f.Key].Id, f.Value.ResetUnixSeconds + ServerOffsetSeconds));

    public static IEnumerable<(string Point, string Item)> Spawned(PlayerProfile player) =>
        (player.WorldFlags ?? []).Where(f => f.Key.StartsWith(Spawn, StringComparison.Ordinal)).Select(f => (f.Key[Spawn.Length..], f.Value.Detail!));

    public static IEnumerable<string> PickedUp(PlayerProfile player, long now) =>
        (player.WorldFlags ?? []).Where(f => f.Key.StartsWith(Picked, StringComparison.Ordinal) && f.Value.ResetUnixSeconds > now).Select(f => f.Key[Picked.Length..]);
}
