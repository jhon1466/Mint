using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// City tycoon (F-237). Fons earned count twice for the level (factor 1.0 of DT_TycoonFactor plus one) and once for the ranking,
/// as in the captures of 27/12. A level asks for a total of fons and for its tasks; it opens menus and starts quests.
/// </summary>
internal static class TycoonSystem
{
    public const int RequestFn = 550, ReplyFn = 200;
    const int LevelUpRequest = 120, LevelUpReply = 130, FonsReply = 131, TypeTycoon = 4;
    const string Coin = "fons", Menu = "CityTycoon", TotalKey = "newfons";

    public static PlayerTycoon Of(PlayerProfile player) => EventSystem.Of(player).Tycoon ??
        new PlayerTycoon(Total: 2 * (player.Obtained?.GetValueOrDefault(Coin) ?? 0), Rank: player.Obtained?.GetValueOrDefault(Coin) ?? 0); // what an older account earned before
    public static int Level(PlayerProfile player) => Of(player).Level;
    static bool Open(PlayerProfile player) => !player.Sandbox && QuestSystem.IsDone(player, "B110004");
    public static long Count(PlayerProfile player, string key) => Of(player).Counts?.GetValueOrDefault(key) ?? 0;
    static PlayerProfile With(PlayerProfile player, PlayerTycoon tycoon) => player with { Events = EventSystem.Of(player) with { Tycoon = tycoon } };

    /// <summary>Notes something done in another system (a purchase, a race...) that the tasks count.</summary>
    public static PlayerProfile Add(PlayerProfile player, string key, long amount = 1)
    {
        var tycoon = Of(player);
        return With(player, tycoon with { Counts = new Dictionary<string, long>(tycoon.Counts ?? new Dictionary<string, long>()) { [key] = Count(player, key) + amount } });
    }

    public static IReadOnlyList<string> Rights(GameDataManager data, PlayerProfile player) =>
        [.. data.Tycoon.Levels.Values.Where(l => l.Level <= Level(player)).SelectMany(l => l.Rights).Distinct()];

    public static (string, Action<BitWriter>)[] Properties(GameDataManager data, PlayerProfile player) =>
    [
        ("TycoonLevel", w => w.WriteInt32(Level(player))),
        ("TycoonRightArray", w =>
        {
            var rights = Rights(data, player);
            w.WriteUInt16((ushort)rights.Count);
            foreach (string right in rights) RpcWriter.RawName(w, right);
        }),
    ];

    public static StateRpc Fons(PlayerProfile player) => OpActivitySystem.HottaMessage(ReplyFn, FonsReply,
        [Wrapper.Int64(Of(player).Total), Wrapper.Int64(0), Wrapper.Int64(Of(player).Rank)]);

