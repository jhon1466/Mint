using System.Globalization;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.Gate;

namespace Mint.GameServer.Systems;

/// <summary>
/// Aquariums (F-248). Every hour the fish get hungry and gain or lose health by hunger, temperature and acidity. What passes while the
/// player is away counts too, up to a week at a time. Order, limits and factors were read in the game itself.
/// </summary>
internal static class AquariumSystem
{
    // ERoomMsgCToS and ERoomMsgSToC
    internal const int Put = 43, TakeOut = 44, Clear = 45, Acidity = 46, ChangeStyle = 47, Automatic = 48, Remove = 49, Ensure = 60;
    internal const int PutReply = 30, OutReply = 31, ClearReply = 32, StateReply = 34, ControllerReply = 35, StyleReply = 36, RemoveReply = 37;
    internal const int FoodNotice = 48, MostHealthNotice = 49, HealthNotice = 50, PlaceNotice = 66, TankNotice = 68;
    const int Reason = 0x82A, Hour = 3600, MostHours = 168;
    const string Basic = "fish_feed_basic_01", Luxury = "fish_feed_luxury_01", Controller = "temperature_controller";
    static readonly string[] Waters = ["weakly_acidic_water", "weakly_alkaline_water"]; // in the order of the list of the game
    const double NaturalPh = 7, Comfort = 10; // health of an hour with the right temperature, and with the right acidity

    static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static IReadOnlyList<PlayerTank> Tanks(PlayerProfile player) => HomeSystem.Of(player).Tanks ?? [];
    static PlayerProfile With(PlayerProfile player, IEnumerable<PlayerTank> tanks) => HomeSystem.With(player, HomeSystem.Of(player) with { Tanks = [.. tanks] });
    static PlayerProfile Replace(PlayerProfile player, PlayerTank old, PlayerTank tank) => With(player, Tanks(player).Select(t => ReferenceEquals(t, old) ? tank : t));
    static uint Key(PlayerTank t) => HomeTables.Id(t.Item, t.At[4], t.At[5], t.At[6]);
    static PlayerProfile Change(PlayerProfile player, uint serial, Func<PlayerItem, PlayerItem> change) =>
        player with { Items = [.. (player.Items ?? []).Select(i => i.Serial == serial ? change(i) : i)] };
    static FishKeeping? Needs(GameDataManager data, PlayerItem? fish) => fish is null ? null : data.Fishing.Fish.GetValueOrDefault(fish.ItemId)?.Keeping;

    // ---- fish -----------------------------------------------------------------------------------------------------

    static double Size(FishKeeping needs, float weight) => needs.Weight?.At(weight) ?? 1;
    /// <summary>A fish starts full and healthy.</summary>
    public static FishLife? Fresh(FishInfo fish, float weight) =>
        fish.Keeping is { } k && (float)(k.Health + k.HealthAdd * Size(k, weight)) is var most ? new FishLife(1, most, most) : null;
    /// <summary>Fish caught before the aquariums existed get their health.</summary>
    public static PlayerProfile Complete(GameDataManager data, PlayerProfile player) =>
        (player.Items ?? []).Any(i => i.Weight > 0 && i.Life is null && Needs(data, i) is not null)
            ? player with { Items = [.. player.Items!.Select(i => i.Weight > 0 && i.Life is null && data.Fishing.Fish.TryGetValue(i.ItemId, out var fish) ? i with { Life = Fresh(fish, i.Weight) } : i)] } : player;
    public static bool Swims(PlayerItem item) => item.Life is { At: not null };

