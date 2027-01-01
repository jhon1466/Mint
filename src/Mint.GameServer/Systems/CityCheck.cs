using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Checks of the city systems (T-54), without the game.</summary>
internal static class CityCheck
{
    /// <summary>Client_Tycoon_RPC of the captures of 27/12: [total, 0, ranking], and the bits sent.</summary>
    static readonly (long Total, long Rank, string Hex)[] Official =
    [
        (130000, 65000, "07000e10000000a0f70300000000000e1000000000000000000000000e10000000d0fb01000000000000000000"),
        (140000, 70000, "07000e10000000c0450400000000000e1000000000000000000000000e10000000e02202000000000000000000"),
        (7168228, 4778594, "07000e10000000c8c1da00000000000e1000000000000000000000000e10000000c4d491000000000000000000"),
    ];

    /// <summary>ServerSetCityEventPlayingState of one whole event: approach, fight, last enemy down, departure.</summary>
    static readonly (int Bits, string Hex)[] Event =
    [
        (355, "c3fe55700000000ca5d1e515d995b9d17d1d85c991d5857d59517dc1c0cc7cc1c0cc0000000000980000000000"),
        (355, "c3fe55700000000ca5d1e515d995b9d17d1d85c991d5857d59517dc1c0cc7cc1c0cc0000000000a80000000000"),
        (659, "23ff55700000000ca5d1e515d995b9d17d1d85c991d5857d59517dc1c0cc7cc1c0cc000000000028080000006008010000a8c1219229aa89c1a1b989b9b931c20912ba21b289a9c919c2c909a2c109c2190200"),
        (355, "23ff55700000000ca5d1e515d995b9d17d1d85c991d5857d59517dc1c0cc7cc1c0cc0000000000180000000000"),
    ];
    /// <summary>ClientCommonStaminaRPC with the city stamina of the capture.</summary>
    const string OfficialStamina = "0a0000003c40000000300000000ca5d1e54dd185b5a5b9850198b8000000301a7a6b6b7b739ba20b6b4b730b9b0ab32b230aa30b03000000000802000060000000184aa3cb9ba20b6b4b730b034006000040060000a8040000900c0000800733baec2ff5460000000000000000000000000000000000000000000000000000";

    static RpcReader Read(Action<BitWriter> write)
    {
        var w = new BitWriter();
        write(w);
        return new RpcReader(new BitReader(w.ToRawBytes()), w.Position);
    }

    public static void Run(GameDataManager data, Action<bool, string> expect)
    {
        var random = new Random(1);
        PlayerProfile Player(params string[] quests) => new PlayerProfile(1, 1, "0,0,0|0,0,0|1,1,1", "/Game/X.X_C") with
        {
            CompletedQuests = [.. quests], RoleLevel = 20, Characters = [new("1051")], Items = [], Forks = [],
        };
        Outcome Settle(PlayerProfile before, Outcome o) => AccountSystem.AfterChange(data, before, o, random);
        PlayerProfile Earn(PlayerProfile p, long fons) => Settle(p, new Outcome(RewardSystem.Apply(data, p, [new RewardSystem.Reward("fons", fons)]), "", [])).Player!;

        // --- tycoon
        foreach (var (total, rank, hex) in Official)
        {
            var w = new BitWriter();
            var p = Player() with { Events = new PlayerEvents(Tycoon: new PlayerTycoon(20, total, rank)) };
            TycoonSystem.Fons(p).Args(new RpcWriter(w));
            expect(w.Position == 393 && Convert.ToHexString(w.ToRawBytes()).StartsWith(hex[..^2], StringComparison.OrdinalIgnoreCase), $"tycoon fons message {total}: {w.Position} bits {Convert.ToHexString(w.ToRawBytes())}");
        }
        foreach (var level in data.Tycoon.Levels.Values)
        {
            expect(level.Tasks.All(data.Tycoon.Tasks.ContainsKey), $"tasks of tycoon level {level.Level}");
            expect(level.Level == 1 || RewardSystem.Resolve(data, level.DropId, 20, 1, random) is { Count: > 0 }, $"reward of tycoon level {level.Level}: {level.DropId}");
        }
        Action<BitWriter> levelUp = w => OpActivitySystem.HottaMessage(TycoonSystem.RequestFn, 120, Wrapper.Enum(0)).Args(new RpcWriter(w));
        Outcome Up(PlayerProfile p) => TycoonSystem.Handle(data, p, 4, TycoonSystem.RequestFn, Read(levelUp), random)!;
        var me = Earn(Player("B110004"), 22749);
        expect(TycoonSystem.Of(me) is { Total: 45498, Rank: 22749 } && !TycoonSystem.CanLevelUp(data, me), "fons count twice");
        me = Earn(me, 1);
        expect(!TycoonSystem.CanLevelUp(data, me) && Up(me).Player is null, "level 2 without its quest");
        me = me with { CompletedQuests = [.. me.CompletedQuests!, "B110011"] };
        expect(TycoonSystem.CanLevelUp(data, me) && RedPointSystem.Marks(data, me, DateTimeOffset.UtcNow).Any(m => m.Type == "Redpoint.Menu.Tycoon.LevelUp"), "level 2 ready, with its mark");
        expect(Up(me with { CompletedQuests = ["B110011"] }).Player is null, "level up with the menu locked");
        var up = Up(me);
        expect(up.Player is not null, $"level 2: {up.Description}");
        if (up.Player is null) return;
        up = Settle(me, up);
        var two = up.Player!;
        expect(TycoonSystem.Level(two) == 2 && TycoonSystem.Rights(data, two).SequenceEqual(["MyVehicle", "Race"]) &&
            (two.Items ?? []).Any(i => i.ItemId.Equals("Annulith", StringComparison.OrdinalIgnoreCase)), "level 2: rights and reward");
        expect(FunctionUnlockSystem.UnlockedFunctions(data, two).Contains("MyVehicle") && !FunctionUnlockSystem.UnlockedFunctions(data, me).Contains("MyVehicle") &&
            up.Messages.OfType<StateRpc>().Any(m => m.Function == FunctionUnlockSystem.ClientFunctionUnlockFn), "level 2 opens the garage at once");
        expect((two.Quests ?? []).Any(q => q.QuestId == "B110020") || data.World.Quests.GetValueOrDefault("B110020") is null, $"level 2 starts its quest: {string.Join(" ", (two.Quests ?? []).Select(q => q.QuestId))}");
        expect(Up(two).Player is null, "level 3 is not given twice");
        expect(TycoonSystem.Rows(data, two).Single(r => r.Id == "TY1002").State == 3 && TycoonSystem.Rows(data, two).Single(r => r.Id == "TY1004").State == 1, "state of the tasks");
        var spent = Settle(two, new Outcome(two with { Items = [.. two.Items!.Select(i => i.ItemId.Equals("fons", StringComparison.OrdinalIgnoreCase) ? i with { Amount = 0 } : i)] }, "", [])).Player!;
        expect(TycoonSystem.Of(spent).Total == TycoonSystem.Of(two).Total, "spending keeps the total");
        Plans(data, expect, Player("B110004"), Settle);
        CityStamina(data, expect, q => Player(q), Settle);
        Taxi(data, expect, Player([]));
        Orders(data, expect, Player([]));
        Tasks(data, expect, Player([]));
        Fishing(data, expect, Player([]));
        NetFish(data, Player([]), expect);
        Stores(data, Player([]), expect);
        Races(data, Player([]), expect);
        CloneCheck.Run(data, Player([]), expect);
        AbyssCheck.Run(data, Player([]), expect);
        CounterCheck.Run(data, Player([]), expect);
        PukalandCheck.Run(data, Player([]), expect);
        ItemUseCheck.Run(data, Player([]), expect);
        Kept(data, expect);
        expect(TycoonSystem.Of(Player() with { Obtained = new() { ["fons"] = 500 } }).Total == 1000, "what an older account earned");
    }