    static long Done(GameDataManager data, PlayerProfile player, TycoonTask task) => task.Objective switch
    {
        "SubQuest" => task.Quests.Count > 0 && task.Quests.All(q => QuestSystem.IsDone(player, q)) ? 1 : 0,
        "ItemInBag" when task.VehicleKeys.Count > 0 => VehicleSystem.Owned(data, player).Count(v => task.VehicleKeys.Contains(data.Tycoon.VehicleKinds.GetValueOrDefault(v) ?? "")),
        "ItemInBag" when task.OnlyNew => Count(player, TotalKey),
        "ItemInBag" => (player.Items ?? []).Where(i => i.ItemId.Equals(task.Target, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount),
        "AdventureManual" => EventSystem.Of(player).Chapters?.Contains(task.Chapter) == true ? 1 : 0,
        "MapExploreValue" => ExplorationProgress.Areas(player, data).FirstOrDefault(a => a.Area == task.Area).Value,
        "BuyRealEstate" or "PurchasedRealEstateCount" => HomeSystem.Of(player).Houses.Count,
        "FurnitureComfort" => HomeSystem.Of(player).Comfort,
        "FurnitureCollect" => HomeSystem.CollectionLevel(data, player),
        "StoreManagerLevel" => StoreSystem.Of(player).Brands.Count == 0 ? 0 : StoreSystem.Level(data, player),
        "BoughtVehicleCount" => VehicleSystem.Owned(data, player).Count,
        _ => Count(player, task.Objective),
    };

    /// <summary>[id, progress, amount, state 1 open / 2 done / 3 handed in, type, refresh] of every level task.</summary>
    public static IEnumerable<(string Id, long Done, long Amount, int State, int Type, int Refresh)> Rows(GameDataManager data, PlayerProfile player)
    {
        foreach (var level in data.Tycoon.Levels.Values)
            foreach (var task in level.Tasks.Select(id => data.Tycoon.Tasks.GetValueOrDefault(id)).OfType<TycoonTask>())
            {
                bool past = level.Level <= Level(player);
                long done = past ? task.Amount : Math.Clamp(Done(data, player, task), 0, task.Amount);
                yield return (task.Id, done, task.Amount, past ? 3 : done >= task.Amount ? 2 : 1, TypeTycoon, 0);
            }
    }

    public static bool CanLevelUp(GameDataManager data, PlayerProfile player) => Open(player) && Missing(data, player) is null;

    /// <summary>What the next level still asks for, or null.</summary>
    static string? Missing(GameDataManager data, PlayerProfile player)
    {
        if (!data.Tycoon.Levels.TryGetValue(Level(player) + 1, out var next)) return "it is the last level";
        if (Of(player).Total < next.Fons) return $"{Of(player).Total} of {next.Fons} fons";
        return next.Tasks.Select(id => data.Tycoon.Tasks.GetValueOrDefault(id)).FirstOrDefault(t => t is null || Done(data, player, t) < t.Amount) is { } task ? $"task {task.Id}" : null;
    }

    /// <summary>Fons earned by any means, and quests that wait for a level.</summary>
    public static PlayerProfile Track(GameDataManager data, PlayerProfile before, PlayerProfile after, List<Outgoing> messages, Random random)
    {
        static long Money(PlayerProfile p) => (p.Items ?? []).Where(i => i.ItemId.Equals(Coin, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
        if (Money(after) - Money(before) is > 0 and var gain)
        {
            var tycoon = EventSystem.Of(after).Tycoon ?? Of(before);
            after = With(after, tycoon with { Total = Math.Max(tycoon.Total, Math.Min(tycoon.Total + gain * 2, data.Tycoon.MaxFons)), Rank = tycoon.Rank + gain });
            if (Level(after) >= 6) after = Add(after, TotalKey, gain); // task of level 7: fons earned from then on
            messages.Add(Fons(after));
        }
        after = HomeSystem.Track(data, before, after, messages);
        long points = Count(after, "CommonStaminaUsed"), spent = points - Count(before, "CommonStaminaUsed");
        foreach (var (type, amount, add) in spent > 0 ? new[] { ("COMMON_STAMINA_USED", spent, true), ("COMMON_STAMINA_TOTAL_USED", points, false) } : [])
            if (QuestSystem.Report(data, after, type, (int)Math.Min(int.MaxValue, amount), random, add: add) is { Player: { } counted } used)
            {
                after = counted;
                messages.AddRange(used.Messages);
            }
        if (QuestSystem.Report(data, after, "TYCOON_LEVEL", Level(after), random, add: false) is { Player: { } reported } step)
        {
            after = reported;
            messages.AddRange(step.Messages);
        }
        return after;
    }

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Random random)
    {
        if (channel != 4 || function != RequestFn) return null;
        int type = args.HottaMessage().Type;
        if (type != LevelUpRequest) return Outcome.Refuse($"tycoon message {type} is not known");
        if (!Open(player)) return Outcome.Refuse("the tycoon menu is locked");
        if (Missing(data, player) is { } why) return Outcome.Refuse($"tycoon level {Level(player) + 1}: {why}");
        var next = data.Tycoon.Levels[Level(player) + 1];
        if (RewardSystem.Resolve(data, next.DropId, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } rewards)
            return Outcome.Refuse($"tycoon level {next.Level}: unknown content {next.DropId}");
        return EventSystem.Give(data, player, With(player, Of(player) with { Level = next.Level }), rewards, $"tycoon level {next.Level}", after =>
        [
            OpActivitySystem.HottaMessage(ReplyFn, LevelUpReply, [Wrapper.Enum(0), Wrapper.Int32(next.Level), Wrapper.Names(next.Rights), Wrapper.Names([]), Wrapper.Name(next.Special.Length > 0 ? next.Special : "None")]),
            EventSystem.Property(Properties(data, after)),
        ]) is { Player: { } leveled } outcome ? StartQuests(data, outcome, leveled, next) : Outcome.Refuse("tycoon level not given");
    }

    static Outcome StartQuests(GameDataManager data, Outcome outcome, PlayerProfile player, TycoonLevel level)
    {
        var messages = outcome.Messages.ToList();
        foreach (string id in level.Quests) player = QuestSystem.StartNow(data, player, id, messages);
        return outcome with { Player = player, Messages = messages };
    }
}