    static IEnumerable<Outgoing> Moved(PlayerItem fish)
    {
        var at = fish.Life?.At is { Count: 10 } d ? new Place(d[0], d[1], d[2], d[3], d[4], d[5], d[6], d[7], d[8], d[9]) : new Place(0, 0, 0, 1, 0, 0, 0);
        return [new ItemNotice(TankNotice, fish, HomeSystem.Transform(at), Wrapper.Name(fish.Life?.Tank ?? "None")), new ItemNotice(PlaceNotice, fish, Wrapper.Int32(Swims(fish) ? 2 : 0))];
    }
    /// <summary>The fish are in the bag again.</summary>
    static PlayerProfile Free(PlayerProfile player, IEnumerable<uint> fish, List<Outgoing> messages)
    {
        foreach (uint serial in fish)
        {
            player = Change(player, serial, i => i with { Life = i.Life is { } life ? life with { Tank = "None", At = null } : null });
            if (player.Items!.FirstOrDefault(i => i.Serial == serial) is { } free) messages.AddRange(Moved(free));
        }
        return player;
    }

    // ---- records --------------------------------------------------------------------------------------------------

    public static List<RecordValue[]> Rows(PlayerProfile player) => [.. Tanks(player).Select(t => new RecordValue[]
    {
        RecordValue.Long(Key(t)), RecordValue.Wide(t.Item), RecordValue.Wide(HomeTables.Write(HomeSystem.At(t.At))), RecordValue.Long(t.Time), RecordValue.Single(t.Temperature), RecordValue.Single(t.Ph),
        RecordValue.Wide(string.Join('|', t.Fish.Select(s => player.Items?.FirstOrDefault(i => i.Serial == s)).OfType<PlayerItem>().Select(Text))), t.Style, t.Feed, t.Control,
    })];
    static string Text(PlayerItem fish) => string.Create(CultureInfo.InvariantCulture,
        $"{InventorySystem.StackSolt}-{fish.Serial}&{fish.Life?.Food ?? 0:F6}&{fish.Life?.MostHealth ?? 0:F6}&{fish.Life?.Health ?? 0:F6}");
    static uint? Serial(string text) => text.Split('-') is [var solt, var serial] && uint.TryParse(solt, out uint s) && s == InventorySystem.StackSolt && uint.TryParse(serial, out uint id) ? id : null;

    // ---- time -----------------------------------------------------------------------------------------------------

    /// <summary>Temperature of the rooms: Mint has no weather, so it is always that of a sunny day, and changes every hour.</summary>
    public static double Temperature(GameDataManager data, long time)
    {
        if (!data.Homes.Weather.TryGetValue("Sunny", out var weather) || weather.Ranges.Count == 0) return 20;
        long day = time / 86400;
        var random = new Random((int)day);
        int roll = random.Next(Math.Max(1, weather.Ranges.Sum(r => r.Weight)));
        var range = weather.Ranges[^1];
        foreach (var r in weather.Ranges) if ((roll -= r.Weight) < 0) { range = r; break; }
        double value = range.Min + random.NextDouble() * (range.Max - range.Min);
        for (long hour = day * 24; hour < time / Hour; hour++)
            value = Math.Clamp(value + (random.Next(2) == 0 ? -1 : 1) * (weather.StepMin + random.NextDouble() * (weather.StepMax - weather.StepMin)), weather.Min, weather.Max);
        return value;
    }

    static double Outside(double value, double low, double high) => value < low ? low - value : value > high ? value - high : 0;
    static double Harm(GameDataManager data, string curve, double distance) => distance <= 0 ? Comfort : data.Fishing.Curves.GetValueOrDefault(curve)?.At(distance) ?? 0;