    /// <summary>Donations, the Pukaland plan, its training and the ranking (F-341).</summary>
    static void Plans(GameDataManager data, Action<bool, string> expect, PlayerProfile start, Func<PlayerProfile, Outcome, Outcome> settle)
    {
        var random = new Random(7);
        static RpcReader Ask(int type, params Wrapper[] values) => Read(w => OpActivitySystem.HottaMessage(TycoonSystem.RequestFn, type, values).Args(new RpcWriter(w)));
        static (int Type, List<Wrapper> Values)? Reply(Outcome o, int type) => o.Messages.OfType<StateRpc>().Where(m => m.Function == TycoonSystem.ReplyFn)
            .Select(m => ((int Type, List<Wrapper> Values)?)Read(w => m.Args(new RpcWriter(w))).HottaMessage()).LastOrDefault(m => m!.Value.Type == type);
        Outcome Do(PlayerProfile p, int type, params Wrapper[] values) => TycoonSystem.Handle(data, p, 4, TycoonSystem.RequestFn, Ask(type, values), random) is { Player: not null } done ? settle(p, done) : Outcome.Refuse("refused");
        PlayerProfile With(PlayerProfile p, PlayerTycoon t) => p with { Events = EventSystem.Of(p) with { Tycoon = t } };
        PlayerProfile Bag(PlayerProfile p, params (string Id, long Amount)[] items) => p with { Items = [.. items.Select((i, n) => new PlayerItem(i.Id, i.Amount, (uint)(900 + n), 0))] };
        long Has(PlayerProfile p, string id) => (p.Items ?? []).Where(i => i.ItemId == id).Sum(i => i.Amount);
        const string box = TycoonSystem.Box, only = TycoonSystem.TycoonBox;
        const int main = TycoonSystem.Main, puka = TycoonSystem.Pukaland;
        Wrapper One(int plan) => Wrapper.Enum(plan);

        expect(data.Tycoon.Pukaland.Count == 45 && data.Tycoon.Levels.Count == 45 && data.Tycoon.Training.Count == 20 && data.Tycoon.Gifts[box] == (100000, 100000) && data.Tycoon.Gifts[only].Fons == 100000, "tables of both plans");
        foreach (var level in data.Tycoon.Pukaland.Values.Where(l => l.Level > 1))
            expect(level.Tasks.All(data.Tycoon.Tasks.ContainsKey) && RewardSystem.Resolve(data, level.DropId, 20, 1, random) is { Count: > 0 } given && (level.Special.Length == 0 || given.Any(g => g.ItemId.Equals(level.Special, StringComparison.OrdinalIgnoreCase))), $"tasks and reward of Pukaland level {level.Level}");
        expect(data.Tycoon.Training.Values.All(t => data.Equipment.Modifies.GetValueOrDefault(t.Attribute) is { Count: > 0 }), "what each training level gives");

        // donation: what the user did on 01/01, 123 [plan, item, count]
        var two = Bag(With(start, new PlayerTycoon(2, 200000, 100000)), (box, 99), (only, 3), ("fons", 250000));
        var gave = Do(two, 123, One(main), Wrapper.Name(box), Wrapper.Int32(2));
        expect(gave.Player is { } a && TycoonSystem.Of(a) is { Total: 600000, Rank: 100000, PukalandTotal: 0 } && Has(a, box) == 97, "two boxes add 200.000 each to the tycoon plan");
        expect(Reply(gave, 134) is { } said && said.Values.Select(v => v.Number).SequenceEqual([0, 0, 600000, 400000]), "the donation is announced: plan, both totals and what was added");
        expect(Do(two, 123, One(main), Wrapper.Name(only), Wrapper.Int32(3)).Player is { } b && Has(b, only) == 0 && TycoonSystem.Of(b).Total == 800000, "the other box");
        expect(Do(two, 123, One(main), Wrapper.Name(box), Wrapper.Int32(100)).Player is null && Do(two, 123, One(main), Wrapper.Name(box), Wrapper.Int32(0)).Player is null &&
            Do(two, 123, One(main), Wrapper.Name(box), Wrapper.Int32(-5)).Player is null && Do(two, 123, One(main), Wrapper.Name("fons"), Wrapper.Int32(1)).Player is null, "more than owned, none, or another item");
        expect(Do(two, 123, One(puka), Wrapper.Name(box), Wrapper.Int32(1)).Player is null && Do(two, 122, One(puka)).Player is null && Do(two with { CompletedQuests = [] }, 123, One(main), Wrapper.Name(box), Wrapper.Int32(1)).Player is null, "a locked plan takes nothing");
        // buying
        var bought = Do(two, 124, One(main), Wrapper.Int32(2));
        expect(bought.Player is { } c && Has(c, box) == 101 && Has(c, "fons") == 50000 && TycoonSystem.Of(c).Total == 200000 && Reply(bought, 135)?.Values.Select(v => v.Number).SequenceEqual([0, 2]) == true, "two boxes bought for 200.000 fons");
        expect(Do(two, 124, One(main), Wrapper.Int32(3)).Player is null, "boxes without money");

        // the second plan
        expect(FunctionUnlockSystem.UnlockedFunctions(data, With(start, new PlayerTycoon(16))).Contains("TycoonPukaland") && !FunctionUnlockSystem.UnlockedFunctions(data, With(start, new PlayerTycoon(15))).Contains("TycoonPukaland"), "Pukaland opens with level 16");
        var open = Bag(With(start, new PlayerTycoon(16, 4000000, 0)), (box, 9), (only, 1), ("fons", 900000));
        var used = Do(open, 122, One(puka)).Player!;
        expect(TycoonSystem.Of(used).Type == puka && Do(used, 122, One(puka)).Player is null && Do(used, 122, One(main)).Player is not null, "change of plan, and back");
        var paid = settle(used, new Outcome(RewardSystem.Apply(data, used, [new RewardSystem.Reward("fons", 1000)]), "", [])).Player!;
        expect(TycoonSystem.Of(paid) is { Total: 4000000, PukalandTotal: 1000, Rank: 1000 }, "what is earned goes once to Pukaland");
        expect(Do(used, 123, One(puka), Wrapper.Name(only), Wrapper.Int32(1)).Player is null, "a box only for the tycoon plan");
        var rich = Do(used, 123, One(puka), Wrapper.Name(box), Wrapper.Int32(5)).Player!;
        expect(TycoonSystem.Of(rich).PukalandTotal == 500000 && Do(rich, 120, One(puka)).Player is null, "five boxes to Pukaland; its level also asks to spend fons");
        rich = settle(rich, new Outcome(RewardSystem.Spend(rich, [new("fons", 10)]), "", [])).Player!;
        expect(TycoonSystem.CanLevelUp(data, rich, puka) && RedPointSystem.Marks(data, rich, DateTimeOffset.UtcNow).Any(m => m.Type == "Redpoint.Menu.Tycoon.Pukaland"), "Pukaland level 2 ready, with its mark");
        var rose = Do(rich, 120, One(puka));
        expect(rose.Player is { } d && TycoonSystem.Level(d, puka) == 2 && TycoonSystem.Level(d) == 16 && Reply(rose, 130)?.Values.Take(2).Select(v => v.Number).SequenceEqual([1, 2]) == true && Do(d, 120, One(puka)).Player is null, "Pukaland level 2");
        // a full plan
        long max = data.Tycoon.MaxFons(main);
        var full = Bag(With(start, new PlayerTycoon(16, max - 150000, 0)), (box, 9));
        expect(Do(full, 123, One(main), Wrapper.Name(box), Wrapper.Int32(2)).Player is null, "no more boxes than the plan takes");
        var over = Do(full, 123, One(main), Wrapper.Name(box), Wrapper.Int32(1)).Player!;
        expect(TycoonSystem.Of(over) is { PukalandTotal: 25000, Type: puka } t1 && t1.Total == max, "what goes over passes to Pukaland at its rate, which is then in use");

        // training
        var seven = Bag(With(start, new PlayerTycoon(16, 0, 0, PukalandLevel: 7)), ("fons", 150000));
        var trained = Do(seven, 125);
        expect(trained.Player is { } e && TycoonSystem.Of(e).Training == 1 && Has(e, "fons") == 50000 && trained.ChangedCharacter is not null && Reply(trained, 136)?.Values[0].Number == 1 &&
            TycoonSystem.Attributes(data, e).SequenceEqual(["PukalandTraining_1"]) && Do(e, 125).Player is null, "training 1: money, notice and attributes; 2 needs level 9");
        expect(Do(With(seven, TycoonSystem.Of(seven) with { PukalandLevel = 6 }), 125).Player is null, "training below level 7");
        var plain = AttributeSystem.Total(data, "1051", data.GetCharacterStats("1051", 1, 0)!, null, []);
        expect(Math.Abs(AttributeSystem.Total(data, "1051", data.GetCharacterStats("1051", 1, 0)!, null, [], TycoonSystem.Attributes(data, trained.Player)).Atk - plain.Atk - 2) < 0.01, "training 1 gives 2 of attack");

        // ranking, against TycoonMyRankData of the capture of 27/12: 4756094 fons, period P2, day 242
        var when = new DateTimeOffset(2026, 12, 27, 16, 8, 0, TimeSpan.Zero);
        var ranked = With(start, new PlayerTycoon(12, 0, 4756094));
        var list = Read(w => TycoonSystem.Ranking(data, ranked, when)!.Args(new RpcWriter(w))).HottaMessage();
        expect(list.Type == 132 && list.Values[0].Number == 4756094 && list.Values[1].Word.Equals("P2", StringComparison.OrdinalIgnoreCase) && list.Values[2].Number == 242 && list.Values[3].Type == 25, "ranking as the official one");
        expect(TycoonSystem.Position(data, ranked, when) > 100 && TycoonSystem.Position(data, With(start, new PlayerTycoon(12, 0, long.MaxValue)), when) == 1, "position in the ranking");
        var top = settle(ranked, new Outcome(RewardSystem.Apply(data, With(start, new PlayerTycoon(12, 0, 2_000_000_000_000)), [new RewardSystem.Reward("fons", 1)]), "", []));
        expect(TycoonSystem.HasAward(top.Player!) && TycoonSystem.Of(top.Player!).Awards!.ContainsKey("FirstAward") && Reply(top, 133) is not null, "award of the first places");
        var claimed = Do(top.Player!, 121, Wrapper.Bool(true));
        expect(claimed.Player is { } f && !TycoonSystem.HasAward(f) && Do(f, 121, Wrapper.Bool(true)).Player is null, "the award is claimed once");
        expect(Do(ranked, 121, Wrapper.Bool(true)).Player is null, "no award to claim");

        string path = Path.Combine(Path.GetTempPath(), $"mint-plans-{Guid.NewGuid():N}.json");
        try
        {
            PlayerDatabase Db() => new("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, skipTutorialForNewPlayers: false, starter: RewardSystem.DefaultStarter);
            var wanted = new PlayerTycoon(16, 500, 7, new Dictionary<string, long> { ["a"] = 3 }, puka, 8, 900, 2, new Dictionary<string, bool> { ["FirstAward"] = true });
            var db = Db();
            db.GetOrCreatePlayer("a");
            db.Update("a", p => With(p, wanted));
            var again = TycoonSystem.Of(Db().GetOrCreatePlayer("a"));
            expect(again with { Counts = null, Awards = null } == wanted with { Counts = null, Awards = null } && again.Counts!["a"] == 3 && again.Awards!["FirstAward"], "both plans, the training and the awards are saved");
        }
        finally { foreach (string file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileNameWithoutExtension(path) + "*")) try { File.Delete(file); } catch (IOException) { } }
        expect(System.Text.Json.JsonSerializer.Deserialize<PlayerTycoon>("{\"Level\":2,\"Total\":5}") is { Type: 0, PukalandLevel: 1, Training: 0 }, "an account from before starts the second plan at level 1");
    }

    /// <summary>Own stores (F-251), against the account and the messages of the capture of 27/12.</summary>
    /// <summary>E-118: what the client compares with the local hour of the server must be written in it, in any zone and with summer time.</summary>
    static void Clocks(GameDataManager data, PlayerProfile p, Action<bool, string> expect)
    {
        var zone = ServerTime.Zone;
        try
        {
            foreach (string id in new[] { "America/New_York", "America/Bogota", "Europe/Madrid", "Asia/Tokyo", "UTC" })
                foreach (var month in new[] { 1, 7 })
                {
                    ServerTime.Zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                    long at = new DateTime(2027, month, 1, 18, 6, 38, DateTimeKind.Utc).Ticks, local = at + ServerTime.Offset(new DateTime(at)).Ticks;
                    var owner = p with { Events = EventSystem.Of(p) with { Store = StoreSystem.Of(p) with { Brands = [new StoreBrand("200")], Started = at, Collected = at, Last = at, Events = [new StoreEvent("200", "x", at)] } } };
                    var income = StoreSystem.Rows(StoreSystem.IncomeTable, owner, data)!.Single();
                    expect(income[3].Int == local && income[4].Int == local && income[5].Int == local, $"{id} {month}: hour of the cafe");
                    expect(StoreSystem.Rows(StoreSystem.EventsTable, owner, data)!.Single()[2].Int == local, $"{id} {month}: end of a visit to the cafe");
                }
            ServerTime.Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
            expect(ServerTime.Offset(new DateTime(2027, 1, 1)).Hours == -5 && ServerTime.Offset(new DateTime(2027, 7, 1)).Hours == -4 && ServerTime.Local(0) == 0, "winter and summer time of the official zone");
        }
        finally { ServerTime.Zone = zone; }
    }

