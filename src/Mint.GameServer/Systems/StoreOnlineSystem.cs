using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>
/// The store run by hand (F-251): customers come in waves, each wants one dish before losing patience, and dishes served in a row
/// give more. The game keeps the round in the server; the player only says what was picked and served. Times are those of the world clock.
/// </summary>
internal static class StoreOnlineSystem
{
    public const int FirstRequest = 30, LastRequest = 47, ReadyFn = 857;
    const int Reply = StoreSystem.ReplyFn, StarReason = 0x9E, AwardReason = 0x9F;
    const int Started = 0xF, Came = 0x10, Warned = 0x11, Waiting = 0x12, Ended = 0x13, CoffeeCup = 0x14, CoffeeCupDropped = 0x15, Served = 0x16, BreadFilled = 0x17,
        BreadPicked = 0x18, BreadMade = 0x19, CakeFilled = 0x1A, CakePicked = 0x1B, Left = 0x1C, Employees = 0x1D;
    const int UsedUp = 0, Got = 1, VisionGot = 2, DrivenAway = 3;
    const int CoffeeMaking = 1, AutoAttack = 2, Patience = 3, Tip = 4, Weight = 5, AddItem = 6, PriceUp = 7, ComboScore = 8, KeepCombo = 9, HammerSells = 10;
    const int Turnover = 1, DoubleHit = 2, TurnoverAndDoubleHit = 3, InTime = 4;
    static readonly string[] Bases = ["StoreOnline_BaseNone", "StoreOnline_Base_Toast", "StoreOnline_Base_Croissant", "StoreOnline_Base_Coffee", "StoreOnline_Base_Cake"];
    static readonly string[] Cups = ["StoreOnline_Coffee_Cup_None", "StoreOnline_Coffee_Hot", "StoreOnline_Coffee_Cold"];
    static readonly string[] Departures = ["E_Store_Online_Patience_Use_Up", "E_Store_Online_Get", "E_Store_Online_Vision_Get", "E_Store_Online_Drive_Away"];
    static readonly string[] Challenge = ["Online_Challenge_None", "Online_Challenge_Turnover", "Online_Challenge_Double_Hit", "Online_Challenge_Turnover_And_Double_Hit", "Online_Challenge_Finish_Turnover_In_Time"];
    const string Bread = "StoreOnline_Bread", Coffee = "StoreOnline_Coffee", Cake = "StoreOnline_Cake";
    /// <summary>Key of the last level played, kept with the counters.</summary>
    const string LastLevel = "OnlineLevel";
    const int Seats = 20, Refill = 3;

    internal sealed class Client
    {
        public int Seat, Level;
        public string Who = "", Dish = "";
        public double Until, Total;
        public bool Leaving, Ready;
    }

    /// <summary>A round; it is lost when the player leaves the game, as in the official server.</summary>
    internal sealed class Game(string brand, StoreOnlineLevel level, IReadOnlyList<StoreOnlineEmployee> effects, double now)
    {
        public string Brand => brand;
        public StoreOnlineLevel Level => level;
        public IReadOnlyList<StoreOnlineEmployee> Effects => effects;
        public double Started => now;
        public double Ends => now + level.Seconds;
        public bool InOrder = level.Waves.Count > 0 && level.Waves.All(w => w.Weight <= 0);
        public List<(string Id, double Weight)> Waves = [.. level.Waves];
        public string Wave = "None";
        public int Spawned, Refreshed, Total, Combo, Income, CoffeeUp, BreadUp, CakeUp, ComboUp;
        public double Next;
        public SortedSet<int> Free = [.. Enumerable.Range(0, Seats)];
        public List<Client> Clients = [];
        public int BreadType, Toast, Croissant, CupType, Milk, Cakes;
        public bool BreadReady = true, MilkOn, CoffeeReady = true, CakePicked, CakeReady = true, Over, Broken, Success, Paid;
        public List<int> Done = [];
        public StoreOnlineEmployee? Effect(int kind) => effects.FirstOrDefault(e => e.Effect == kind);
    }

    internal static string Draw(IReadOnlyList<(string Id, double Weight)> all, Random random)
    {
        double left = random.NextDouble() * all.Sum(a => a.Weight);
        foreach (var (id, weight) in all) if (weight > 0 && (left -= weight) < 0) return id;
        return all.Count > 0 ? all[^1].Id : "";
    }