    /// <summary>Everything that happened in the aquariums until now.</summary>
    public static PlayerProfile Live(GameDataManager data, PlayerProfile player, DateTimeOffset now, Random random, List<Outgoing> messages)
    {
        long time = now.ToUnixTimeSeconds();
        if (Tanks(player).All(t => time - t.Time < Hour)) return player;
        var start = player;
        float controller = HomeSystem.Of(player).Controller;
        var lives = (player.Items ?? []).Where(i => i.Life is not null).GroupBy(i => i.Serial).ToDictionary(g => g.Key, g => g.First());
        var spent = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        long Left(string item) => (start.Items ?? []).Where(i => Same(i.ItemId, item)).Sum(i => i.Amount) - spent.GetValueOrDefault(item);
        void Use(string item, long amount) => spent[item] = spent.GetValueOrDefault(item) + amount;
        var tanks = new List<PlayerTank>();
        foreach (var saved in Tanks(player))
        {
            var tank = saved;
            var fish = tank.Fish.Where(lives.ContainsKey).ToList();
            for (long hours = Math.Min(MostHours, (time - tank.Time) / Hour); hours > 0; hours--)
            {
                tank = tank with { Time = tank.Time + Hour };
                double heat = Temperature(data, tank.Time), ph = tank.Ph;
                var needs = fish.Select(s => Needs(data, lives[s])).OfType<FishKeeping>().ToList();
                if (tank.Control == 1 && controller <= 0 && Left(Controller) > 0 && data.Homes.ControllerLife > 0) { Use(Controller, 1); controller = data.Homes.ControllerLife; }
                if (tank.Control == 1 && controller > 0)
                {
                    if (needs.Count > 0)
                    {
                        var (least, most) = data.Homes.ControllerWear;
                        controller = (float)Math.Max(0, controller - (least + random.NextDouble() * (most - least) - Math.Abs(ph - NaturalPh) * data.Homes.ControllerPh));
                        double low = needs.Max(n => n.PhLow), high = needs.Min(n => n.PhHigh);
                        if (high >= low) ph = (low + high) / 2;
                    }
                }
                else ph = Math.Clamp(ph + (Math.Min(3, (int)(random.NextDouble() * 4)) - 2) * 0.05 * heat * 0.1, 4, 10);
                tank = tank with { Temperature = (float)heat, Ph = (float)ph };

                var alive = new List<uint>();
                foreach (uint serial in fish)
                {
                    var item = lives[serial];
                    if (Needs(data, item) is not { } n) continue;
                    double food = Math.Max(0, item.Life!.Food - n.Eats * (n.Digestion?.At(heat) ?? 1));
                    double health = item.Life.Health + Harm(data, "Fish_TempDamage", Outside(heat, n.Cold, n.Hot)) + Harm(data, "Fish_PhDamage", Outside(ph, n.PhLow, n.PhHigh))
                        + (data.Fishing.Curves.GetValueOrDefault("Fish_HungerDamage")?.At(food) ?? 0);
                    // A dead fish stays in the water until the player takes it out.
                    lives[serial] = item with { Life = item.Life with { Food = (float)food, Health = item.Life.Health <= 0 || health < 0 ? 0 : (float)Math.Min(item.Life.MostHealth, health) } };
                    if (lives[serial].Life!.Health > 0) alive.Add(serial);
                }
                if (tank.Feed != 1) continue;
                // The common food first, for those that are not choosy, and the good one for the rest.
                foreach (var (feed, all) in new[] { (Basic, false), (Luxury, true) })
                {
                    double eaten = 0, owned = Left(feed);
                    if (!data.Homes.Feeds.TryGetValue(feed, out double amount) || owned <= 0) continue;
                    foreach (uint serial in alive)
                    {
                        var item = lives[serial];
                        var n = Needs(data, item)!;
                        if (item.Life!.Food >= 1 || n.GreatFood && !all) continue;
                        double whole = Size(n, item.Weight) * amount, part = Math.Min(1 - item.Life.Food, whole > 0 ? (owned - eaten) / whole : 0);
                        if (part <= 0) break;
                        eaten += part * whole;
                        lives[serial] = item with { Life = item.Life with { Food = (float)Math.Min(1, item.Life.Food + part) } };
                    }
                    if (eaten > 0) Use(feed, Math.Min((long)owned, (long)Math.Ceiling(eaten - 1e-6)));
                }
            }
            tanks.Add(tank with { Fish = fish });
        }
        var paid = spent.Values.Any(v => v > 0) ? RewardSystem.Spend(player, [.. spent.Where(s => s.Value > 0).Select(s => new RewardSystem.Reward(s.Key, s.Value))]) ?? player : player;
        ProgressionSystem.AddStacks(messages, player, paid, Reason);
        var after = With(paid with { Items = [.. (paid.Items ?? []).Select(i => i.Life is not null && lives.TryGetValue(i.Serial, out var now) ? i with { Life = now.Life } : i)] }, tanks);
        if (HomeSystem.Of(after).Controller != controller) after = HomeSystem.With(after, HomeSystem.Of(after) with { Controller = controller });
        foreach (uint serial in tanks.SelectMany(t => t.Fish))
        {
            var item = lives[serial];
            messages.Add(new ItemNotice(FoodNotice, item, Wrapper.Float(item.Life!.Food)));
            messages.Add(new ItemNotice(HealthNotice, item, Wrapper.Float(item.Life.Health)));
        }
        messages.Add(HomeSystem.Reply(ControllerReply, Wrapper.Float(controller)));
        messages.Add(HomeSystem.Reply(StateReply));
        return after;
    }