    static void Stores(GameDataManager data, PlayerProfile p, Action<bool, string> expect)
    {
        Clocks(data, p, expect);
        var t = data.Store;
        var random = new Random(3);
        var now = new DateTimeOffset(2026, 12, 27, 11, 0, 0, TimeSpan.Zero);
        expect(t.Brands.Count == 5 && t.Items.Count >= 19 && t.Employees.Count >= 19 && t.Levels.Count >= 39 && t.Online.Count == 31 && t.Guide.Values.Sum(c => c.Tasks.Count) == 69 && t.Combo.Count > 0 && t.Vanes.Count > 0,
            $"store tables: {t.Brands.Count} stores, {t.Items.Count} dishes, {t.Employees.Count} employees, {t.Levels.Count} levels, {t.Online.Count} rounds, {t.Guide.Values.Sum(c => c.Tasks.Count)} tasks");
        expect(t.Guide.Values.SelectMany(c => c.Tasks.Select(x => x.Drop).Append(c.Drop)).Concat(t.Sections.Values.SelectMany(s => s.Awards.Select(a => a.Drop))).All(d => RewardSystem.Resolve(data, d, 20, 1, random) is { Count: > 0 }), "rewards of the guide and of the stars");

        // The account of the capture earned 78.565 fons in five minutes; only the ability of 1019 was raised (317 of its login).
        using var file = System.IO.File.Exists("temp/store_official.json") ? System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllBytes("temp/store_official.json")) : null;
        if (file is not null)
        {
            var fitments = file.RootElement.GetProperty("fitments").EnumerateArray().Select(f => new StoreFitment(f[1].GetString()!, f[2].GetString()!, f[3].GetString()!)).ToList();
            string[] staff = ["1019", "1033", "1075", "1020", "1070", "1054"];
            var workers = staff.Select(c => new PlayerCharacter(c) with { Abilities = c == "1019" ? new() { ["City_Ability_melt_01"] = 1 } : null }).ToList();
            var store = PlayerStore.Empty with
            {
                Brands = [new("200", "1019", "1033", "Item_106"), new("201", "1075", "1020", "Item_107"), new("202", "1070", "1054", "Item_111")], Fitments = fitments, Last = now.UtcTicks, Started = now.UtcTicks,
                Levels = new Dictionary<string, int> { ["Item_106"] = 2, ["Item_107"] = 2, ["Item_111"] = 2 }, Restock = true, Exp = t.Levels.Values.Sum(),
                // Short of the two materials that the official account paid for.
                Stock = t.Items.Values.SelectMany(i => i.Materials).Select(m => m.Item).Distinct().ToDictionary(m => m, m => m is "food_material_0034" or "food_material_0028" ? 0.0 : 100),
            };
            var sold = StoreSystem.Of(StoreSystem.Advance(data, StoreSystem.With(p with { Characters = workers }, store), now.AddMinutes(5)));
            expect(Math.Abs(sold.Income + sold.Decimals - 78.565) < 0.001, $"official income 78.565 in five minutes: {sold.Income + sold.Decimals:0.####}");
        }

