using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Daily tasks and activity (F-167): DT_AdventureManualDailyQuest and DT_AdventureManualDailyRewards. The day starts at 5:00 (F-356).
/// The bank robbery (RobBankSettle) is the only one that Mint lacks.
/// </summary>
internal static class DailySystem
{
    public const int SubmitFn = 861, RewardFn = 681, ClientActivationFn = 401, ClientRecordFn = 422;
    const int Reason = 86, TypeDaily = 2, RefreshDaily = 1;

    public static PlayerDaily Today(PlayerProfile player, DateTimeOffset now)
    {
        long day = ShopSystem.PeriodStart("Daily", now);
        return player.Daily is { } saved && saved.Day == day ? saved : new PlayerDaily(day);
    }

    static int Done(PlayerDaily today, DailyTask task) =>
        task.Objective == "DailySign" ? task.Amount : Math.Min(task.Amount, today.Progress?.GetValueOrDefault(task.Id) ?? 0);

    static PlayerProfile Add(GameDataManager data, PlayerProfile player, DateTimeOffset now, Func<DailyTask, int> gain)
    {
        var today = Today(player, now);
        var progress = new Dictionary<string, int>(today.Progress ?? []);
        bool changed = false;
        foreach (var task in data.World.DailyTasks)
        {
            int had = Done(today, task), n = gain(task);
            if (n <= 0 || had >= task.Amount) continue;
            progress[task.Id] = Math.Min(task.Amount, had + n);
            changed = true;
        }
        return changed ? player with { Daily = today with { Progress = progress } } : player;
    }

    public static PlayerProfile Defeated(GameDataManager data, PlayerProfile player, int count, DateTimeOffset now) =>
        Add(data, player, now, task => task.Objective == "Kill" ? count : 0);

    /// <summary>An ability that a task asks for by its tag.</summary>
    public static PlayerProfile Used(GameDataManager data, PlayerProfile player, string tag, DateTimeOffset now) =>
        Add(data, player, now, task => task.Objective == "AbilityUsed" && task.Target.Equals(tag, StringComparison.OrdinalIgnoreCase) ? 1 : 0);

    /// <summary>What a change of the account means for the tasks: money and energy spent, gifts and Forks upgraded.</summary>
    public static PlayerProfile Track(GameDataManager data, PlayerProfile before, PlayerProfile after, DateTimeOffset now)
    {
        long Amount(PlayerProfile p, string id) => (p.Items ?? []).Where(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
        bool forkUp = (after.Forks ?? []).Any(f => (before.Forks ?? []).Any(b => b.Serial == f.Serial && b.Level < f.Level));
        return Add(data, after, now, task => task.Objective switch
        {
            "ItemInBag" when Amount(after, task.Target) < Amount(before, task.Target) => 1,
            "CommonStaminaUsed" => (int)Math.Clamp(CityStaminaSystem.Spent(after, task.Target) - CityStaminaSystem.Spent(before, task.Target), 0, int.MaxValue),
            "SendGift" => (int)Math.Clamp(LikeabilitySystem.Given(after) - LikeabilitySystem.Given(before), 0, int.MaxValue),
            "StoreBrandIncomeCount" when StoreSystem.Collections(after) > StoreSystem.Collections(before) => 1,
            "ItemLevel" when task.Target == "NOTIFY_CHARACTER_FORK" && forkUp => 1,
            _ => 0,
        });
    }

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, DateTimeOffset now)
    {
        if (channel != 4 || function is not (SubmitFn or RewardFn)) return null;
        var today = Today(player, now);
        var messages = new List<Outgoing>();
        if (function == SubmitFn)
        {
            var ready = data.World.DailyTasks.Where(t => Done(today, t) >= t.Amount && today.Claimed?.Contains(t.Id) != true).ToList();
            if (ready.Count == 0) return Outcome.Refuse("no daily task to hand in");
            int activation = today.Activation;
            foreach (var task in ready)
            {
                messages.Add(Activation(activation, activation + task.Activation));
                activation += task.Activation;
            }
            return new Outcome(player with { Daily = today with { Activation = activation, Claimed = [.. today.Claimed ?? [], .. ready.Select(t => t.Id)] } },
                $"daily tasks {string.Join(", ", ready.Select(t => t.Id))}: activity {today.Activation} -> {activation}", messages);
        }

        // One request pays every tier up to the index that the account has reached and not been paid.
        int index = args.Int32();
        var tiers = data.World.ActivityTiers.Where(t => t.Index <= index && t.Activation <= today.Activation && (today.Rewards >> t.Index & 1) == 0).ToList();
        if (tiers.Count == 0) return Outcome.Refuse($"activity {today.Activation}: no reward up to tier {index}");
        int record = tiers.Aggregate(today.Rewards, (mask, t) => mask | 1 << t.Index);
        var rewards = tiers.SelectMany(t => t.Awards).GroupBy(a => a.ItemId, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RewardSystem.Reward(g.Key, g.Sum(a => (long)a.Amount))).ToList();
        var paid = RewardSystem.Apply(data, player, rewards) with { Daily = today with { Rewards = record } };
        messages.Add(Record(record));
        ExplorationSystem.AddRoleExp(data, messages, player, paid);
        ProgressionSystem.AddStacks(messages, player, paid, Reason);
        messages.Add(ProgressionSystem.Popup(rewards));
        return new Outcome(paid, $"activity rewards {string.Join(", ", tiers.Select(t => t.Activation))}", messages);
    }

    /// <summary>Something to hand in or an activity tier to claim.</summary>
    public static bool HasRewards(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        var today = Today(player, now);
        return data.World.DailyTasks.Any(t => Done(today, t) >= t.Amount && today.Claimed?.Contains(t.Id) != true) ||
            data.World.ActivityTiers.Any(t => t.Activation <= today.Activation && (today.Rewards >> t.Index & 1) == 0);
    }

    public static StateRpc Activation(int before, int after) => new(ClientActivationFn, w => w.Int32(before).Int32(after));
    public static StateRpc Record(int mask) => new(ClientRecordFn, w => w.Int32(mask));

    /// <summary>[id, progress, amount, state 1 open / 2 done / 3 handed in, type, refresh].</summary>
    public static IEnumerable<(string Id, int Done, int Amount, int State, int Type, int Refresh)> Rows(PlayerProfile player, GameDataManager data, DateTimeOffset now)
    {
        var today = Today(player, now);
        return data.World.DailyTasks.Select(t => (t.Id, Done(today, t), t.Amount,
            today.Claimed?.Contains(t.Id) == true ? 3 : Done(today, t) >= t.Amount ? 2 : 1, TypeDaily, RefreshDaily));
    }
}