    /// <summary>Challenges done in the levels: the stars of the player.</summary>
    public static int Stars(GameDataManager data, PlayerStore store) => data.Store.Sections.Values.Sum(s => Stars(s, store));
    static int Stars(StoreSection section, PlayerStore store) => section.Levels.Sum(l => store.Challenges.GetValueOrDefault(l)?.Count ?? 0);

    // --- requests

    public static (Outcome Outcome, Game? Game)? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Game? game, double now, Random random)
    {
        if (channel != 4) return null;
        var messages = new List<Outgoing>();
        if (function == ReadyFn)
        {
            string of = args.Name();
            int seat = args.Int32();
            if (game is null || game.Brand != of || game.Clients.FirstOrDefault(c => c.Seat == seat) is not { } client) return (Outcome.Refuse($"store {of} has no customer {seat}"), game);
            if (!client.Ready)
            {
                client.Ready = true;
                double patience = (data.Store.OnlineItems.GetValueOrDefault(client.Dish)?.Patience ?? 0) * (data.Store.Clients.TryGetValue(client.Who, out var kind) ? kind.Patience : 1);
                client.Total = patience * (1 + (game.Effect(Patience)?.Value ?? 0));
                client.Until = now + client.Total;
            }
            messages.Add(Message(Waiting, Wrapper.Name(of), Manager(game)));
            return (new Outcome(player, $"customer {seat} waits {client.Total:0.#} s", messages), game);
        }
        if (function != StoreSystem.RequestFn) return null;
        int start = args.Raw.Position;
        var (type, values) = args.HottaMessage();
        if (type is < FirstRequest or > LastRequest)
        {
            args.Raw.Position = start;
            return null;
        }
        string Word(int i) => i < values.Count ? values[i].Word is "None" ? "" : values[i].Word : throw new InvalidDataException($"store message {type} without value {i}");
        int Number(int i) => i < values.Count ? (int)values[i].Number : throw new InvalidDataException($"store message {type} without value {i}");
        (Outcome, Game?) Refuse(string why) => (Outcome.Refuse(why), game);
        (Outcome, Game?) Sent(string what) => (new Outcome(player, what, messages), game);

        switch (type)
        {
            case 30: return Start(data, player, Word(0), Number(1), now, random);
            case 41:
                if (game is null) return Refuse("no store is open");
                player = Finish(data, player, game, false, messages);
                return Sent($"store {game.Brand} closed with {game.Income}");
            case 45: return Award(data, player, Word(0), game, messages, random);
            case 46: return StarAward(data, player, Number(0), game, random);
            case 47:
            {
                var chosen = Chosen(values);
                if (chosen.Count > 3 || chosen.Any(c => c.Length > 0 && (!data.Store.OnlineEmployees.ContainsKey(c) || (player.Characters ?? []).All(x => x.CharacterId != c)))
                    || chosen.Where(c => c.Length > 0).GroupBy(c => c).Any(g => g.Count() > 1)) return Refuse($"employees {string.Join(",", chosen)} cannot help");
                player = StoreSystem.With(player, StoreSystem.Of(player) with { Online = chosen });
                messages.Add(Message(Employees, new Wrapper(36, List(chosen.Select((c, i) => (Id: c, i)).Where(c => c.Id.Length > 0).ToList(), c => new Bytes().Text(c.Id).Int(c.i)).ToArray(), "FStoreOnlineEmployeeData")));
                return Sent($"helpers of the store: {string.Join(",", chosen)}");
            }
        }

        if (game is null || game.Over || game.Brand != Word(0)) return Refuse($"store {(values.Count > 0 ? Word(0) : "")} is not open");
        var name = Wrapper.Name(game.Brand);
        switch (type)
        {
            case 31:
                if (Number(1) is 1 or 2) { game.Milk = Refill; game.MilkOn = true; }
                messages.Add(Message(CoffeeCup, name, CoffeeOf(game), Wrapper.Int32(Number(1))));
                return Sent("milk filled");
            case 32:
            {
                int cup = Number(1), old = game.CupType;
                if (cup is < 1 or > 2) return Refuse($"no cup {cup}");
                if (cup != old) { game.Milk = Math.Max(0, game.Milk - 1); game.CupType = cup; }
                messages.Add(Message(CoffeeCupDropped, name, CoffeeOf(game), Wrapper.Int32(old)));
                return Sent($"cup {cup}");
            }
            case 34:
                if (game.Toast > 0 && game.Croissant > 0) return Refuse("the bread is not over");
                (game.Toast, game.Croissant) = (Refill, Refill);
                messages.Add(Message(BreadFilled, GameData(game)));
                return Sent("bread filled");
            case 35:
            {
                int bread = Number(1), old = game.BreadType;
                if (bread is < 0 or > 2) return Refuse($"no bread {bread}");
                if (bread == old) return Refuse($"bread {bread} is there");
                (game.BreadType, game.BreadReady) = (bread, false);
                messages.Add(Message(BreadPicked, GameData(game), Wrapper.Enum(old)));
                return Sent($"bread {bread}");
            }
            case 36:
                if (game.BreadType == 0) return Refuse("no bread was picked");
                if (game.BreadType == 1) game.Toast = Math.Max(0, game.Toast - 1); else game.Croissant = Math.Max(0, game.Croissant - 1);
                game.BreadReady = true;
                messages.Add(Message(BreadMade, GameData(game), Wrapper.Bool(game.Effect(CoffeeMaking) is not null)));
                return Sent("bread made");
            case 38:
                if (game.Cakes > 0) return Refuse("the cakes are not over");
                game.Cakes = data.Store.Cakes;
                messages.Add(Message(CakeFilled, GameData(game)));
                return Sent("cakes filled");
            case 39:
                if (game.Cakes == 0) return Refuse("no cake is left");
                game.Cakes--;
                game.CakePicked = true;
                messages.Add(Message(CakePicked, GameData(game)));
                return Sent("cake picked");
            case 33 or 37 or 40:
                return Serve(data, game, Word(1), type switch { 33 => Coffee, 37 => Bread, _ => Cake }, now, random, messages) is { } why ? Refuse(why) : Sent($"{Word(1)}: {game.Income} so far, {game.Combo} in a row");
            case 42:
            {
                if (game.Clients.FirstOrDefault(c => c.Seat == Number(1)) is not { } gone) return Refuse($"no customer {Number(1)}");
                game.Clients.Remove(gone);
                game.Free.Add(gone.Seat);
                return Sent($"customer {gone.Seat} left");
            }
            case 43: return Hammer(data, game, now, messages) is { } reason ? Refuse(reason) : Sent($"hammer: {game.Income} so far");
            default: // 44: the helper looks for the vision by itself
                if (game.Effect(AutoAttack) is null || !game.Clients.Any(c => Vision(data, c) && c is { Ready: true, Leaving: false })) return Refuse("no vision to drive away");
                return Hammer(data, game, now, messages) is { } none ? Refuse(none) : Sent($"helper: {game.Income} so far");
        }
    }

    static bool Vision(GameDataManager data, Client client) => data.Store.Clients.TryGetValue(client.Who, out var kind) && kind.Vision;

    /// <summary>TArray of names or of FStoreOnlineEmployeeData {EmployeeID, ChildIndex}, up to three.</summary>
    static List<string> Chosen(IReadOnlyList<Wrapper> values)
    {
        var chosen = new List<string>();
        if (values.Count == 0) return chosen;
        if (values[0].Type != 36) return [.. values.Select(v => v.Word is "None" ? "" : v.Word)];
        using var r = new BinaryReader(new MemoryStream(values[0].Data));
        string Text() => System.Text.Encoding.UTF8.GetString(r.ReadBytes(r.ReadInt32())).TrimEnd('\0');
        int count = r.ReadInt32();
        if (count is < 0 or > 3) throw new InvalidDataException($"{count} helpers");
        for (int i = 0; i < count; i++)
        {
            string id = Text();
            int at = values[0].TypeName == "FName" ? i : r.ReadInt32();
            if (at is < 0 or > 2) throw new InvalidDataException($"helper in place {at}");
            while (chosen.Count <= at) chosen.Add("");
            chosen[at] = id == "None" ? "" : id;
        }
        return chosen;
    }

    static (Outcome, Game?) Start(GameDataManager data, PlayerProfile player, string brand, int number, double now, Random random)
    {
        var store = StoreSystem.Of(player);
        if (store.Brands.All(b => b.Id != brand)) return (Outcome.Refuse($"store {brand} is not open"), null);
        if (!data.Store.Online.TryGetValue(number, out var level)) return (Outcome.Refuse($"no level {number}"), null);
        var section = data.Store.Sections.Values.First(s => s.Levels.Contains(number));
        if (section.NeedsStars > 0 && data.Store.Sections.TryGetValue(section.NeedsSection, out var before) && Stars(before, store) < section.NeedsStars)
            return (Outcome.Refuse($"level {number} needs {section.NeedsStars} stars in section {section.NeedsSection}"), null);
        int at = section.Levels.ToList().IndexOf(number);
        if (at > 0 && !store.Challenges.ContainsKey(section.Levels[at - 1])) return (Outcome.Refuse($"level {number} comes after {section.Levels[at - 1]}"), null);
        if (!StoreSystem.Met(data, player, level.Unlock)) return (Outcome.Refuse($"level {number} asks for more"), null);
        // A helper counts only with its city ability high enough.
        var helpers = store.Online.Select(id => data.Store.OnlineEmployees.GetValueOrDefault(id)).OfType<StoreOnlineEmployee>()
            .Where(e => player.Characters?.FirstOrDefault(c => c.CharacterId == e.Id) is { } who && (e.Ability is "" or "None" || who.AbilityLevel(e.Ability) >= e.AbilityLevel)).ToList();
        var game = new Game(brand, level, helpers, now);
        var messages = new List<Outgoing> { Message(Started, Wrapper.Name(brand), GameData(game), Wrapper.Int32(1)) }; // 1 in the capture, with level 100
        player = StoreSystem.With(player, store with { Guide = new Dictionary<string, long>(store.Guide) { [LastLevel] = number } });
        Tick(data, player, game, now, random, messages);
        return (new Outcome(player, $"store {brand} open, level {number}", messages), game);
    }

    // --- the round

    /// <summary>What a second brings: customers who come, or leave tired, and the end.</summary>
    public static PlayerProfile Tick(GameDataManager data, PlayerProfile player, Game game, double now, Random random, List<Outgoing> messages)
    {
        if (game.Over) return player;
        if (now > game.Ends) return Finish(data, player, game, true, messages);
        bool last = game.Refreshed > game.Level.WaveLimit || game.Total >= game.Level.ClientLimit || (game.Refreshed > 0 && game.Waves.Count == 0 && game.Wave == "None");
        if (last && game.Clients.Count == 0) return Finish(data, player, game, true, messages);
        if (!last && now >= game.Next) Spawn(data, player, game, now, random, messages);

        var gone = new List<(Client, int, bool)>();
        int income = 0;
        foreach (var client in game.Clients.Where(c => c is { Ready: true, Leaving: false } && now >= c.Until))
        {
            client.Leaving = true;
            bool kept = game.Effect(KeepCombo) is not null;
            if (kept) { game.Combo++; income += Award(data, game); }
            else Break(game);
            gone.Add((client, UsedUp, kept));
        }
        if (gone.Count == 0) return player;
        AddIncome(game, income, now);
        messages.Add(Departed(game, gone, income));
        return game.Level.BreakEnds && game.Broken ? Finish(data, player, game, true, messages) : player;
    }

    static void Spawn(GameDataManager data, PlayerProfile player, Game game, double now, Random random, List<Outgoing> messages)
    {
        if (game.Free.Count == 0) return;
        if (game.Wave == "None" && !NextWave(data, game, now, random, messages)) return;
        if (!data.Store.Waves.TryGetValue(game.Wave, out var wave)) { game.Wave = "None"; return; }
        if (now < game.Next) return;
        if (wave.Clients > 0)
        {
            string pool = Draw(wave.Pools, random), menu = Draw(wave.Menus, random);
            string who = Draw(data.Store.Pools.GetValueOrDefault(pool) ?? [], random);
            var dishes = (data.Store.Menus.GetValueOrDefault(menu) ?? []).ToList();
            if (who.Length == 0 || dishes.Count == 0) { game.Wave = "None"; return; }
            var known = StoreSystem.Dishes(data, player);
            int LevelOf(string dish) => data.Store.Special.Contains(dish, StringComparer.OrdinalIgnoreCase) ? dishes.Select(d => known.GetValueOrDefault(d.Id, 1)).Max() : known.GetValueOrDefault(dish, 1);
            if (game.Effect(Weight) is { } heavier)
            {
                int best = Enumerable.Range(0, dishes.Count).MaxBy(i => Score(data, dishes[i].Id, LevelOf(dishes[i].Id)));
                dishes[best] = (dishes[best].Id, dishes[best].Weight + heavier.Value);
            }
            if (game.Effect(AddItem) is { Item.Length: > 0 } extra) dishes.Add((extra.Item, extra.Weight));
            string dish = Draw(dishes, random);
            var client = new Client { Seat = game.Free.Min, Who = who, Dish = dish, Level = LevelOf(dish) };
            game.Free.Remove(client.Seat);
            game.Clients.Add(client);
            game.Spawned++;
            game.Total++;
            messages.Add(Message(Came, Wrapper.Name(game.Brand), Wrapper.Int32(client.Seat), Manager(game)));
        }
        if (game.Spawned >= wave.Clients)
        {
            game.Wave = "None";
            NextWave(data, game, now, random, messages);
            game.Next = now + wave.Next;
        }
        else game.Next = now + wave.Every;
    }

    /// <summary>In the order of the level, or drawn when its waves have weights.</summary>
    static bool NextWave(GameDataManager data, Game game, double now, Random random, List<Outgoing> messages)
    {
        if (game.Waves.Count == 0) return false;
        string id = game.InOrder ? game.Waves[0].Id : Draw(game.Waves, random);
        game.Waves.RemoveAt(game.InOrder ? 0 : game.Waves.FindIndex(w => w.Id == id));
        (game.Wave, game.Spawned) = (id, 0);
        game.Refreshed++;
        if (data.Store.Waves.GetValueOrDefault(id)?.Warning == true) messages.Add(Message(Warned, Wrapper.Name(game.Brand), Wrapper.Bool(true)));
        return true;
    }

    static int Score(GameDataManager data, string dish, int level) => data.Store.OnlineItems.GetValueOrDefault(dish)?.Scores is { Count: > 0 } scores
        ? scores.TryGetValue(level, out int score) ? score : scores.Where(s => s.Key <= level).Select(s => s.Value).DefaultIfEmpty(0).Max() : 0;

    static void Break(Game game) => (game.Combo, game.Broken) = (0, true);
    static int Award(GameDataManager data, Game game) => game.Combo <= 0 || data.Store.Combo.Count == 0 ? 0 : data.Store.Combo.GetValueOrDefault(Math.Min(game.Combo, data.Store.Combo.Keys.Max()));
    static int ComboExtra(Game game) => game.Effect(ComboScore) is { } e ? (int)(e.Value * Math.Clamp(game.ComboUp, 0, e.Limit)) : 0;

    static void AddIncome(Game game, int amount, double now)
    {
        int income = game.Income + amount;
        if (income >= game.Level.Min)
        {
            game.Success = true;
            Reach(game, Turnover);
            if (game.Level.Challenges.FirstOrDefault(c => c.Type == InTime) is { } fast && now - game.Started <= fast.Seconds) Reach(game, InTime);
        }
        game.Income = Math.Clamp(income, 0, game.Level.Max);
        if (!game.Broken && game.Combo > 0) Reach(game, DoubleHit);
    }

    /// <summary>A round without a break only counts together with the turnover.</summary>
    static void Reach(Game game, int challenge)
    {
        if (challenge == DoubleHit) { if (!game.Done.Contains(Turnover)) return; challenge = TurnoverAndDoubleHit; }
        if (!game.Done.Contains(challenge)) game.Done.Add(challenge);
    }

    static string? Serve(GameDataManager data, Game game, string dish, string kind, double now, Random random, List<Outgoing> messages)
    {
        if (!data.Store.OnlineItems.TryGetValue(dish, out var item) || item.Kind != kind) return $"{dish} is not served there";
        bool special = data.Store.Special.Contains(dish, StringComparer.OrdinalIgnoreCase);
        int bread = Array.IndexOf(Bases, item.Base), cup = Array.IndexOf(Cups, item.Cup), oldBread = game.BreadType;
        bool wasReady = game.BreadReady;
        if (kind == Coffee && game.CupType == 0) return "no coffee is made";
        if (kind == Bread && !special && !game.BreadReady) return "the bread is not made";
        if (kind == Cake && !game.CakePicked) return "no cake was picked";
        bool right = kind == Coffee ? cup == game.CupType : kind == Cake || special || (bread == game.BreadType && game.BreadReady);
        var client = !right ? null : game.Clients.Where(c => c is { Ready: true, Leaving: false } && c.Until > now && c.Dish.Equals(dish, StringComparison.OrdinalIgnoreCase)).MinBy(c => c.Until);
        var gone = new List<(Client, int, bool)>();
        int income = 0;
        if (client is null) Break(game);
        else
        {
            int score = Score(data, dish, client.Level);
            bool vision = Vision(data, client);
            if (vision) Break(game);
            else
            {
                game.Combo++;
                game.ComboUp++;
                if (game.Effect(PriceUp) is { } up)
                {
                    int times = kind == Bread ? ++game.BreadUp : kind == Coffee ? ++game.CoffeeUp : ++game.CakeUp;
                    score += (int)(up.Value * (Math.Min(times, up.Limit) - 1));
                }
            }
            income = score + Award(data, game) + (int)(game.Effect(Tip)?.Value ?? 0) + (vision ? 0 : ComboExtra(game));
            client.Leaving = true;
            gone.Add((client, vision ? VisionGot : Got, true));
        }
        AddIncome(game, income, now);
        switch (kind)
        {
            case Coffee: (game.CupType, game.MilkOn, game.CoffeeReady) = (0, false, true); break;
            case Bread: (game.BreadType, game.BreadReady) = (0, false); break;
            default: game.CakePicked = false; break;
        }
        messages.Add(Message(Served, Wrapper.Enum(kind == Bread ? 1 : kind == Coffee ? 2 : 3), GameData(game), Wrapper.Bool(client is not null), Wrapper.Name(dish), Wrapper.Int32(income),
            Gone(game, gone), Wrapper.Enum(oldBread), Wrapper.Bool(wasReady)));
        if (gone.Count > 0) messages.Add(Departed(game, gone, income));
        return null;
    }

    /// <summary>The hammer drives a vision away; with none, it scares the first customer.</summary>
    static string? Hammer(GameDataManager data, Game game, double now, List<Outgoing> messages)
    {
        var waiting = game.Clients.Where(c => c is { Ready: true, Leaving: false }).ToList();
        if (waiting.Count == 0) return "nobody to hit";
        var target = waiting.FirstOrDefault(c => Vision(data, c));
        int income = 0;
        bool earned = true;
        if (target is not null)
        {
            game.Combo++;
            game.ComboUp++;
            income = data.Store.Hammer + Award(data, game) + ComboExtra(game);
        }
        else
        {
            target = waiting[0];
            if (game.Effect(KeepCombo) is not null) { game.Combo++; game.ComboUp++; income = Award(data, game); }
            else { Break(game); earned = false; }
            if (game.Effect(HammerSells) is { } sells) { income += (int)(Score(data, target.Dish, target.Level) * sells.Value); earned = true; }
        }
        target.Leaving = true;
        AddIncome(game, income, now);
        messages.Add(Departed(game, [(target, DrivenAway, earned)], income));
        return null;
    }

    static PlayerProfile Finish(GameDataManager data, PlayerProfile player, Game game, bool complete, List<Outgoing> messages)
    {
        if (game.Over) return player;
        if (!game.Broken && game.Combo > 0 && complete) Reach(game, DoubleHit);
        game.Done.Sort();
        var store = StoreSystem.Of(player);
        // One star lets the next level start.
        if (game.Done.Count > 0)
            store = store with
            {
                Challenges = new Dictionary<int, IReadOnlyList<int>>(store.Challenges) { [game.Level.Id] = [.. (store.Challenges.GetValueOrDefault(game.Level.Id) ?? []).Union(game.Done).Order()] },
            };
        messages.Add(Message(Ended, GameData(game), Wrapper.Int32(1), new Wrapper(36, [.. BitConverter.GetBytes(game.Done.Count), .. game.Done.Select(d => (byte)d)], "uint8")));
        game.Over = true;
        if (game.Success)
        {
            store = StoreSystem.Count(store, "StoreBrandOnlinePassage");
            if (game.Done.Contains(TurnoverAndDoubleHit)) store = StoreSystem.Count(store, "StoreBrandOnlinePassageWithFullCombo");
            if (store.Online.Any(o => o.Length > 0)) store = StoreSystem.Count(store, "EquipEmployeePassage");
        }
        store = StoreSystem.AtLeast(store, "SingleStoreBrandOnlineHighestMoney", game.Income);
        player = StoreSystem.With(player, store);
        messages.Add(EventSystem.Property(Challenges(store)));
        messages.Add(StoreSystem.Guide(data, player));
        return player;
    }

    /// <summary>City stamina turns into fons, for each star of the round; once.</summary>
    static (Outcome, Game?) Award(GameDataManager data, PlayerProfile player, string brand, Game? game, List<Outgoing> messages, Random random)
    {
        if (game is not { Over: true, Success: true, Paid: false } || game.Brand != brand) return (Outcome.Refuse("no round to pay"), game);
        int points = game.Level.Challenges.Where(c => game.Done.Contains(c.Type)).Sum(c => c.Stamina);
        if (points <= 0) return (Outcome.Refuse("the round has no stars"), game);
        var (after, spent, rewards) = CityStaminaSystem.Consume(data, player, data.Store.Stamina, points, DateTimeOffset.UtcNow, messages);
        if (spent <= 0) return (Outcome.Refuse("no city stamina is left"), game);
        after = RewardSystem.Apply(data, after, rewards);
        game.Paid = true;
        messages.Add(ProgressionSystem.Popup(rewards));
        ProgressionSystem.AddStacks(messages, player, after, AwardReason);
        messages.Add(StoreSystem.Guide(data, after));
        return (new Outcome(after, $"round of store {brand}: {spent} stamina, {string.Join(", ", rewards.Select(r => $"{r.ItemId} x{r.Amount}"))}", messages), game);
    }

    static (Outcome, Game?) StarAward(GameDataManager data, PlayerProfile player, int number, Game? game, Random random)
    {
        var store = StoreSystem.Of(player);
        if (!data.Store.Sections.TryGetValue(number, out var section)) return (Outcome.Refuse($"no section {number}"), game);
        int stars = Stars(section, store), bits = store.Stars.GetValueOrDefault(number);
        var rewards = new List<RewardSystem.Reward>();
        for (int i = 0; i < section.Awards.Count; i++)
        {
            if (stars < section.Awards[i].Stars || (bits >> i & 1) != 0) continue;
            if (RewardSystem.Resolve(data, section.Awards[i].Drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } content) return (Outcome.Refuse($"unknown content {section.Awards[i].Drop}"), game);
            rewards.AddRange(content);
            bits |= 1 << i;
        }
        if (rewards.Count == 0) return (Outcome.Refuse($"section {number} has nothing to pay with {stars} stars"), game);
        rewards = [.. rewards.GroupBy(r => r.ItemId, StringComparer.OrdinalIgnoreCase).Select(g => new RewardSystem.Reward(g.Key, g.Sum(r => r.Amount)))];
        store = store with { Stars = new Dictionary<int, int>(store.Stars) { [number] = bits } };
        var after = RewardSystem.Apply(data, StoreSystem.With(player, store), rewards);
        var messages = new List<Outgoing> { ProgressionSystem.Popup(rewards) };
        ExplorationSystem.AddRoleExp(data, messages, player, after);
        ProgressionSystem.AddStacks(messages, player, after, StarReason);
        messages.Add(EventSystem.Property(Received(store)));
        return (new Outcome(after, $"{stars} stars of section {number} paid", messages), game);
    }

    // --- formats

    static StateRpc Message(int type, params Wrapper[] values) => OpActivitySystem.HottaMessage(Reply, type, values);
    static StateRpc Departed(Game game, List<(Client, int, bool)> gone, int income) => Message(Left, Gone(game, gone), GameData(game), Wrapper.Bool(true), Wrapper.Int32(income));

    static Bytes Flag(bool value) => new Bytes().Byte(value ? (byte)1 : (byte)0);
    static Bytes Decimal(this Bytes b, string name, double value) => b.Tag(name, new Bytes().Float((float)value), "FloatProperty", 0);
    static Bytes Chosen(this Bytes b, string name, string type, string value) => b.Tag(name, new Bytes().Text(value), "ByteProperty", 1, type, 1, "/Script/HTGame", 0);
    static Bytes Ints(this Bytes b, string name, IEnumerable<int> values) => b.Tag(name, List([.. values], v => new Bytes().Int(v)), "ArrayProperty", 1, "IntProperty", 0);
    static Bytes List<T>(IReadOnlyList<T> values, Func<T, Bytes> write) => values.Aggregate(new Bytes().Int(values.Count), (b, v) => b.Append(write(v)));

    static Bytes Write(Client c) => new Bytes().Number("WaveIndex", c.Seat).Name("SpawnNPCID", c.Who).Name("MenuID", c.Dish).Number("MenuLevel", c.Level)
        .Decimal("PatienceEndTime", c.Until).Decimal("TotalPatienceTime", c.Total).Flag("bWaitForDestroy", c.Leaving).Flag("bClientReady", c.Ready).Text("None");
    static IReadOnlyList<int> Taken(Game game) => [.. game.Clients.Select(c => c.Seat)];

    static Wrapper Manager(Game game) => new(38, new Bytes().Append(List([.. game.Free], v => new Bytes().Int(v))).Append(List(Taken(game), v => new Bytes().Int(v)))
        .Append(List(game.Clients, Write)).ToArray(), "FStoreBrandNPCWaveManager");

    static Wrapper CoffeeOf(Game game) => new(38, new Bytes().Text(Cups[game.CupType]).Append(Flag(game.MilkOn)).Int(game.Milk).Append(Flag(game.CoffeeReady)).ToArray(), "FStoreOnlineCoffeeData");

    static Wrapper GameData(Game g) => new(38, new Bytes().Text(g.Brand).Append(Flag(g.InOrder))
        .Append(List(g.Waves, w => new Bytes().Name("ID", w.Id).Decimal("Weight", w.Weight).Text("None")))
        .Text(g.Wave).Int(g.Spawned).Int(g.Refreshed).Float((float)g.Next).Int(g.Combo).Float((float)g.Ends)
        .Ints("CandidateWaves", g.Free).Ints("SelectedWaves", Taken(g)).Structs("NPCWaveDatas", "StoreBrandNPCWaveData", g.Clients, Write).Text("None")
        .Chosen("OnlineBaseType", "EStoreOnlineBaseType", Bases[g.BreadType]).Number("RemainToastCount", g.Toast).Number("RemainCroissantCount", g.Croissant).Flag("bIsExistMakeItem", g.BreadReady).Text("None")
        .Chosen("CoffeeCupType", "EStoreOnlineCoffeeCupType", Cups[g.CupType]).Flag("bIsSelectYY", g.MilkOn).Number("RemainCoffeeYYCount", g.Milk).Flag("bIsExistMakeItem", g.CoffeeReady).Text("None")
        .Chosen("OnlineBaseType", "EStoreOnlineBaseType", Bases[4]).Number("RemainCakeCount", g.Cakes).Flag("bIsSelectCake", g.CakePicked).Flag("bIsExistMakeItem", g.CakeReady).Text("None")
        .Int(g.Income).Append(Flag(g.Over)).Int(g.CoffeeUp).Int(g.BreadUp).Int(g.CakeUp).Int(g.ComboUp).Text(g.Level.Id.ToString()).Append(Flag(g.Broken))
        .Append(List(g.Done, d => new Bytes().Text(Challenge[d]))).Append(Flag(g.Success)).ToArray(), "FStoreBrandOnlineGameData");

    static Wrapper Gone(Game game, List<(Client Client, int Why, bool Paid)> gone) => new(36, List(gone, x => new Bytes().Name("StoreBrandID", game.Brand)
        .Struct("NPCWaveData", "StoreBrandNPCWaveData", Write(x.Client)).Chosen("OnlineClientDestoryType", "EStoreOnlineClientDestoryType", Departures[x.Why]).Flag("bIsIncome", x.Paid).Text("None")).ToArray(),
        "FStoreOnlineClientDestory");

    // --- login

    /// <summary>FOnlineChallengeData {CurChallengeLevel, [{level, [challenge, 3 bits]}], [{employee, place}]}.</summary>
    public static (string, Action<BitWriter>) Challenges(PlayerStore store) => ("OnlineChallengeData", w =>
    {
        w.WriteInt32((int)store.Guide.GetValueOrDefault(LastLevel, 1));
        w.WriteUInt16((ushort)store.Challenges.Count);
        foreach (var (level, done) in store.Challenges.OrderBy(c => c.Key))
        {
            w.WriteInt32(level);
            w.WriteUInt16((ushort)done.Count);
            foreach (int challenge in done) for (int bit = 0; bit < 3; bit++) w.WriteBit((challenge >> bit & 1) != 0);
        }
        var helpers = store.Online.Select((id, i) => (id, i)).Where(h => h.id.Length > 0).ToList();
        w.WriteUInt16((ushort)helpers.Count);
        foreach (var (id, i) in helpers) { RpcWriter.RawName(w, id); w.WriteInt32(i); }
    });

    public static (string, Action<BitWriter>) Received(PlayerStore store) => ("OnlineSectionAwardReceiveData", w =>
    {
        w.WriteUInt16((ushort)store.Stars.Count);
        foreach (var (section, bits) in store.Stars.OrderBy(s => s.Key)) { w.WriteInt32(section); w.WriteInt32(bits); }
    });
}