        PlayerProfile who = RewardSystem.Apply(data, p with { Events = new PlayerEvents(Tycoon: new PlayerTycoon(4, 0, 0)), Characters = [new("1019"), new("1033"), new("1051")] },
            [new RewardSystem.Reward("Fons", 1000000), new RewardSystem.Reward("Furniture_draw_001", 1)]);
        Outcome Ask(int type, params Wrapper[] values)
        {
            var step = StoreSystem.Handle(data, who, 4, StoreSystem.RequestFn, Read(w => OpActivitySystem.HottaMessage(StoreSystem.RequestFn, type, values).Args(new RpcWriter(w))), now, random)!;
            if (step.Player is not null) who = AccountSystem.AfterChange(data, who, step, random).Player!;
            return step;
        }
        long Fons() => who.Items!.Where(i => i.ItemId.Equals("Fons", StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
        PlayerStore Mine() => StoreSystem.Of(who);
        Wrapper N(string s) => Wrapper.Name(s);
        expect(StoreSystem.Handle(data, who with { Events = null }, 4, StoreSystem.RequestFn, Read(w => OpActivitySystem.HottaMessage(StoreSystem.RequestFn, 14, N("200"), Wrapper.Bool(true)).Args(new RpcWriter(w))), now, random)!.Player is null, "a store before tycoon level 4");
        expect(Ask(14, N("201"), Wrapper.Bool(true)).Player is null, "the second store before manager level 5");
        var opened = Ask(14, N("200"), Wrapper.Bool(true));
        expect(opened.Player is not null && Fons() == 995000 && Mine().Fitments.Count == 7 && StoreSystem.Dishes(data, who).ContainsKey("Item_102"), $"first store: {opened.Description}");
        expect(Ask(14, N("200"), Wrapper.Bool(true)).Player is null, "a store is bought once");
        expect(FunctionUnlockSystem.UnlockedFunctions(data, who).Contains("ShopOperationGuide_Unlock"), "the first store opens its guide");
        expect(Ask(18, N("1019")).Player is not null && Ask(18, N("1019")).Player is null && Ask(18, N("1070")).Player is null && Ask(18, N("1033")).Player is not null, "employees: own, once");
        expect(Mine().Brands[0] is { First: "1019", Second: "1033" }, "places of the employees");
        expect(Ask(20, N("Item_102")).Player is not null && Ask(20, N("Item_102")).Player is null && Ask(20, N("Item_117")).Player is null, "dishes: known, once");
        expect(Ask(17).Player is null, "no money yet");
        now = now.AddHours(1);
        Ask(16);
        expect(Mine().Income == 0 && Mine().Sales.Count == 0, "without materials nobody buys");
        var asked = Ask(24, Wrapper.Int32(t.StorageHours.Keys.Max()));
        expect(asked.Player is not null && Mine().Missing.Count == 2, $"missing materials: {asked.Description}");
        expect(Ask(26).Player is not null, "price of the materials");
        long before = Fons();
        expect(Ask(27).Player is not null && Fons() < before && Mine().Missing.Count == 0 && Mine().Stock.Values.All(v => v > 0), "materials bought");
        now = now.AddDays(10);
        Ask(16);
        expect(Mine().Income > 0 && Mine().Last - Mine().Started == t.MaxMinutes * TimeSpan.TicksPerMinute, $"three days at most: {Mine().Income} fons");
        before = Fons();
        expect(Ask(17).Player is not null && Fons() > before && Mine() is { Income: 0, Exp: > 0 } && Ask(17).Player is null, "money taken once");
        now = now.AddMinutes(30);
        Ask(16);
        expect(Mine().Started > now.AddHours(-1).UtcTicks, "the stores sell again after that");
        expect(Ask(29, N("200"), N("Draw_4x4_02"), N("Furniture_draw_001")).Player is not null && who.Items!.Where(i => i.ItemId == "Furniture_draw_001").Sum(i => i.Amount) == 0, "a picture on the wall");
        expect(Ask(29, N("200"), N("Draw_4x4_03"), N("Furniture_draw_001")).Player is null && Ask(29, N("200"), N("Table2_4x4_01"), N("Furniture_draw_001")).Player is null, "only what the bag has, where it goes");
        expect(Ask(29, N("200"), N("Draw_4x4_02"), N("None")).Player is not null && who.Items!.Where(i => i.ItemId == "Furniture_draw_001").Sum(i => i.Amount) == 1, "the picture comes back");
        expect(Ask(48, Wrapper.Bool(true)).Player is null, "restocking before level 40");

        Outcome Guide(int type, params object[] values)
        {
            var step = StoreSystem.Handle(data, who, 4, StoreSystem.GuideFn, Read(w => new RpcWriter(w).Int32(type).VarList(values)), now, random)!;
            if (step.Player is not null) who = step.Player;
            return step;
        }
        int first = t.Guide.Keys.First();
        expect(Guide(0).Messages.Count == 1 && StoreSystem.Waits(data, who, false), "guide sent, with something to take");
        expect(Guide(3, first, 0).Player is not null && Guide(3, first, 0).Player is null && Guide(1, 99).Player is null, "guide paid once");

        expect(StoreSystem.Marks(data, who, now).Any(m => m.Type.EndsWith("StoreRepertory")) && RedPointSystem.Rows(data, who, now).Count > 0, "marks of the stores");
        expect((who.Achievements ?? []).Any(a => a.Id == "Life_4" && a.AchievedTicks != 0), "achievement of the first store");

        // Manager level: the experience of the official account at the last level.
        expect(t.Levels.Values.Sum() is var most && StoreSystem.Level(data, StoreSystem.With(who, Mine() with { Exp = most })) >= 40, $"last manager level with {t.Levels.Values.Sum()}");
        var rich = StoreSystem.With(who, Mine() with { Exp = t.Levels.Values.Sum() });
        who = rich;
        Ask(16);
        expect(StoreSystem.Dishes(data, who).Count >= 15, $"dishes of the last level: {StoreSystem.Dishes(data, who).Count}");
        expect(StoreSystem.VaneOf(data, who, new DateTimeOffset(2026, 12, 27, 11, 0, 0, TimeSpan.Zero)) == "1248", "weathervane of 27/12");
        expect(PlayerRecords(data, rich, who) > 0, "the records change");
        foreach (string id in new[] { "201", "202", "203", "204" }) expect(Ask(14, N(id), Wrapper.Bool(true)).Player is not null, $"store {id}");
        var known = Mine();
        var back = System.Text.Json.JsonSerializer.Deserialize<PlayerStore>(System.Text.Json.JsonSerializer.Serialize(known))!;
        expect(System.Text.Json.JsonSerializer.Serialize(back) == System.Text.Json.JsonSerializer.Serialize(known), "the stores are saved");
        Rounds(data, who, file, expect);
    }

    /// <summary>A whole race against the first rival (F-252), with the rows that the official account got from it.</summary>
    static void Races(GameDataManager data, PlayerProfile p, Action<bool, string> expect)
    {
        var t = data.Racing;
        var random = new Random(5);
        var now = new DateTimeOffset(2026, 12, 27, 11, 0, 0, TimeSpan.Zero);
        expect(t.Racers.Count == 67 && t.Fleets.Count == 15 && t.Invites.Count == 20 && t.KeyTypes.Count == 2 && t.Racers.Values.All(r => t.Tracks.ContainsKey(r.Track) || r.Id == "Racer998_Quest_PM") && t.Fleets.Values.Sum(f => f.Awards.Count) == 66,
            $"race tables: {t.Racers.Count} rivals, {t.Fleets.Count} teams, {t.Tracks.Count} tracks, {t.Fleets.Values.Sum(f => f.Awards.Count)} rewards, {t.Invites.Count} {string.Join(",", t.KeyTypes)} {string.Join(",", t.Racers.Values.Where(r => !t.Tracks.ContainsKey(r.Track)).Select(r => r.Id))}");
        expect(t.Fleets.Values.SelectMany(f => f.Awards).All(a => RewardSystem.Resolve(data, a.Drop, 20, 1, random) is { Count: > 0 }), "every star reward gives something");
        string Rows(PlayerProfile who, string table) => string.Join(" ", RacingSystem.Rows(table, who, data)!.Select(r => string.Join(",", r.Select(v => v.Type is Mint.Protocol.Gate.RecordType.WideString ? v.Text : v.Type is Mint.Protocol.Gate.RecordType.Float ? v.Real.ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture) : v.Int.ToString()))));
        var known = RacingSystem.Rows(RacingSystem.RacerTable, p, data)!.Where(r => r[1].Int == 1).Select(r => r[0].Text!).ToList();
        expect(string.Join(" ", known.Where(k => !k.EndsWith("_01", StringComparison.Ordinal))) == "Racer999_Quest1 Racer999_Quest2 Racer999_1 Racer998_Quest_PM Racer_ZX_Quest1 Racer_ZX_Quest2" && known.Count(k => k.EndsWith("_01", StringComparison.Ordinal)) == 10, "rivals known by a new account: " + string.Join(" ", known));
        expect(Rows(p with { RoleLevel = 1 }, RacingSystem.FleetTable) == "Fleet001,1 Fleet002,0 Fleet003,0 Fleet004,0 Fleet005,0 Fleet006,0 Fleet007,0 Fleet008,0 Fleet009,0 Fleet010,0 Fleet999_Quest1,1 Fleet999_Quest2,1 Fleet999,0 Fleet_ZX_Quest1,1 Fleet_ZX_Quest2,1", "teams of the official new account");
        expect(Rows(p with { RoleLevel = 20 }, RacingSystem.FleetTable).StartsWith("Fleet001,1 Fleet002,1 Fleet003,1 Fleet004,1 Fleet005,1 Fleet006,0", StringComparison.Ordinal), "teams of the official account that played");

        const long Role = 1000000001;
        var car = data.Progression.Vehicles.Values.First(v => t.KeyTypes.Contains(v.KeyType) && v.VehicleId.Length > 0);
        var bike = data.Progression.Vehicles.Values.First(v => !t.KeyTypes.Contains(v.KeyType) && v.VehicleId.Length > 0 && data.Progression.Vehicles.Values.All(o => o.VehicleId != v.VehicleId || !t.KeyTypes.Contains(o.KeyType)));
        var who = p with { RoleLevel = 8, Items = [new PlayerItem(car.ItemId, 1, 1), new PlayerItem(bike.ItemId, 1, 2)], NextItemSerial = 3 };
        RacingSystem.Race? race = null;
        Outcome Send(int type, params Wrapper[] values)
        {
            var before = who;
            var step = RacingSystem.Handle(data, who, 4, RacingSystem.RequestFn, Read(w => new RpcWriter(w).Int32(type).Wrappers(values)), race, Role, now, random)!.Value;
            race = step.Race;
            if (step.Outcome.Player is not null) who = AccountSystem.AfterChange(data, before, step.Outcome, random).Player!;
            return step.Outcome;
        }
        static int Step(Outcome? o)
        {
            var w = new BitWriter();
            o!.Messages.OfType<StateRpc>().Last(m => m.Function == RacingSystem.ProcessFn).Args(new RpcWriter(w));
            return new RpcReader(new BitReader(w.ToRawBytes()), w.Position).Enum(4);
        }
        Wrapper N(string s) => Wrapper.Name(s);
        expect(Send(0x12, N("Racer001_01"), N(bike.VehicleId), Wrapper.Bool(false)).Player is null && Send(0x12, N("Racer001_01"), N("Vehicle_none"), Wrapper.Bool(false)).Player is null, "a race with a motorbike or without a car");
        expect(Send(0x12, N("Racer001_02"), N(car.VehicleId), Wrapper.Bool(false)).Player is null && Send(0x12, N("Racer003_01"), N(car.VehicleId), Wrapper.Bool(false)).Player is null, "a rival or a team that is still closed");
        expect(Send(1).Player is null && Send(0xD, Wrapper.Bool(true)).Player is null, "a result without a race");

        var bits = new BitWriter();
        void Run()
        {
            expect(Step(Send(0x12, N("Racer001_01"), N(car.VehicleId), Wrapper.Bool(false))) == 1 && Step(Send(3)) == 2, "the track loads");
            var place = HomeSystem.Transform(new Place(0, 0, Math.Sqrt(0.5), Math.Sqrt(0.5), 1000, 2000, 300, 1, 1, 1));
            var moved = Send(5, Wrapper.Enum(1), place);
            expect(Step(moved) == 3 && moved.Messages.OfType<TransferOrder>().Single() is { Id: "RaceTransform", Point: { Level: QuestSystem.BigWorld, Transform: "1000.000000,2000.000000,300.000000|0.000000,90.000000,-0.000000|1.000000,1.000000,1.000000" } }, "to the start line: " + moved.Description + " " + moved.Messages.OfType<TransferOrder>().FirstOrDefault()?.Point);
            expect(RacingSystem.Arrive(who, race!) is { Messages.Count: 2 } there && Step(there) == 5 && RacingSystem.Arrive(who, race!) is null, "the vehicle comes once");
            expect(Step(Send(7)) == 7 && Step(Send(9)) == 8 && Step(Send(1)) == 9, "countdown");
            expect(Send(0xD, Wrapper.Bool(true)).Player is null && Step(RacingSystem.Go(who, race!, now.AddSeconds(-95), 1234.5)) == 10, "the race begins after the countdown");
        }
        // The list of drivers as the client sends it: the player and one rival.
        byte[] Drivers(float seconds) => GachaSystem.Join([(Role, "None", 1), (0L, "Racer001_01", 2)], d => new VehicleSystem.Bytes().Int(d.Item3 - 1).Raw(BitConverter.GetBytes(d.Item1)).Text(d.Item2).Text("None").Text(car.VehicleId)
            .Int(0).Raw([11]).Text("/Game/Text/ST_ActorName.ST_ActorName").Text("NPC_03310_Name")
            .Tag("ID", Name("player_003"), "NameProperty", 0).Tag("FrameId", Name("None"), "NameProperty", 0).Tag("BackGroundId", Name("None"), "NameProperty", 0).Tag("TitleId", Name("None"), "NameProperty", 0)
            .Tag("TitleCustomNameValue", new VehicleSystem.Bytes().Raw(new byte[8]), "Int64Property", 0).Tag("TitleBlueprintIndex", new VehicleSystem.Bytes().Int(0), "IntProperty", 0).Text("None")
            .Text("ERacingPlayerStatus::Result").Text("ERacingPlayerPrepareState::Ready").Int(d.Item3).Raw([1]).Float(seconds)
            .Raw([0]).Float(50).Int(4).Float(1).Float(1).Text("EPlayerBattleStatus::PS_Normal").Int(0).Int(0).Int(1).Raw([6]).Int(4).Int(7));
        static VehicleSystem.Bytes Name(string value) => new VehicleSystem.Bytes().Text(value);
        var read = RaceRanks.Read(Drivers(73.21875f));
        expect(read is [{ Role: Role, Rank: 1, Status: 6, Complete: true, Seconds: 73.21875f, Extra: [{ Type: 6 }] }, { DriverId: "Racer001_01", Name: { History: 11, Table: "/Game/Text/ST_ActorName.ST_ActorName" } }]
            && RaceRanks.Read(Drivers(1)[..^1]) is null, "drivers of the race");
        Outcome Finish(bool won, float seconds, float ahead) => Send(0xD, Wrapper.Bool(won), Wrapper.Int32(won ? 1 : 2), Wrapper.Float(seconds), Wrapper.Float(0), Wrapper.Float(ahead), new Wrapper(36, Drivers(seconds), RaceRanks.TypeName));
        float ResultSeconds(Outcome o)
        {
            var w = new BitWriter();
            o.Messages.OfType<StateRpc>().Single(m => m.Function == RacingSystem.ResultFn).Args(new RpcWriter(w));
            var q = new RpcReader(new BitReader(w.ToRawBytes()), w.Position);
            q.Enum(4); q.Bool(); q.Bool(); q.Name(); q.Int32();
            return q.Bool() ? BitConverter.Int32BitsToSingle(q.Raw.ReadInt32()) : 0;
        }
        long Fons() => (who.Items ?? []).Where(i => i.ItemId.Equals("Fons", StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);

        Run();
        var lost = Finish(false, 90, 0);
        expect(Step(lost) == 11 && Fons() == 0 && Rows(who, RacingSystem.RacerTable).StartsWith("Racer001_01,1,90,0 Racer001_02,0,0,0 ", StringComparison.Ordinal), "a lost race keeps the time: " + Rows(who, RacingSystem.RacerTable)[..40]);
        expect(Step(Send(0x13)) == 12 && Step(Send(0x10)) == 0 && race is null, "out of the race");
        Run();
        var win = Finish(true, 73.21875f, 6000); // sixty metres: two of the three stars
        int left = CityStaminaSystem.Now(data, who, CityStaminaSystem.City, now).Consumed;
        expect(Step(win) == 11 && left == 4 && Fons() > 0 && Rows(who, RacingSystem.RacerTable).StartsWith("Racer001_01,2,73.21875,3 Racer001_02,1,0,0 ", StringComparison.Ordinal), $"a won race: {left} stamina, {Fons()} fons, {Rows(who, RacingSystem.RacerTable)[..44]}");
        long paid = Fons();
        // Again, with the message that the client uses for it.
        expect(Send(0x11, N("Racer001_01"), N(car.VehicleId)).Messages.Count == 1 && Send(0x20).Messages.Count == 1, "again");
        Run();
        var again = Finish(true, 80, 10000);
        expect(CityStaminaSystem.Now(data, who, CityStaminaSystem.City, now).Consumed == 5 && Fons() > paid && Rows(who, RacingSystem.RacerTable).StartsWith("Racer001_01,2,73.21875,7 ", StringComparison.Ordinal), "only the new star is paid, as in the official row");
        expect(Rows(who, RacingSystem.InviteTable).StartsWith("FD_001,1 FD_001A,0", StringComparison.Ordinal) && Rows(who, RacingSystem.StarsTable).StartsWith("Fleet001,0,1 Fleet001,1,0", StringComparison.Ordinal), "track for friends and star reward");
        expect(RedPointSystem.Marks(data, who, now).Any(m => m == ("Redpoint.Menu.Tycoon.Racing.RacingPVEStarAwardsReceiveState", "Fleet001")), "mark of the reward");
        expect(Send(0x1F, N("Fleet002")).Player is null && Send(0x1F, N("Fleet001")).Player is not null && Send(0x1F, N("Fleet001")).Player is null
            && Rows(who, RacingSystem.StarsTable).StartsWith("Fleet001,0,2 ", StringComparison.Ordinal) && !RacingSystem.Ready(data, who).Any(), "the reward is given once");
        // The hour of the day: the official message of the login, and the value that the client saves every minute (F-345).
        byte[] Hour(PlayerProfile p, out int length)
        {
            var w = new BitWriter();
            QuestSystem.DayTime(p).Args(new RpcWriter(w));
            length = w.Position;
            return w.ToRawBytes();
        }
        var official = Convert.FromHexString("5755357E00");
        var saved = QuestSystem.Handle(data, who, 4, QuestSystem.SaveTimeFn, new RpcReader(new BitReader(official), 33), Random.Shared);
        expect(saved?.Player is { Events.DayTime: > 0.6f and < 0.61f } slept && Hour(slept, out int size).AsSpan().StartsWith(official.AsSpan(0, 4)) && size == 33, "the hour that the player left comes back at the login");
        Hour(who with { Events = EventSystem.Of(who) with { DayTime = 0 } }, out int none);
        expect(none == 1, "the hour of a new account");
        // The client's clock, as in 0x8E58380 and 0x8E63DA7: frames until the hour of the quest, for an account that was left at that hour.
        int Frames(float from, (float Hour, float Speed) held)
        {
            bool ahead = from < held.Hour;
            for (int frame = 1; frame < 5000; frame++)
            {
                float next = from + held.Speed;
                if (ahead && next >= held.Hour) return frame;
                if (!ahead && next < held.Hour) ahead = true;
                from = next >= 2400 ? 0 : next;
                if (from == 0) ahead = held.Hour > 0;
            }
            return 5000;
        }
        float Sent(PlayerProfile p)
        {
            var w = new BitWriter();
            QuestSystem.DayTime(p, data).Args(new RpcWriter(w));
            var r = new RpcReader(new BitReader(w.ToRawBytes()), w.Position);
            return r.Bool() ? BitConverter.Int32BitsToSingle(r.Raw.ReadInt32()) * 2400 : 0;
        }
        var holders = data.World.Quests.Values.Where(q => q.Lock is { Speed: > 0, Hour: > 0 }).ToList();
        expect(holders.Count > 50 && Frames(800, (800, 3)) > 700, $"quests that hold the clock: {holders.Count}");
        foreach (var q in holders)
            foreach (float over in new[] { 0f, q.Lock!.Value.Speed })
            {
                var at = who with { Quests = [new PlayerQuest(q.Id, new Dictionary<string, int>())], Events = EventSystem.Of(who) with { DayTime = (q.Lock.Value.Hour + over) / 2400 } };
                expect(Frames(Sent(at), q.Lock.Value) <= 3, $"{q.Id} runs through a day at the login");
            }

        // The client counts the time from the property that goes before the start, and shows the prize from its own structure (F-345).
        Run();
        var start = RacingSystem.Go(who, new RacingSystem.Race("Racer001_01", car.VehicleId, false) { Step = RacingSystem.Step.Ready }, now, 1234.5)!.Messages.OfType<StateRpc>().ToList();
        var clock = new BitWriter();
        start[0].Args(new RpcWriter(clock));
        expect(start.Count == 2 && start[0].Function == AppearanceSystem.PropertiesFn && start[1].Function == RacingSystem.ProcessFn
            && Convert.ToHexString(clock.ToRawBytes()).Length > 60, "the start of the race goes to the client before the race");
        var late = Finish(true, 9999, 0);
        expect(ResultSeconds(late) is > 90 and < 100, $"a time longer than the race is not believed: {ResultSeconds(late)}");
        expect(Convert.ToHexString(RacingSystem.Paid(4, [new("Fons", 4000)]).Data).EndsWith(
            Convert.ToHexString(new VehicleSystem.Bytes().Raw([1, 1]).Int(4).Int(1).Tag("ItemID", Name("Fons"), "NameProperty", 0)
                .Tag("Amount", new VehicleSystem.Bytes().Raw(BitConverter.GetBytes(4000L)), "Int64Property", 0).Text("None").ToArray()), StringComparison.Ordinal), "prize of the race");
        foreach (var m in new[] { lost, win, again }.SelectMany(o => o.Messages).OfType<StateRpc>()) m.Args(new RpcWriter(new BitWriter())); // it can be written

        // The result as the client reads it.
        win.Messages.OfType<StateRpc>().Single(m => m.Function == RacingSystem.ResultFn).Args(new RpcWriter(bits));
        var r = new RpcReader(new BitReader(bits.ToRawBytes()), bits.Position);
        expect(r.Enum(4) == 1 && r.Bool() && r.Bool() && r.Name() == "Track001_01" && r.Int32() == 1 && r.Bool() && BitConverter.Int32BitsToSingle(r.Raw.ReadInt32()) == 73.21875f && r.Bool() && r.Raw.ReadUInt16() == 2, "result of the race");
        // Every driver has to be read back with the widths of the game, or the client throws the whole result away.
        string RawName()
        {
            r.Raw.ReadBit();
            byte[] text = [.. Enumerable.Range(0, r.Raw.ReadInt32()).Select(_ => (byte)r.Raw.ReadBits(8))];
            r.Raw.ReadInt32();
            return System.Text.Encoding.UTF8.GetString(text).TrimEnd('\0');
        }
        r = new RpcReader(new BitReader(bits.ToRawBytes()), bits.Position);
        (r.Enum(4), r.Bool(), r.Bool(), r.Name(), r.Int32(), r.Bool(), r.Raw.ReadInt32(), r.Bool()).ToString();
        var seen = Enumerable.Range(0, r.Raw.ReadUInt16()).Select(_ =>
        {
            r.Raw.ReadInt32(); r.Raw.ReadBits(64);                                   // seat, role
            string who = RawName(); RawName(); RawName();                            // robot, vehicle
            r.Raw.ReadInt32(); r.Raw.ReadBits(8); RawName();                         // text of a table
            for (int n = r.Raw.ReadInt32(); n > 0; n--) r.Raw.ReadBits(8);
            for (int n = 0; n < 4; n++) RawName();                                   // avatar
            r.Raw.ReadBits(64); r.Raw.ReadInt32();
            var (status, prepare, rank) = (r.Raw.ReadBits(4), r.Raw.ReadBits(3), r.Raw.ReadInt32());
            r.Raw.ReadBit(); r.Raw.ReadInt32(); r.Raw.ReadBit(); r.Raw.ReadInt32(); r.Raw.ReadInt32(); r.Raw.ReadInt32(); r.Raw.ReadInt32();
            ulong battle = r.Raw.ReadBits(2);
            int kills = r.Raw.ReadInt32();
            int riders = r.Raw.ReadUInt16();
            int extra = r.Raw.ReadInt32();
            for (int n = 0; n < extra; n++) { r.Raw.ReadBits(8); for (int size = r.Raw.ReadInt32(); size > 0; size--) r.Raw.ReadBits(8); }
            return (who, status, prepare, rank, battle, kills, riders, extra);
        }).ToList();
        expect(seen.SequenceEqual([("None", 6ul, 3ul, 1, 0ul, 0, 0, 1), ("Racer001_01", 6ul, 3ul, 2, 0ul, 0, 0, 1)]) && r.Raw.ReadBit() && r.Raw.ReadInt32() == 7, $"drivers in the result: {string.Join(", ", seen)}");
        expect(Send(2).Player is not null && Send(2).Player is null, "leaving works once");
        foreach (string id in (string[])["Racer999_Quest1", "Racer_ZX_Quest1"])
            expect(Send(0x12, N(id), N(t.Tracks[t.Racers[id].Track].LentVehicles[0]), Wrapper.Bool(true)).Player is not null, $"quest race {id} with its lent car");
        expect(data.World.Quests.Values.SelectMany(q => q.Objectives).Where(o => o.Type.EndsWith("RACE_PVE", StringComparison.Ordinal)).Select(o => string.Join("", o.Targets)).Order(StringComparer.Ordinal)
            .SequenceEqual(["Racer001_01", "Racer999_Quest1#won", "Racer999_Quest2#won", "Racer_ZX_Quest1"]), "quests that ask for a race");
    }

    static int PlayerRecords(GameDataManager data, PlayerProfile before, PlayerProfile after) =>
        new Gate.RecordSync(before with { Events = null }, data).Update(after, data).Count(m => m.MessageId is Mint.Protocol.Gate.RecordUpdate.SetProperty or Mint.Protocol.Gate.RecordUpdate.AddRow);

    /// <summary>The store run by hand: the official first messages, and whole rounds.</summary>
    static void Rounds(GameDataManager data, PlayerProfile who, System.Text.Json.JsonDocument? file, Action<bool, string> expect)
    {
        var random = new Random(5);
        double now = 1000;
        StoreOnlineSystem.Game? game = null;
        Outcome Ask(int function, Action<RpcWriter> args)
        {
            var step = StoreOnlineSystem.Handle(data, who, 4, function, Read(w => args(new RpcWriter(w))), game, now, random)!.Value;
            game = step.Game;
            if (step.Outcome.Player is not null) who = step.Outcome.Player;
            return step.Outcome;
        }
        Outcome Send(int type, params Wrapper[] values) => Ask(StoreSystem.RequestFn, OpActivitySystem.HottaMessage(StoreSystem.RequestFn, type, values).Args);
        Wrapper brand = Wrapper.Name("203");
        static string Hex(Outgoing m) { var w = new BitWriter(); ((StateRpc)m).Args(new RpcWriter(w)); return w.Position + " " + Convert.ToHexString(w.ToRawBytes()).ToLowerInvariant(); }

        who = StoreSystem.With(who, StoreSystem.Of(who) with { Levels = new Dictionary<string, int>(StoreSystem.Of(who).Levels) { ["Item_101"] = 2 } });
        expect(Send(30, brand, Wrapper.Int32(101)).Player is null, "the second level needs the first");
        var start = Send(30, brand, Wrapper.Int32(100));
        expect(start.Player is not null && game is { Clients.Count: 1 }, $"round: {start.Description}");
        if (game is null) return;
        if (file is not null)
        {
            var official = file.RootElement.GetProperty("messages").EnumerateArray().Select(m => (Bits: m[1].GetInt32(), Hex: m[2].GetString()!)).ToList();
            int Different(string mine, (int Bits, string Hex) theirs)
            {
                string hex = mine[(mine.IndexOf(' ') + 1)..];
                return mine.StartsWith(theirs.Bits + " ") ? Enumerable.Range(0, Math.Min(hex.Length, theirs.Hex.Length) / 2).Count(i => hex.Substring(i * 2, 2) != theirs.Hex.Substring(i * 2, 2)) : -1;
            }
            // Only the clock and which of the two girls comes may differ.
            expect(Different(Hex(start.Messages[0]), official[1]) is >= 0 and <= 5, $"round message: {Hex(start.Messages[0]).Split(' ')[0]} bits of {official[1].Bits}, {Different(Hex(start.Messages[0]), official[1])} bytes differ");
            expect(Different(Hex(start.Messages[1]), official[2]) <= 1 && Hex(start.Messages[1]).StartsWith(official[2].Bits + " "), $"customer message: {Hex(start.Messages[1]).Split(' ')[0]} bits of {official[2].Bits}, {Different(Hex(start.Messages[1]), official[2])} bytes differ");
            var ready = Ask(StoreOnlineSystem.ReadyFn, w => w.Name("203").Int32(0));
            expect(Different(Hex(ready.Messages[0]), official[4]) is >= 0 and <= 5, $"waiting message: {Hex(ready.Messages[0]).Split(' ')[0]} bits of {official[4].Bits}, {Different(Hex(ready.Messages[0]), official[4])} bytes differ");
        }

        // A good player: every dish at once, until the end.
        int served = 0, seconds = 0;
        void Play(bool good)
        {
            for (seconds = 0; seconds < 400 && game is { Over: false }; seconds++)
            {
                now++;
                foreach (var c in game.Clients.Where(c => !c.Ready).ToList()) Ask(StoreOnlineSystem.ReadyFn, w => w.Name("203").Int32(c.Seat));
                foreach (var c in game.Clients.Where(c => c.Leaving).ToList()) Send(42, brand, Wrapper.Int32(c.Seat));
                foreach (var c in game.Clients.Where(c => c is { Ready: true, Leaving: false }).ToList())
                {
                    if (!good) continue;
                    var item = data.Store.OnlineItems[c.Dish];
                    if (data.Store.Clients[c.Who].Vision) { Send(43, brand); continue; }
                    if (item.Kind.EndsWith("Coffee")) { Send(31, brand, Wrapper.Int32(1)); Send(32, brand, Wrapper.Int32(item.Cup.EndsWith("Hot") ? 1 : 2)); }
                    else if (item.Kind.EndsWith("Bread")) { if (game.Toast == 0 || game.Croissant == 0) Send(34, brand); Send(35, brand, Wrapper.Int32(item.Base.EndsWith("Toast") ? 1 : 2)); Send(36, brand); }
                    else { if (game.Cakes == 0) Send(38, brand); Send(39, brand); }
                    var o = Send(item.Kind.EndsWith("Coffee") ? 33 : item.Kind.EndsWith("Bread") ? 37 : 40, brand, Wrapper.Name(c.Dish));
                    if (o.Player is not null) served++; else expect(false, $"{c.Dish}: {o.Description}");
                }
                who = StoreOnlineSystem.Tick(data, who, game, now, random, []);
            }
        }
        Play(true);
        var store = StoreSystem.Of(who);
        expect(game is { Over: true, Broken: false } && served > 10 && store.Challenges.GetValueOrDefault(100)?.SequenceEqual([1, 3, 4]) == true, $"perfect round: {served} served, {game!.Income} in {seconds} s, stars {string.Join(",", store.Challenges.GetValueOrDefault(100) ?? [])}");
        expect(Send(45, brand).Player is not null && Send(45, brand).Player is null, "stamina for the round, once");
        expect(Send(46, Wrapper.Int32(1)).Player is not null && Send(46, Wrapper.Int32(1)).Player is null, "stars paid once");
        expect(Send(33, brand, Wrapper.Name("Item_101")).Player is null, "nothing after the end");
        expect(Send(30, brand, Wrapper.Int32(101)).Player is not null, "the next level is open");
        Play(false);
        expect(game is { Over: true, Broken: true, Income: 0 } && !StoreSystem.Of(who).Challenges.ContainsKey(101) && Send(45, brand).Player is null, "an idle round gives nothing");
        // Every level can be played to its end.
        foreach (var section in data.Store.Sections.Values)
            foreach (int level in section.Levels)
            {
                who = StoreSystem.With(who, StoreSystem.Of(who) with { Challenges = data.Store.Online.Keys.Where(k => k < level).ToDictionary(k => k, _ => (IReadOnlyList<int>)[1, 3, 4]) });
                expect(Send(30, brand, Wrapper.Int32(level)).Player is not null, $"round {level} starts");
                Play(true);
                expect(game is { Over: true, Success: true }, $"round {level}: {game?.Income} of {game?.Level.Min} in {seconds} s, broken {game?.Broken}");
            }
    }

    static void CityStamina(GameDataManager data, Action<bool, string> expect, Func<string[], PlayerProfile> player, Func<PlayerProfile, Outcome, Outcome> settle)
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        string Bits(StateRpc rpc) { var w = new BitWriter(); rpc.Args(new RpcWriter(w)); return Convert.ToHexString(w.ToRawBytes()); }
        // 0xf0604697fda5de08 ticks, in the local hour of the official server (April, UTC-4; E-118): the only field that Mint keeps in seconds is compared apart.
        var zone = ServerTime.Zone;
        ServerTime.Zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var official = new PlayerStamina("CityStamina", 200, 200, 149, 402, new DateTimeOffset(BitConverter.ToInt64(Convert.FromHexString("f0604697fda5de08")), TimeSpan.FromHours(-4)).ToUnixTimeSeconds());
        string mine = Bits(CityStaminaSystem.State(official));
        ServerTime.Zone = zone;
        expect(mine.Length == OfficialStamina.Length && Enumerable.Range(0, mine.Length).Count(i => char.ToLowerInvariant(mine[i]) != OfficialStamina[i]) <= 8, $"stamina message {mine}");

        var p = player([]);
        StateRpc Request(int type, string name, int? amount = null) => new(CityStaminaSystem.RequestFn, w => { w.Int32(type); if (amount is { } n) w.Wrappers(Wrapper.Name(name), Wrapper.Int32(n)); else w.Wrappers(Wrapper.Name(name)); });
        Outcome Ask(PlayerProfile who, StateRpc request, DateTimeOffset at) => CityStaminaSystem.Handle(data, who, 4, CityStaminaSystem.RequestFn, Read(w => request.Args(new RpcWriter(w))), at)!;
        var asked = Ask(p, Request(0, "CityStamina"), now);
        expect(asked.Player is not null && CityStaminaSystem.Now(data, asked.Player!, "CityStamina", now) is { Value: 100, Max: 100, Back: 0 }, $"city stamina at first: {asked.Description}");
        var messages = new List<Outgoing>();
        var (spent, points, rewards) = CityStaminaSystem.Consume(data, asked.Player!, "CityStamina", 40, now, messages);
        expect(points == 40 && rewards.Single() == new RewardSystem.Reward("fons", 40000) && TycoonSystem.Count(spent, "CommonStaminaUsed") == 40, "40 points give 40000 fons and count for the tycoon");
        expect(CityStaminaSystem.Consume(data, spent, "CityStamina", 90, now, messages).Spent == 60, "no more than there is");
        expect(CityStaminaSystem.Now(data, spent, "CityStamina", now.AddDays(7)) is { Value: 100, Back: 19 }, "a week later: full, and a third of the rest in reserve");
        var week = Ask(spent, Request(0, "CityStamina"), now.AddDays(7)).Player!;
        expect(Ask(week, Request(2, "CityStamina", 20), now.AddDays(7)).Player is null && CityStaminaSystem.Now(data, Ask(week, Request(2, "CityStamina", 19), now.AddDays(7)).Player!, "CityStamina", now.AddDays(7)) is { Value: 119, Back: 0 }, "use of the reserve");
        expect(Ask(spent, Request(4, "CityStamina"), now).Player is null, "buying without currency");
        var rich = RewardSystem.Apply(data, spent, [new RewardSystem.Reward("Annulith", 350)]);
        var bought = Ask(rich, Request(4, "CityStamina"), now).Player;
        expect(bought is not null && CityStaminaSystem.Now(data, bought, "CityStamina", now) is { Value: 160, Bought: 1 }, "100 points for 100");
        var third = bought is null ? null : Ask(Ask(bought, Request(4, "CityStamina"), now).Player ?? bought, Request(4, "CityStamina"), now).Player;
        expect(third is not null && (third.Items ?? []).Where(i => i.ItemId.Equals("Annulith", StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount) == 0, "the third time costs 150");
        var five = spent with { Events = spent.Events! with { Tycoon = TycoonSystem.Of(spent) with { Level = 5 } } };
        expect(CityStaminaSystem.Now(data, five, "CityStamina", now) is { Value: 160, Max: 200 }, "tycoon 5 raises the limit to 200");
        var (tired, _, none) = CityStaminaSystem.Consume(data, p, "Stamina", 40, now, messages);
        expect(none.Count == 0 && CityStaminaSystem.Now(data, tired, "Stamina", now.AddMinutes(61)).Value == 210 && CityStaminaSystem.Now(data, tired, "Stamina", now.AddMinutes(240 + 180)) is { Value: 240, Back: 10 }, "domain stamina: one point every 6 minutes, then the reserve");

        // --- street events
        var ready = new Dictionary<string, double>();
        Outcome Say(PlayerProfile who, (int Bits, string Hex) call, double clock) => CityEventSystem.Handle(data, who, 4, CityEventSystem.StateFn, new RpcReader(new BitReader(Convert.FromHexString(call.Hex)), call.Bits), ready, clock)!;
        Outcome Available(double clock) => CityEventSystem.Handle(data, p, 4, CityEventSystem.IsReadyFn, Read(w => new RpcWriter(w).Name("CityEvent_Gardua_VT_003_003")), ready, clock)!;
        expect(Event.Select(e => Say(p, e, 0)).Select(o => o.Messages.Count > 0).SequenceEqual([false, false, true, false]), "an event is paid once, at its end");
        ready.Clear();
        var paid = Say(p, Event[2], 1000);
        expect(paid.Player is not null && (paid.Player!.Items ?? []).Single(i => i.ItemId.Equals("Item_reduce_sin", StringComparison.OrdinalIgnoreCase)).Amount == 2, $"reward of the event: {paid.Description}");
        expect(Say(p, Event[2], 2000).Player is null && Available(2000).Player is null && Available(502000).Player is not null, "it comes back after its time");
        expect(data.City.Events.Values.All(e => CityEventSystem.Rewards(e).Count == 1), "every event has a reward");
    }

    static void Taxi(GameDataManager data, Action<bool, string> expect, PlayerProfile p)
    {
        var t = data.Taxi;
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        expect(t.Places.Count == 90 && t.Fares.Count == 7 && t.Ratings.Count == 6 && t.Drivers.Count == 5 && t.Vehicles.Count == 12 && t.Orders.Count == 1 && t.Curve.Count == 6, "taxi tables");
        expect(t.RatingOf(1000) == 5 && t.RatingOf(410) == 3 && t.RatingOf(0) == 0 && Math.Abs(t.RatingOf(275) - 2) < 1e-9, "taxi rating curve");
        var ride = new TaxiSystem.Ride();
        var who = p;
        Outcome Ask(int type, params object[] values)
        {
            var step = TaxiSystem.Handle(data, who, 4, TaxiSystem.RequestFn, Read(w => new RpcWriter(w).Int32(type).VarList(values)), ride, now)!.Value;
            ride = step.Ride;
            who = step.Outcome.Player ?? who;
            return step.Outcome;
        }
        expect(Ask(4, 1, "Vehicle007").Player is null, "nothing to charge before a trip");
        expect(Ask(0).Player is not null && ride.Phase == TaxiSystem.Phase.Waiting, "taxi starts");
        expect(Ask(0).Player is null, "taxi starts once");
        var random = new Random(5);
        for (int i = 0; i < 300; i++)
        {
            var from = t.Places[random.Next(t.Places.Count)];
            var found = TaxiSystem.Match(data, who, ride, (from.X, from.Y), random)!.Value.Ride;
            if (found.Guest == found.Target || TaxiSystem.Worth(data, who, found, "") is < 1 or > 20) { expect(false, $"taxi order {found}"); break; }
        }
        ride = TaxiSystem.Match(data, who, ride, (t.Places[0].X, t.Places[0].Y), random)!.Value.Ride;
        expect(Ask(2, 5, 0).Player is null, "no arrival without a passenger");
        expect(Ask(2, 3, 0).Player is not null && Ask(3, 800).Player is not null && Ask(3, 900).Player is not null && ride.Satisfaction == 800, "patience never grows");
        expect(Ask(2, 5, 0).Player is not null, "arrival");
        int worth = TaxiSystem.Worth(data, who, ride, "Vehicle026");
        expect(worth == TaxiSystem.Worth(data, who, ride, "Vehicle007") + 2, "the car adds its points");
        var paid = Ask(4, 1, "Vehicle026");
        expect(paid.Player is not null && (who.Items ?? []).Where(i => i.ItemId.Equals("fons", StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount) - (p.Items ?? []).Where(i => i.ItemId.Equals("fons", StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount) == worth * 1000L, $"taxi pays 1000 fons a point: {paid.Description}");
        expect(who.Events!.Taxi is { Finished: 11 } d && Math.Abs(d.Rating - 4.04) < 1e-6 && TycoonSystem.Count(who, "TaxiGameplayFinishedCnt") == 1 && ride.Phase == TaxiSystem.Phase.Waiting, "the trip counts and the next one is looked for");
        expect(Ask(4, 1, "Vehicle026").Player is null, "a trip is charged once");
        expect(Ask(1).Player is not null && ride.Phase == TaxiSystem.Phase.None, "taxi ends");
    }

    static void Orders(GameDataManager data, Action<bool, string> expect, PlayerProfile p)
    {
        var t = data.Orders;
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        expect(t.Points.Count == 15 && t.Vehicles.Count == 2 && t.Fixed.Count == 2 && t.PointCount == 6 && t.Grades.SequenceEqual([90, 80, 60, 0]), "delivery tables");
        expect(t.Points.Values.SelectMany(x => x.Orders).All(o => t.Orders[o.Order] is var d && data.World.Quests.ContainsKey(d.Quest) && d.Pay.ContainsKey(o.Journey) &&
            t.Durability.ContainsKey((d.Goods, o.Journey)) && t.Time.ContainsKey((d.Goods, o.Journey))), "every delivery has quest, pay and goods");
        var random = new Random(3);
        for (int i = 0; i < 60; i++)
        {
            var day = OrderSystem.Refresh(data, p, now.AddDays(i), random).Events!.Orders!;
            if (day.Points.Count(x => !x.Special) != 6 || day.Points.Select(x => x.Point).Distinct().Count() != day.Points.Count ||
                !t.Fixed.All(f => day.Points.Any(x => x.Point.Equals(f, StringComparison.OrdinalIgnoreCase)))) { expect(false, $"delivery places of day {i}"); break; }
        }
        var who = OrderSystem.Refresh(data, p, now, random);
        expect(ReferenceEquals(OrderSystem.Refresh(data, who, now, random), who), "places stay the whole day");
        var job = new OrderSystem.Job();
        Outcome Take((OrderSystem.Job Job, Outcome Outcome)? step)
        {
            if (step is not { } s) return Outcome.Refuse("nothing");
            job = s.Job;
            who = s.Outcome.Player ?? who;
            return s.Outcome;
        }
        Outcome Ask(int type, params object[] values) =>
            Take(OrderSystem.Handle(data, who, 4, OrderSystem.RequestFn, Read(w => new RpcWriter(w).Int32(type).VarList(values)), job, now, random));
        Outcome Board(string van) => Take(OrderSystem.Handle(data, who, 3, OrderSystem.BoardedFn, Read(w => { w.WriteBits(1, 2); new RpcWriter(w).Name(van); }), job, now, random));
        foreach (int late in new[] { 0, 5000 })
        {
            var point = who.Events!.Orders!.Points.First(x => !x.Done && !x.Special);
            var order = t.Orders[point.Order];
            expect(Ask(2, point.Point).Player is null, "no pay before the delivery");
            expect(Ask(14, point.Point).Player is not null && job.Phase == OrderSystem.Phase.Loading, "delivery taken");
            who = QuestSystem.StartNow(data, who, order.Quest, []);
            expect(Board("Vehicle007").Player is null && job.Phase == OrderSystem.Phase.Loading, "another car does not count");
            expect(Board(t.Vehicles[0]).Player is not null && job.Phase == OrderSystem.Phase.Driving, "van taken");
            expect(who.Quests!.Any(q => data.World.Quests[order.Quest].Next.Contains(q.QuestId)), "transport quest");
            expect(OrderSystem.Arrive(data, who, job, (order.X + 9000, order.Y), now, random) is null, "not there yet");
            expect(Take(OrderSystem.Arrive(data, who, job, (order.X, order.Y), now.AddSeconds(late), random)).Player is not null, "arrival");
            int grade = late == 0 ? 0 : 2; // 50 + 50, or 50 + 20
            long before = (who.Items ?? []).Where(i => i.ItemId.Equals("fons", StringComparison.OrdinalIgnoreCase)).Sum(i => (long)i.Amount);
            var paid = Ask(2, point.Point);
            expect(paid.Player is not null && (who.Items ?? []).Where(i => i.ItemId.Equals("fons", StringComparison.OrdinalIgnoreCase)).Sum(i => (long)i.Amount) - before >= order.Pay[point.Journey].Points[grade] * 1000L, $"delivery pay: {paid.Description}");
            expect(who.Events!.Orders!.Points.First(x => x.Point == point.Point).Done && who.Quests!.Count == 0 && Ask(2, point.Point).Player is null && Ask(14, point.Point).Player is null, "a delivery is paid once");
        }
        expect(TycoonSystem.Count(who, "TakeOrders") == 2 && who.Events!.Orders!.Finished == 2, "deliveries counted");
    }

    static void Tasks(GameDataManager data, Action<bool, string> expect, PlayerProfile p)
    {
        Outcome Claim(PlayerProfile who, params object[] ids) =>
            EventSystem.Handle(data, who, 4, EventSystem.CityFn, Read(w => new RpcWriter(w).Int32(0).VarList(ids)), DateTimeOffset.UtcNow, new Random(1))!;
        expect(data.Events.City.Count == 5 && EventSystem.ReadyCity(data, p).Count == 0 && Claim(p, "ActCityGameplayQuest01").Player is null, "city tasks start empty");
        var busy = TycoonSystem.Add(TycoonSystem.Add(TycoonSystem.Add(p, "TaxiGameplayFinishedCnt"), "TakeOrders"), "CommonStaminaUsed", 299);
        expect(EventSystem.ReadyCity(data, busy).Count == 2, "taxi and delivery tasks are ready, stamina is not");
        busy = TycoonSystem.Add(busy, "CommonStaminaUsed");
        var rows = EventSystem.Rows(data, busy).Where(r => r.Id.StartsWith("ActCity", StringComparison.Ordinal)).ToList();
        expect(rows.Count(r => r.State == 2) == 3, "rows of the city tasks");
        var one = Claim(busy, "ActCityGameplayQuest01");
        expect(one.Player is { Items.Count: > 0 } && Claim(one.Player!, "ActCityGameplayQuest01").Player is null, $"one city task: {one.Description}");
        var all = Claim(one.Player!, 2, "ActCityGameplayQuest02", "ActCityGameplayQuest05");
        expect(all.Player is not null && EventSystem.ReadyCity(data, all.Player!).Count == 0, $"all city tasks: {all.Description}");
    }

    /// <summary>What has a state of its own survives closing the database, two fish of one species included (E-24).</summary>
    static void Kept(GameDataManager data, Action<bool, string> expect)
    {
        string path = Path.Combine(Path.GetTempPath(), $"mint-city-{Guid.NewGuid():N}.json");
        try
        {
            PlayerDatabase Open() => new("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, skipTutorialForNewPlayers: false, starter: RewardSystem.DefaultStarter);
            string fish = data.Fishing.Fish.Keys.First();
            var items = new List<PlayerItem>
            {
                new("gold", 50, 901, 7), new(fish, 1, 902, 8, 120.5f), new(fish, 1, 903, 9, 80.25f, true),
                new("FishRod01", 1, 904, 10, Equipped: 1), new("FishBait01", 40, 905, 11),
            };
            var module = new PlayerModule("cell2_style1_1_Blue", 906, ["AtkAdd", "HPMaxAdd"], [new("CritBase", 0.012f)], 5, 30, "1051", 2, 3, true, false, [new("AtkUp", 0.02f)], 12);
            var db = Open();
            db.GetOrCreatePlayer("a");
            db.Update("a", x => x with { Items = items, Modules = [module], Events = new PlayerEvents(Fishing: new PlayerFishing([], [new("1_01", 4)], [], Exp: 109)) });
            var back = Open().GetOrCreatePlayer("a");
            expect(back.Items!.SequenceEqual(items), $"items kept: {string.Join(", ", back.Items!)}");
            expect(System.Text.Json.JsonSerializer.Serialize(back.Modules) == System.Text.Json.JsonSerializer.Serialize(new[] { module }), "modules kept");
            expect(back.Events?.Fishing is { Exp: 109, Rises: [{ Id: "1_01", Sold: 4 }] }, "fishing kept");
        }
        finally
        {
            foreach (string file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileNameWithoutExtension(path) + "*"))
                try { File.Delete(file); } catch (IOException) { }
        }
    }

    /// <summary>The net fishing event played day by day (F-250).</summary>
    static void NetFish(GameDataManager data, PlayerProfile p, Action<bool, string> expect)
    {
        var t = data.NetFishing;
        var random = new Random(7);
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        expect(t.Fish.Count == 92 && t.Tools.Count == 3 && t.Levels.Count == 8 && t.Daily.Count == 12 && t.Pools.ContainsKey("FishingSpot_sp001") && t.Tools[1].Level == 3 && t.Tools[2].Damage == 180, "net fishing tables");
        expect(data.MaleCharacters.Contains("1046") && !data.MaleCharacters.Contains("1051") && NetFishingSystem.Tools(data, "1046")[0].Object == "Default__GA_CatchFishing_Male_Harpoon_C", "tools of each sex");
        var who = NetFishingSystem.Refresh(data, p, now, random);
        expect(NetFishingSystem.Of(who).Left.Sum(f => f.Amount) == 400 && ReferenceEquals(NetFishingSystem.Refresh(data, who, now, random), who), "400 fish on the first day, only once");
        expect(NetFishingSystem.Of(NetFishingSystem.Refresh(data, who, now.AddDays(1), random)).Left.Sum(f => f.Amount) == 500, "100 more on the second");
        var renewed = NetFishingSystem.Of(NetFishingSystem.Refresh(data, who with { Events = who.Events! with { NetFishing = NetFishingSystem.Of(who) with { Level = 5 } } }, now.AddDays(21), random));
        expect(renewed is { Level: 1, Days: 1 } && renewed.Left.Sum(f => f.Amount) == 400, "the next turn starts again");
        expect(NetFishingSystem.Event(data, who, now) is { Type: "NetFishing", State: 2 } && NetFishingSystem.Event(data, who, now.AddDays(20.425)) is null, "event dates");
        string saved = System.Text.Encoding.Latin1.GetString(NetFishingSystem.Save(data, NetFishingSystem.Of(who) with { Level = 3, Claimed = [2] }));
        expect(saved.Contains("::Claimed") && saved.Contains("::Completed") && saved.Contains("::NotAchieved") && saved.Contains("NetFishingList"), "saved progress");

        NetFishingSystem.Round? round = null;
        (double, double, double)? place = (-178800, 162600, 2300);
        Outcome Ask(int function, Action<RpcWriter> write)
        {
            var step = NetFishingSystem.Handle(data, who, 4, function, Read(w => write(new RpcWriter(w))), round, place, now, random)!.Value;
            round = step.Round;
            who = step.Outcome.Player ?? who;
            foreach (var m in step.Outcome.Messages.OfType<StateRpc>()) m.Args(new RpcWriter(new BitWriter()));
            return step.Outcome;
        }
        void Hits(RpcWriter w, int tool, IReadOnlyList<int> ids)
        {
            w.Raw.WriteBit(true); w.Raw.WriteBits((ulong)tool, 2);
            w.Raw.WriteBit(true); w.Raw.WriteUInt16((ushort)ids.Count);
            foreach (int id in ids) w.Raw.WriteInt32(id);
        }
        expect(Ask(NetFishingSystem.HitFn, w => Hits(w, 0, [1])).Player is null && Ask(NetFishingSystem.GiftsFn, w => w.Int32(1)).Player is null, "nothing before a round");
        expect(Ask(NetFishingSystem.EnterFn, w => w.Name("Nowhere")).Player is null, "unknown pool");
        place = (0, 0, 0);
        expect(Ask(NetFishingSystem.EnterFn, w => w.Name("FishingSpot_sp001")).Player is null, "too far from the pool");
        place = (-178800, 162600, 2300);
        int caught = 0;
        for (int game = 0; game < 40; game++)
        {
            expect(Ask(NetFishingSystem.EnterFn, w => w.Name("FishingSpot_sp001")).Messages.Count == 2 && round is { Alive.Count: >= 3 and <= 5 }, $"round {game}");
            for (int i = 0; i < 20; i++) round = NetFishingSystem.Spawn(data, NetFishingSystem.Of(who), round!, random);
            expect(round!.Alive.Count == 40 && round.Alive.All(f => f.Hp > 0 && Math.Abs(f.X - round.Centre.X) <= 300 && Math.Abs(f.Y - round.Centre.Y) <= 450) && round.Alive.Select(f => f.Id).Distinct().Count() == 40, "forty at once");
            foreach (var kind in round.Alive.GroupBy(f => f.Fish)) expect(NetFishingSystem.Of(who).Left.First(f => f.Fish == kind.Key).Amount >= kind.Count(), "no more than are left");
            var three = round.Alive.Take(3).ToList();
            expect(Ask(NetFishingSystem.HitFn, w => Hits(w, 0, [.. three.Select(f => f.Id), 99999])).Player is not null, "harpoon");
            caught += three.Count(f => f.MaxHp <= 240);
            expect(Ask(NetFishingSystem.HitFn, w => Hits(w, 0, [round!.Alive[0].Id])).Player is null, "the tool needs its pause");
            now = now.AddSeconds(2);
            expect(Ask(NetFishingSystem.HitFn, w => Hits(w, 0, [])).Messages.Count == 1, "a miss is answered");
            if (game == 0) expect(Ask(NetFishingSystem.HitFn, w => Hits(w, 1, [round!.Alive[0].Id])).Player is null, "the net opens at level 3");
            now = now.AddSeconds(2);
            expect(Ask(FishingSystem.ExitFn, _ => { }).Player is not null && round is null, "leaving");
        }
        expect(who.Items!.Count(i => t.Fish.ContainsKey(i.ItemId)) == caught && NetFishingSystem.Of(who).Left.Sum(f => f.Amount) == 400 - caught && caught > 60, $"{caught} fish caught");
        expect(FishingSystem.Of(who) is { Level: > 1, Book.Count: > 10 }, "the fishing level goes up too");
        who = who with { Events = who.Events! with { NetFishing = NetFishingSystem.Of(who) with { Level = 3, Claimed = [] } } };
        expect(Ask(NetFishingSystem.GiftsFn, w => w.Int32(1)).Player is not null && who.Items!.Where(i => i.ItemId == "CharacterUpMaterial_lv3").Sum(i => i.Amount) >= 5 && Ask(NetFishingSystem.GiftsFn, w => w.Int32(1)).Player is null, "gifts of the levels, once");
        var pool = new NetFishingSystem.Round("x", (0, 0, 0), (300, 450), [], [], 1, now, new Dictionary<int, DateTimeOffset>());
        var aimed = NetFishingSystem.Throw(pool, 0, (-1000, 0, 1000, 315, 0), null).At;
        expect(Math.Abs(aimed.X) < 1 && Math.Abs(aimed.Y) < 1 && NetFishingSystem.Throw(pool, 1, null, null).At == (0, 0, 0), $"where a throw falls: {aimed}");
        var camera = new BitWriter();
        camera.WriteBit(true); camera.WriteBits(20, 7);
        foreach (int v in (int[])[-1000, 5, 1000]) camera.WriteBits((ulong)v & 0xFFFFF, 20);
        camera.WriteBit(true); camera.WriteUInt32(0x4000_E000);
        expect(WorldRpcRouter.ReadView(new BitReader(camera.ToRawBytes()), camera.Position) is { X: -1000, Y: 5, Z: 1000, Pitch: 315, Yaw: 90 }, "camera of the client");
        var state = new AbilitySystem.State("1046", 9, 10, [new("a", 0, 1), new("b", 1, 2)]);
        expect(state.Lend(0, []) is null && state.Lend(50, [new("c", 54, 3)]) is not null && state.Ability(50)?.Input == 54 && state.Ability(11)?.Name == "b" && state.Lend(0, []) is not null && state.Ability(50) is null, "tools are lent and given back");
    }

    static void Fishing(GameDataManager data, Action<bool, string> expect, PlayerProfile p)
    {
        var t = data.Fishing;
        var random = new Random(3);
        var now = DateTimeOffset.UtcNow;
        expect(t.Fish.Count == 125 && t.Rods.Count > 0 && t.Baits.Count > 0 && t.Places.Count == 17 && t.Rises.Count == 303 && t.Groups.Count == 24 && t.LevelExp.Count == 9 && t.Awards.Count == 14,
            $"fishing tables: {t.Fish.Count} {t.Rods.Count} {t.Baits.Count} {t.Places.Count} {t.Rises.Count} {t.Groups.Count} {t.LevelExp.Count} {t.Awards.Count}");
        expect(t.Waits.Values.All(w => w.Min > 0 && w.Max >= w.Min) && t.Fish.Values.All(f => f.Sizes.Count > 0 && f.Chance >= 0), "waits and sizes");
        // FishSellRecordArray of the capture of 27/12: three rises, [name, sold].
        var official = new BitWriter();
        FishingSystem.Properties(p with { Events = new PlayerEvents(Fishing: new PlayerFishing([], [new("1_01", 0), new("3_037", 0), new("4_021", 0)], [], Exp: 109)) })
            .First(x => x.Item1 == "FishSellRecordArray").Item2(official);
        expect(official.Position > 16 && official.ToRawBytes()[0] == 3, "fish sale record");
        var who = FishingSystem.Refresh(data, p, now, random);
        expect(FishingSystem.Of(who).Rises.Count == 3 && ReferenceEquals(FishingSystem.Refresh(data, who, now, random), who), "three fish are dearer each day");
        for (int i = 1; i < 40; i++) expect(FishingSystem.Of(FishingSystem.Refresh(data, who, now.AddDays(i), random)).Rises is { Count: 3 } r && r.Select(x => x.Id).Distinct().Count() == 3, "daily fish prices");

        var line = new FishingSystem.Line();
        Outcome Ask(int function, Action<RpcWriter> write)
        {
            var step = FishingSystem.Handle(data, who, 4, function, Read(w => write(new RpcWriter(w))), line, now, random)!.Value;
            line = step.Line;
            who = step.Outcome.Player ?? who;
            foreach (var m in step.Outcome.Messages.OfType<StateRpc>()) m.Args(new RpcWriter(new BitWriter())); // it can be written
            return step.Outcome;
        }
        string place = t.Places.Keys.First();
        expect(Ask(FishingSystem.ThrowFn, _ => { }).Player is null, "no throw away from the water");
        expect(Ask(FishingSystem.EnterFn, w => w.Name("Nowhere")).Player is null, "unknown place");
        Ask(FishingSystem.EnterFn, w => w.Name(place));
        expect(Ask(FishingSystem.ThrowFn, _ => { }).Player is null, "no throw without rod");
        who = RewardSystem.Apply(data, who, [new("FishRod01", 1), new("FishBait01", 400)]);
        Ask(FishingSystem.EnterFn, w => w.Name(place));
        expect(who.Items!.Count(i => i.Equipped == 1) == 2, "rod and bait in hand");
        long bait() => who.Items!.Where(i => i.ItemId == "FishBait01").Sum(i => i.Amount);
        for (int i = 0; i < 60; i++)
        {
            expect(Ask(FishingSystem.ThrowFn, _ => { }).Player is not null && line.Phase == FishingSystem.Phase.Waiting, "throw");
            expect(Ask(FishingSystem.PullFn, _ => { }).Player is null && Ask(FishingSystem.ResultFn, w => w.Bool(true)).Player is null, "nothing to pull before the bite");
            expect(FishingSystem.Bite(who, line, line.Number + 1) is null, "bite of another throw");
            line = FishingSystem.Bite(who, line, line.Number)!.Value.Line;
            expect(Ask(FishingSystem.PullFn, _ => { }).Player is not null, "pull");
            Ask(FishingSystem.ResultFn, w => w.Bool(i % 10 != 9));
        }
        var fish = who.Items!.Where(i => t.Fish.ContainsKey(i.ItemId)).ToList();
        expect(bait() == 340 && fish.Count == 54 && fish.All(f => f.Weight > 0 && f.Amount == 1), $"60 throws: {bait()} bait, {fish.Count} fish");
        expect(FishingSystem.Of(who) is { Level: > 1 } f1 && TycoonSystem.Count(who, "FishLevel") == f1.Level && f1.Book.Count == fish.Select(f => f.ItemId).Distinct().Count(), $"fishing level {FishingSystem.Of(who).Level}, book {FishingSystem.Of(who).Book.Count}");
        foreach (var one in fish.Take(3))
        {
            var w = new BitWriter();
            InventorySystem.WriteStackItemNetInfo(w, one);
            expect(w.Position > 900, $"fish item of {w.Position} bits");
        }
        Action<RpcWriter> Id(PlayerItem item) => w => w.ItemId(InventorySystem.StackSolt, item.Serial);
        expect(Ask(FishingSystem.LockFn, w => { Id(fish[0])(w); w.Bool(true); }).Player is not null && Ask(FishingSystem.SellFn, Id(fish[0])).Player is null, "a locked fish is not sold");
        long Coin() => who.Items!.Where(i => i.ItemId.Equals(t.Fish[fish[1].ItemId].Coin, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
        long before = Coin(), price = FishingSystem.PriceOf(t.Fish[fish[1].ItemId], fish[1].Weight);
        expect(price > 0 && Ask(FishingSystem.SellFn, Id(fish[1])).Player is not null && Coin() - before == price, $"one fish for {price}: {Coin() - before}");
        var rise = t.Rises.First(r => r.Fish == fish[2].ItemId);
        who = who with { Events = who.Events! with { Fishing = FishingSystem.Of(who) with { Rises = [new(rise.Id, 0)] } } };
        before = Coin();
        expect(Ask(FishingSystem.SellRisenFn, w => w.Int32(0)).Player is not null && Coin() > before && FishingSystem.Of(who).Rises[0].Sold > 0 && Ask(FishingSystem.SellRisenFn, w => w.Int32(5)).Player is null, "dearer fish");
        Ask(FishingSystem.SellAllFn, _ => { });
        expect(who.Items!.Count(i => t.Fish.ContainsKey(i.ItemId)) == 1 && Ask(FishingSystem.SellAllFn, _ => { }).Player is null, "all sold but the locked one");
        var award = t.Awards.First(a => a.Id == "FishingLevelReward_02");
        expect(Ask(FishingSystem.AwardFn, w => w.Name(award.Id)).Player is not null && Ask(FishingSystem.AwardFn, w => w.Name(award.Id)).Player is null, "level award once");
        expect(Ask(FishingSystem.AwardFn, w => w.Name("FishingLevelReward_10")).Player is null, "award of a level not reached");
        var rod = who.Items!.First(i => i.ItemId == "FishRod01");
        expect(Ask(FishingSystem.UnequipRodFn, Id(rod)).Player is not null && Ask(FishingSystem.ThrowFn, _ => { }).Player is null && Ask(FishingSystem.EquipRodFn, Id(rod)).Player is not null, "rod put away and taken");
    }
}