    // ---- requests -------------------------------------------------------------------------------------------------

    /// <summary>An aquarium was put away or moved: <paramref name="to"/> is its new place, or null.</summary>
    public static PlayerProfile Relocate(PlayerProfile player, PlacedFurniture piece, IReadOnlyList<double>? to, List<Outgoing> messages)
    {
        if (Tanks(player).FirstOrDefault(t => Same(t.Room, piece.Room) && Same(t.Item, piece.Item) && Near(t.At, piece.At)) is not { } tank) return player;
        if (to is null) return Free(With(player, Tanks(player).Where(t => !ReferenceEquals(t, tank))), tank.Fish, messages);
        player = Replace(player, tank, tank with { At = to });
        foreach (uint serial in tank.Fish)
        {
            player = Change(player, serial, i => i with { Life = i.Life! with { At = to } });
            messages.AddRange(Moved(player.Items!.First(i => i.Serial == serial)));
        }
        return player;
    }
    static bool Near(IReadOnlyList<double> a, IReadOnlyList<double> b) => Math.Abs(a[4] - b[4]) + Math.Abs(a[5] - b[5]) + Math.Abs(a[6] - b[6]) < 3;

    public static bool Is(int type) => type is >= Put and <= Remove or Ensure;

    public static Outcome Handle(GameDataManager data, PlayerProfile player, int type, IReadOnlyList<Wrapper> values, string room, bool own, DateTimeOffset now, Random random)
    {
        var messages = new List<Outgoing>();
        var live = Live(data, player, now, random, messages);
        if (type == Remove)
        {
            if (Serial(HomeSystem.Word(values, 0)) is not { } gone || live.Items?.FirstOrDefault(i => i.Serial == gone) is not { } dead || Needs(data, dead) is null) return Outcome.Refuse("no such fish");
            var without = With(live with { Items = [.. live.Items!.Where(i => i.Serial != gone)] }, Tanks(live).Select(t => t with { Fish = [.. t.Fish.Where(s => s != gone)] }));
            ProgressionSystem.AddStacks(messages, live, without, Reason);
            messages.Add(HomeSystem.Reply(RemoveReply, [.. values]));
            return new Outcome(without, $"{dead.ItemId} taken out for good", messages);
        }

        string item = HomeSystem.Word(values, 0);
        double[] at = HomeSystem.Doubles(values, 1, 10);
        if (!own || HomeSystem.Find(live, room, item, [at[4], at[5], at[6]]) is not { } piece || data.Homes.Furniture.GetValueOrDefault(piece.Item)?.Kind != "EFishTank") return Outcome.Refuse($"no aquarium {item} there");
        if (Tanks(live).FirstOrDefault(t => Same(t.Room, room) && Same(t.Item, piece.Item) && Near(t.At, piece.At)) is not { } tank)
        {
            tank = new PlayerTank(room, piece.Item, piece.At, now.ToUnixTimeSeconds(), (float)Temperature(data, now.ToUnixTimeSeconds()), (float)NaturalPh, []);
            live = With(live, [.. Tanks(live), tank]);
        }
        switch (type)
        {
            case Ensure: return new Outcome(live, $"aquarium {tank.Item}", messages);
            case Put:
            {
                if (Serial(HomeSystem.Word(values, 2)) is not { } serial || live.Items?.FirstOrDefault(i => i.Serial == serial) is not { Locked: true } fish || Needs(data, fish) is null || Swims(fish))
                    return new Outcome(live, "fish that cannot go in the aquarium", [.. messages, HomeSystem.Notice("Cannt_Put_Fish!")]);
                var life = fish.Life ?? Fresh(data.Fishing.Fish[fish.ItemId], fish.Weight)!;
                var after = Replace(Change(live, serial, i => i with { Life = life with { Tank = tank.Item, At = tank.At } }), tank, tank with { Fish = [.. tank.Fish, serial] });
                messages.AddRange(Moved(after.Items!.First(i => i.Serial == serial)));
                messages.Add(HomeSystem.Reply(PutReply, [.. values]));
                return new Outcome(after, $"{fish.ItemId} in {tank.Item}", messages);
            }
            case TakeOut:
            {
                if (Serial(HomeSystem.Word(values, 2)) is not { } serial || !tank.Fish.Contains(serial)) return Outcome.Refuse("that fish is not in the aquarium");
                var after = Free(Replace(live, tank, tank with { Fish = [.. tank.Fish.Where(s => s != serial)] }), [serial], messages);
                messages.Add(HomeSystem.Reply(OutReply, [.. values]));
                return new Outcome(after, $"fish {serial} back in the bag", messages);
            }
            case Clear:
            {
                var after = Free(Replace(live, tank, tank with { Fish = [] }), tank.Fish, messages);
                messages.Add(HomeSystem.Reply(ClearReply, [.. values]));
                return new Outcome(after, $"{tank.Fish.Count} fish back in the bag", messages);
            }
            case Acidity:
            {
                int index = GachaSystem.Int(values, 2);
                float volume = values.Count > 3 && values[3] is { Type: 12, Data.Length: 4 } v ? BitConverter.ToSingle(v.Data) : 0;
                if (index is < 0 or > 1 || !float.IsFinite(volume) || volume <= 0 || !data.Homes.Waters.TryGetValue(Waters[index], out double effect)) return Outcome.Refuse("unknown water");
                if (RewardSystem.Spend(live, [new(Waters[index], 1)]) is not { } paid) return Outcome.Refuse($"{Waters[index]} is not in the bag");
                float ph = (float)Math.Clamp(tank.Ph + effect / volume, 0, 14);
                var after = Replace(paid, tank, tank with { Ph = ph });
                ProgressionSystem.AddStacks(messages, live, after, Reason);
                messages.Add(HomeSystem.Reply(StateReply));
                return new Outcome(after, $"acidity {ph:F2}", messages);
            }
            case ChangeStyle:
            {
                int style = GachaSystem.Int(values, 2);
                if (style is < 0 or > 1) return new Outcome(live, $"aquarium style {style}", [.. messages, HomeSystem.Reply(StyleReply, Wrapper.Bool(false))]);
                if (style == tank.Style) return new Outcome(live, $"aquarium style {style}", [.. messages, HomeSystem.Reply(StyleReply, Wrapper.Bool(true))]);
                var after = Free(Replace(live, tank, tank with { Style = style, Fish = [] }), tank.Fish, messages);
                messages.Add(HomeSystem.Reply(ClearReply, values[0], values[1]));
                messages.Add(HomeSystem.Reply(StyleReply, Wrapper.Bool(true)));
                return new Outcome(after, $"aquarium style {style}", messages);
            }
            case Automatic:
            {
                int feed = GachaSystem.Int(values, 2) == 1 ? 1 : 0, control = GachaSystem.Int(values, 3) == 1 ? 1 : 0;
                return new Outcome(Replace(live, tank, tank with { Feed = feed, Control = control }), $"aquarium by itself: food {feed}, controller {control}", messages);
            }
            default: return Outcome.Refuse($"aquarium message {type}");
        }
    }
}
