using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>
/// Stamina of the city ("CityStamina") and of the abnormal domains ("Stamina"), F-238. The first is filled every week and gives fons
/// for each point spent; the second grows with time and, once full, fills its reserve.
/// </summary>
internal static class CityStaminaSystem
{
    public const int RequestFn = 615, ReplyFn = 259;
    public const string City = "CityStamina", Domain = "Stamina";
    const int Query = 0, UseBack = 2, UsePotion = 3, UseCapital = 4, Reason = 86;

    static double Right(GameDataManager data, PlayerProfile player, string kind) => TycoonSystem.Rights(data, player)
        .Select(r => data.Tycoon.Additions.GetValueOrDefault(r)).Where(a => a.Kind == kind).Select(a => a.Value).DefaultIfEmpty(0).Max();
    public static int Max(GameDataManager data, PlayerProfile player, StaminaRule rule) =>
        rule.Name == City ? (int)(rule.Max * (1 + Right(data, player, "StaminaMax"))) + HomeSystem.ExtraStamina(data, player) : rule.Max;
    /// <summary>Points an activity takes: the tycoon rights raise them, and with them what they give.</summary>
    public static int CostOf(GameDataManager data, PlayerProfile player, int points) => (int)(points * (1 + Right(data, player, "StaminaConsume")));

    /// <summary>The stamina at this moment.</summary>
    public static PlayerStamina Now(GameDataManager data, PlayerProfile player, string name, DateTimeOffset now)
    {
        var rule = data.City.Stamina[name];
        int max = Max(data, player, rule);
        long time = now.ToUnixTimeSeconds(), week = ShopSystem.PeriodStart("Weekly", now), day = ShopSystem.PeriodStart("Daily", now);
        var s = EventSystem.Of(player).Staminas?.FirstOrDefault(x => x.Name == rule.Name) ?? new PlayerStamina(rule.Name, max, Max: max, Last: rule.Weekly ? week : time, Day: day);
        if (max > s.Max) s = s with { Value = s.Value + (rule.Weekly ? max - s.Max : 0), Max = max }; // a higher limit gives the difference
        if (s.Day < (rule.Weekly ? week : day)) s = s with { Day = rule.Weekly ? week : day, Bought = 0 };
        if (rule.Weekly)
        {
            if (s.Last >= week) return s;
            return s with { Back = Math.Min(rule.BackMax, s.Back + (int)(s.Value * rule.BackRate)), Value = Math.Max(s.Value, max), Last = week };
        }
        if (s.Value < max && rule.Interval > 0)
        {
            long points = Math.Min(max - s.Value, Math.Max(0, time - s.Last) / rule.Interval);
            s = s with { Value = s.Value + (int)points, Last = s.Last + points * rule.Interval };
            if (s.Value < max) return s with { BackLast = time };
            s = s with { BackLast = s.Last };
        }
        if (rule.BackInterval > 0)
        {
            long points = Math.Max(0, time - (s.BackLast == 0 ? time : s.BackLast)) / rule.BackInterval;
            s = s with { Back = (int)Math.Min(rule.BackMax, s.Back + points), BackLast = (s.BackLast == 0 ? time : s.BackLast) + points * rule.BackInterval };
        }
        return s with { Last = time };
    }

    static PlayerProfile With(PlayerProfile player, PlayerStamina stamina) => player with
    {
        Events = EventSystem.Of(player) with { Staminas = [.. (EventSystem.Of(player).Staminas ?? []).Where(s => s.Name != stamina.Name), stamina] },
    };

    /// <summary>Points that an item gives; they can go over the limit, as with a potion.</summary>
    public static PlayerProfile Give(GameDataManager data, PlayerProfile player, string name, int points, DateTimeOffset now, List<Outgoing> messages)
    {
        var s = Now(data, player, data.City.Stamina[name].Name, now);
        s = s with { Value = checked(s.Value + points) };
        messages.Add(State(s));
        return With(player, s);
    }

    static long Ticks(long unix) => ServerTime.LocalOfUnix(unix);

    public static StateRpc State(PlayerStamina s) => new(ReplyFn, w => w.Int32(0).Wrappers(Wrapper.Name(s.Name), new Wrapper(38, new Bytes().Text(s.Name)
        .Int(s.Value).Int(s.Max).Int(s.Consumed).Int(s.Back).Raw(BitConverter.GetBytes(Ticks(s.Last))).Raw(BitConverter.GetBytes(s.Name == City ? 0 : Ticks(s.BackLast)))
        .Raw(new byte[8]).Int(s.Bought).Int(0).Raw(new byte[1]).ToArray(), "FCommonStaminaSaveData")));

