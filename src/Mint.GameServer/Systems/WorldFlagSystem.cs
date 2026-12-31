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
    const int PickUpRandomType = 110, FlagReason = 43, RandomReason = 86;
    const string Spawn = "spawn/", Picked = "picked/", Count = "count/";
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
        }
        catch (InvalidDataException) { }
        args.Raw.Position = start; // another message, for the shops
        return null;
    }

    public static bool Active(PlayerProfile player, string key, long now) =>
        player.WorldFlags?.GetValueOrDefault(key) is { } flag && (flag.ResetUnixSeconds == 0 || flag.ResetUnixSeconds > now);

    static PlayerProfile With(PlayerProfile player, Action<Dictionary<string, WorldFlag>> change)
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
            if (RewardOf(data, row.DropId, random) is not { } rewards) return Outcome.Refuse($"{row.Id}: reward {row.DropId} is not in the game tables");
            after = RewardSystem.Apply(data, player, rewards);
            ProgressionSystem.AddStacks(messages, player, after, FlagReason, toast: true);
        }
        return new Outcome(With(after, f => f[row.Id] = new WorldFlag(row.CooldownMinutes > 0 ? now + row.CooldownMinutes * 60L : 0)), $"{row.Id} on", messages);
    }

    /// <summary>Many server-only groups name their item: "drop_yahaha_a01_Food_016" gave one Food_016, "drop_Coupon_007" one Coupon_007.</summary>
    static IReadOnlyList<Reward>? RewardOf(GameDataManager data, string drop, Random random)
    {
        if (RewardSystem.Resolve(data, drop, 1, 0, random) is { } known) return known;
        var named = Regex.Match(drop, @"^drop_(?:yahaha_a\d+_)?(\w+)$", RegexOptions.IgnoreCase);
        return named.Success && data.Progression.Items.ContainsKey(named.Groups[1].Value) ? [new Reward(named.Groups[1].Value, 1)] : null;
    }

    /// <summary>YaHaHa id of a coupon placed in the map: its blueprint carries the number.</summary>
    public static string? CouponOf(string actor) =>
        Regex.Match(actor, @"^BP_(?:yahaha_)?(Coupon_\d+)_C(?:_|$)", RegexOptions.IgnoreCase) is { Success: true } m ? "yahaha_" + m.Groups[1].Value : null;

    static Outcome PickUp(GameDataManager data, PlayerProfile player, string point, DateTimeOffset at, Random random)
    {
        if (player.WorldFlags?.GetValueOrDefault(Spawn + point) is not { Detail: { } item } || !data.World.RandomDrops.TryGetValue(item, out var drop))
            return Outcome.Refuse($"nothing to pick up at {point}");
        if (RewardOf(data, drop.DropId, random) is not { } rewards) return Outcome.Refuse($"{item}: unknown reward {drop.DropId}");
        var after = RewardSystem.Apply(data, player, rewards);
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, RandomReason, toast: true);
        long now = at.ToUnixTimeSeconds(), reset = NextWeek(at);
        int count = Active(player, Count + item, now) ? int.Parse(player.WorldFlags![Count + item].Detail ?? "0") : 0;
        return new Outcome(With(after, f =>
        {
            f.Remove(Spawn + point);
            f[Picked + point] = new WorldFlag(reset);
            f[Count + item] = new WorldFlag(reset, (count + 1).ToString());
        }), $"picked up {item} at {point}", messages);
    }

    /// <summary>Weekly reset of DT_RandomItemType: Monday, 5 h.</summary>
    static long NextWeek(DateTimeOffset at) => ShopSystem.PeriodStart("Weekly", at.AddHours(-5)) + 7 * 86400 + 5 * 3600;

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
                if (!data.World.RandomDrops.TryGetValue(item, out var drop) || RewardOf(data, drop.DropId, random) is null) continue;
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