    /// <summary>
    /// Spends up to <paramref name="points"/> and gives what the table pays for them. An activity with less left spends what there is.
    /// </summary>
    public const string Used = "Stamina:";
    /// <summary>Points of one energy spent so far. The tables write its name with and without capitals.</summary>
    public static long Spent(PlayerProfile player, string name) =>
        (TycoonSystem.Of(player).Counts ?? new Dictionary<string, long>()).Where(c => c.Key.Equals(Used + name, StringComparison.OrdinalIgnoreCase)).Sum(c => c.Value);
    public static (PlayerProfile Player, int Spent, List<RewardSystem.Reward> Rewards) Consume(GameDataManager data, PlayerProfile player, string name, int points, DateTimeOffset now, List<Outgoing> messages)
    {
        var rule = data.City.Stamina[name];
        var s = Now(data, player, name, now);
        int spent = Math.Clamp(points, 0, s.Value);
        if (spent == 0) return (player, 0, []);
        s = s with { Value = s.Value - spent, Consumed = s.Consumed + spent, Last = !rule.Weekly && s.Value >= s.Max ? now.ToUnixTimeSeconds() : s.Last };
        player = With(player, s);
        messages.Add(State(s));
        player = TycoonSystem.Add(player, Used + name, spent); // tasks of the pass
        if (name != City) return (player, spent, []);
        return (TycoonSystem.Add(player, "CommonStaminaUsed", spent), spent, [.. rule.Exchange.Select(e => new RewardSystem.Reward(e.Item, e.Amount * spent))]);
    }

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, DateTimeOffset now)
    {
        if (channel != 4 || function != RequestFn) return null;
        int type = args.Int32();
        if (!args.Bool()) throw new InvalidDataException("The stamina request has no parameters.");
        var values = CombatSystem.ReadWrappers(args.Raw, args.Raw.Position + args.Left);
        string name = values.Count > 0 ? new Wrapper(values[0].Type, values[0].Data).Word : "";
        if (!data.City.Stamina.TryGetValue(name, out var rule)) return Outcome.Refuse($"stamina {name} is not known");
        var s = Now(data, player, rule.Name, now);
        long amount = values.Count > 1 ? new Wrapper(values[1].Type, values[1].Data).Number : 0;
        Outcome Changed(PlayerProfile after, string what)
        {
            var messages = new List<Outgoing>();
            ProgressionSystem.AddStacks(messages, player, after, Reason);
            messages.Add(State(Now(data, after, rule.Name, now)));
            return new Outcome(after, what, messages);
        }
        switch (type)
        {
            case Query:
                return new Outcome(With(player, s), $"stamina {s.Name} {s.Value}/{s.Max}", [State(s)]);
            case UseBack:
                if (amount < 1 || amount > s.Back) return Outcome.Refuse($"{amount} of {s.Back} points in reserve");
                return Changed(With(player, s with { Value = s.Value + (int)amount, Back = s.Back - (int)amount }), $"{amount} points of the reserve of {s.Name}");
            case UsePotion:
                if (amount is < 1 or > 999 || !data.Progression.Items.ContainsKey(rule.Potion)) return Outcome.Refuse($"{amount} {rule.Potion}");
                return RewardSystem.Spend(player, [new RewardSystem.Reward(rule.Potion, amount)]) is not { } drunk ? Outcome.Refuse($"not enough {rule.Potion}")
                    : Changed(With(drunk, s with { Value = s.Value + (int)amount * rule.CapitalPoints }), $"{amount} {rule.Potion}");
            case UseCapital:
                if (s.Bought >= rule.MaxCapital) return Outcome.Refuse($"{s.Name} was bought {s.Bought} times already");
                int price = rule.Prices.FirstOrDefault(p => s.Bought < p.Times).Price;
                return price <= 0 || RewardSystem.Spend(player, [new RewardSystem.Reward(rule.CapitalItem, price)]) is not { } paid ? Outcome.Poor($"not enough {rule.CapitalItem}")
                    : Changed(With(paid, s with { Value = s.Value + rule.CapitalPoints, Bought = s.Bought + 1 }), $"{rule.CapitalPoints} points of {s.Name} for {price} {rule.CapitalItem}");
            default: return Outcome.Refuse($"stamina request {type} is not known");
        }
    }
}
