using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;
using Park = Mint.GameServer.Systems.PukalandSystem;

namespace Mint.GameServer.Systems;

/// <summary>Every game and ride of the park, from the request to the reward (E-84).</summary>
internal static class PukalandCheck
{
    /// <summary>EHTPukalandMiniGameType, as the client numbers it.</summary>
    static readonly string[] Kinds = ["None", "MineRollerCoaster", "GiantPendulum", "DropTower", "HauntedHouse", "GingerbreadStack", "BananaToss", "OctopusSpinCup", "Mole", "AirGun", "Maze", "DartToss", "MatchingGame"];

    public static void Run(GameDataManager data, PlayerProfile p, Action<bool, string> expect)
    {
        var random = new Random(7);
        var now = new DateTimeOffset(2026, 12, 31, 15, 0, 0, TimeSpan.Zero);
        var t = data.Pukaland;
        long Has(PlayerProfile who, string item) => (who.Items ?? []).Where(i => i.ItemId == item).Sum(i => i.Amount);
        PlayerProfile Give(PlayerProfile who, string item, long amount) => RewardSystem.Apply(data, who, [new(item, amount)]);
        var poor = p with { Items = [], Events = PlayerEvents.Empty, Quests = [], CompletedQuests = [], RoleLevel = 30 };
        var rich = Give(poor, "Fons", 100_000);
        var (fons, empty) = (rich, poor);
        PlayerProfile Inside(PlayerProfile who) => who with { Events = EventSystem.Of(who) with { Clones = CloneSystem.Of(who) with { Inside = CloneTables.House } } };
        House(data, fons, expect);

        static RpcReader Args(Action<RpcWriter> write) { var w = new BitWriter(); write(new RpcWriter(w)); return new RpcReader(new BitReader(w.ToRawBytes()), w.Position); }
        (Outcome Outcome, Park.Game? Playing) Answer(PlayerProfile who, Park.Game? playing, DateTimeOffset at, (double, double, double)? place, int type, params Wrapper[] values) =>
            Park.Handle(data, who, 4, Park.RequestFn, Args(OpActivitySystem.HottaMessage(Park.RequestFn, type, values).Args), playing, place, at, random)!.Value;
        // E-92: the client puts and takes away the scenery of each game; only the hedges of the maze are asked for.
        (Outcome Outcome, Park.Game? Playing) Ask(PlayerProfile who, Park.Game? playing, DateTimeOffset at, (double, double, double)? place, int type, params Wrapper[] values)
        {
            var got = Answer(who, playing, at, place, type, values);
            if (type is not (Park.Walls or Park.Handler)) expect(!got.Outcome.Messages.OfType<LayerRpc>().Any(), $"message {type} of the park touches the scenery");
            return got;
        }
        (int Type, List<Wrapper> Values)? Reply(Outcome outcome, int type) => outcome.Messages.OfType<StateRpc>().Where(m => m.Function == Park.ReplyFn).Select(m => Args(m.Args).HottaMessage())
            .Where(m => m.Type == type).Select(m => ((int, List<Wrapper>)?)m).FirstOrDefault();
        Park.Result Made(PukalandGame g, byte[] token, string grade, int score, bool completed = true, bool challenge = false, bool depleted = false) =>
            new(token, g.Id, g.Type, "None", grade, score, 0, completed, true, g.Trial, challenge, false, depleted, false, []);

        expect(t.Games.Count == 16 && t.Rides.Count == 6 && t.Punches.Count == 135 && t.Tasks.Count == 129 && t.Pages.Count == 18, $"park tables: {t.Games.Count} {t.Rides.Count} {t.Punches.Count} {t.Tasks.Count} {t.Pages.Count}");
        expect(t.Tasks.Values.All(q => data.DropGroups.ContainsKey(q.Drop) && q.Punches.All(t.Punches.ContainsKey)), "park tasks with their stamps and rewards");
        expect(t.Pages.SelectMany(q => q.Grades.Concat(q.Others)).ToHashSet().SetEquals(t.Tasks.Keys), "every park task is on a page");
        expect(t.Games.Values.SelectMany(g => g.Effects.Concat(Park.ToolOf(g) is { } tool ? [tool.Effect] : [])).All(e => data.Kits.Of(e) is not null), "park effects are in the tables");
        expect(t.Games["MineRollerCoaster_01"].Layers.All(data.World.LayerNames.ContainsKey) && data.World.LayerNames.Keys.Count(k => k.StartsWith("W_Pukaland_Maze_")) == 15, "layers of the mine and the maze");

        foreach (var g in t.Games.Values)
        {
            var door = g.Entrance;
            (rich, poor) = (fons, empty);
            if (g.Type == "HauntedHouse")
            {
                expect(Reply(Ask(rich, null, now, door, Park.Start, Wrapper.Name(g.Id)).Outcome, Park.Started)?.Values[2].Number == Park.OutsideRange, $"{g.Id}: from outside");
                (rich, poor) = (Inside(rich), Inside(poor));
            }
            var began = Ask(rich, null, now, door, Park.Start, Wrapper.Name(g.Id));
            var said = Reply(began.Outcome, Park.Started);
            expect(began.Playing is { Over: false } && said is { } s && s.Values.Count == 7 && s.Values[0].Word == g.Id && s.Values[1].Number == Array.IndexOf(Kinds, g.Type) && s.Values[2].Number == 0 && s.Values[3].Data.SequenceEqual(began.Playing.Token) && s.Values[6].Number == 1, $"{g.Id}: start");
            if (began.Playing is not { } game) continue;
            expect(Has(began.Outcome.Player!, "Fons") == 100_000, $"{g.Id}: starting does not charge");
            expect(Reply(Ask(rich, game, now, door, Park.Start, Wrapper.Name(g.Id)).Outcome, Park.Started)?.Values[2].Number == Park.AlreadyPlaying, $"{g.Id}: two games at once");
            if (door != default) expect(Reply(Ask(rich, null, now, (0, 0, 0), Park.Start, Wrapper.Name(g.Id)).Outcome, Park.Started)?.Values[2].Number == Park.OutsideRange, $"{g.Id}: from far away");
            var broke = Ask(poor, null, now, door, Park.Start, Wrapper.Name(g.Id));
            expect(broke.Playing is null == !g.Trial, $"{g.Id}: without money");
            var armed = Ask(rich, game, now, door, Park.Handler, Wrapper.Enum(g.Type == "DropTower" ? 4 : 7)).Playing;
            expect(armed?.Armed == (g.Type is "AirGun" or "DropTower"), $"{g.Id}: lent weapon");
            if (g.Type == "DropTower") expect(Ask(rich, armed, now, door, Park.Handler, Wrapper.Enum(5)).Playing is { Armed: false, Over: false }, $"{g.Id}: weapon given back");
            // The screen stays black until the player arrives (E-91): half a turn to the left, in the same map.
            double[] seat = [0, 0, Math.Sqrt(0.5), Math.Sqrt(0.5), door.X + 100, door.Y - 200, door.Z + 50, 1, 1, 1];
            var spot = new Wrapper(23, [.. seat.SelectMany(BitConverter.GetBytes)]);
            expect(Ask(rich, game, now, door, 4, spot, Wrapper.Enum(4)).Outcome.Messages is [TransferOrder { LoadingType: 4, Point: { Camera: { } look } there }] && there.Level == QuestSystem.MapOf(rich) && Math.Abs(look.Yaw - 90) < 0.001
                && there.Transform.StartsWith(FormattableString.Invariant($"{door.X + 100:F6},{door.Y - 200:F6},{door.Z + 50:F6}|"), StringComparison.Ordinal), $"{g.Id}: to the place of the game");
            expect(Ask(rich, game, now, (door.X + 200_000, door.Y, door.Z), 4, spot, Wrapper.Enum(4)).Outcome.Messages.Count == 0, $"{g.Id}: a place too far away");

            var end = now.AddSeconds(60);
            (Outcome Outcome, Park.Game? Playing) Send(PlayerProfile who, Park.Game? play, Park.Result r, DateTimeOffset at, byte[]? token = null) => Ask(who, play, at, door, Park.Submit, Wrapper.Guid(token ?? r.Token), Park.Write(r));
            int Verdict(Outcome o) => (int)(Reply(o, Park.Settled)?.Values[3].Number ?? -1);
            expect(Verdict(Send(rich, game, Made(g, new byte[16], "S", 100), end).Outcome) == Park.Mismatch, $"{g.Id}: result of another game");
            expect(Verdict(Send(rich, game, Made(g, game.Token, "S", 2_000_000), end).Outcome) == Park.InvalidResult, $"{g.Id}: impossible score");
            expect(Verdict(Send(rich, game, Made(g, game.Token, "S", 100), now.AddSeconds(1)).Outcome) == Park.InvalidResult, $"{g.Id}: too soon");
            expect(Verdict(Send(rich, game, Made(g, game.Token, "S", 100), now.AddSeconds(g.Longest + 1)).Outcome) == Park.Expired, $"{g.Id}: too late");
            var ended = Send(rich, game, Made(g, game.Token, "S", 100, challenge: true), end);
            if (g.Trial)
            {
                var told = Reply(ended.Outcome, Park.TrialEnded);
                expect(told is { } q && q.Values[1].Word == g.Id && q.Values[3].Number == 1 && Has(ended.Outcome.Player!, "Fons") == 100_000 && Has(ended.Outcome.Player!, "PukalandTicket") == 0, $"{g.Id}: trial");
                continue;
            }
            var after = ended.Outcome.Player!;
            var shown = Reply(ended.Outcome, Park.Settled);
            int tickets = Math.Min(g.Rewards[0] + g.FirstClear, g.MostTickets);
            expect(ended.Playing is { Over: true } && Has(after, "Fons") == 100_000 - g.Price && Has(after, "PukalandTicket") == tickets && shown is { } v && v.Values.Count == 7 && v.Values[3].Number == Park.Accepted && v.Values[6].Number == tickets, $"{g.Id}: paid and rewarded");
            if (shown is { } w)
            {
                var seen = Park.Read(w.Values[4].Data);
                expect(seen.Tickets == tickets && seen.First && seen.Validation == "Accepted" && seen.Grade == "S" && seen.Tasks.All(t.Tasks.ContainsKey) && seen.Tasks.Count >= 4, $"{g.Id}: result on the screen ({seen.Tasks.Count} tasks)");
            }
            expect(Verdict(Send(after, ended.Playing, Made(g, game.Token, "S", 100), end).Outcome) == Park.Mismatch, $"{g.Id}: the same result twice");
            expect(Park.Of(after).Records.Single() is { Grade: 1, Best: 100, Cleared: true } kept && kept.Tickets == tickets, $"{g.Id}: record");
            var worse = Ask(after, ended.Playing, end, door, Park.Start, Wrapper.Name(g.Id)).Playing!;
            var second = Send(after, worse, Made(g, worse.Token, "C", 5), end.AddSeconds(60)).Outcome.Player!;
            expect(Park.Of(second).Records.Single() is { Grade: 1, Best: 100 } && Has(second, "PukalandTicket") == tickets + g.Rewards[3], $"{g.Id}: a worse result keeps the best one");
            // Limit of the day, and the next day.
            var full = after with { Events = after.Events! with { Pukaland = Park.Of(after) with { Records = [Park.Of(after).Records[0] with { Tickets = g.DailyTickets - 1 }] } } };
            expect(Has(Send(full, worse, Made(g, worse.Token, "S", 5), end.AddSeconds(60)).Outcome.Player!, "PukalandTicket") == tickets + 1, $"{g.Id}: limit of the day");
            var tomorrow = Ask(full, ended.Playing, now.AddDays(1), door, Park.Start, Wrapper.Name(g.Id)).Playing!;
            expect(Has(Send(full, tomorrow, Made(g, tomorrow.Token, "S", 5), now.AddDays(1).AddSeconds(60)).Outcome.Player!, "PukalandTicket") == tickets + g.Rewards[0], $"{g.Id}: the next day");
            // Without lives left: it counts as a C, only where the table says so.
            var lost = Send(rich, game, Made(g, game.Token, "None", 40, completed: false, depleted: true), end);
            expect(g.Depletes ? Has(lost.Outcome.Player!, "PukalandTicket") == g.Rewards[3] : Verdict(lost.Outcome) == Park.InvalidResult, $"{g.Id}: without lives");
            var card = Give(rich, "PukalandDiscountCard", 1);
            expect(Has(Send(card, game, Made(g, game.Token, "S", 100), end).Outcome.Player!, "Fons") == 100_000 - g.Price / 10, $"{g.Id}: golden card");
            var left = Ask(rich, game, end, door, Park.Abort, Wrapper.Guid(game.Token));
            expect(left.Playing is { Over: true } && Has(left.Outcome.Player!, "Fons") == 100_000, $"{g.Id}: leaving is free");

            // Every stamp of the game completes its task, and the page pays once.
            var stamped = after;
            foreach (var punch in t.Punches.Values.Where(x => !x.Ride && x.Source == g.Id))
                stamped = Ask(stamped, ended.Playing, end, door, Park.Punched, Park.WriteReport(punch.Id, false, 0, false, g.Id, g.Type, game.Token)).Outcome.Player ?? stamped;
            var page = t.Pages.Single(x => x.Game == g.Id);
            expect(page.Grades.Concat(page.Others).All(id => Park.Rows(data, stamped).Single(r => r.Id == id).State == 2), $"{g.Id}: album complete");
            foreach (bool grades in new[] { true, false })
            {
                var claim = Park.Handle(data, stamped, 4, Park.ClaimFn, Args(x => x.Enum(page.Kind, 3).Name(g.Id).Bool(grades)), null, null, now, random)!.Value.Outcome;
                expect(claim.Player is not null && (grades ? page.Grades : page.Others).All(id => EventSystem.IsSubmitted(claim.Player!, id)), $"{g.Id}: album reward {grades}");
                if (claim.Player is not null) expect(Park.Handle(data, claim.Player, 4, Park.ClaimFn, Args(x => x.Enum(page.Kind, 3).Name(g.Id).Bool(grades)), null, null, now, random)!.Value.Outcome.Player is null, $"{g.Id}: album reward once");
            }
            var alone = t.Punches.Values.First(x => !x.Ride && x.Source == g.Id);
            expect(Ask(rich, null, now, door, Park.Punched, Park.WriteReport(alone.Id, false, 0, false, g.Id, g.Type, new byte[16])).Outcome.Player is null, $"{g.Id}: stamp without playing");

            foreach (var (item, rule) in g.Items)
            {
                var found = Ask(rich, game, end, door, Park.Found, Wrapper.Guid(game.Token), Wrapper.Name(item), Wrapper.Int64(rule.Most + 5));
                expect(Has(found.Outcome.Player!, item) == rule.Most && Ask(found.Outcome.Player!, found.Playing, end, door, Park.Found, Wrapper.Guid(game.Token), Wrapper.Name(item), Wrapper.Int64(1)).Outcome.Player is null, $"{g.Id}: {item}");
                var clean = Ask(found.Outcome.Player!, found.Playing, end, door, Park.Abort, Wrapper.Guid(game.Token)).Outcome.Player!;
                expect(Has(clean, item) == (rule.Clear ? 0 : rule.Most), $"{g.Id}: {item} after the game");
            }
        }

        (rich, poor) = (fons, empty);
        foreach (var (id, ride) in t.Rides)
        {
            byte[] request = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];
            var paid = Ask(rich, null, now, null, Park.Ride, Wrapper.Name(id), Wrapper.Guid(request));
            var said = Reply(paid.Outcome, Park.RideStarted);
            expect(Has(paid.Outcome.Player!, "Fons") == 100_000 - ride.Price && ride.Prize.All(x => Has(paid.Outcome.Player!, x.Item) == x.Amount) && said is { } s && s.Values[1].Data.SequenceEqual(request) && s.Values[2].Number == 0, $"{id}: ride");
            expect(Reply(Ask(poor, null, now, null, Park.Ride, Wrapper.Name(id), Wrapper.Guid(request)).Outcome, Park.RideStarted)?.Values[2].Number == 4, $"{id}: ride without money");
            string task = t.Pages.Single(x => x.Kind == 3 && x.Game == id).Others[0], punch = t.Tasks[task].Punches[0];
            var been = Ask(rich, null, now, null, Park.Punched, Park.WriteReport(punch, false, 0, true, id, "None", new byte[16])).Outcome.Player;
            expect(been is not null && Park.Rows(data, been).Single(r => r.Id == task).State == 2, $"{id}: stamp of the ride");
        }

        // Counters that grow between games; a late stamp corrects the screen of the result.
        var maze = t.Games["Maze_01"];
        var walk = Ask(rich, null, now, maze.Entrance, Park.Start, Wrapper.Name(maze.Id)).Playing!;
        var cards = rich;
        for (int i = 1; i <= 15; i++)
        {
            cards = Ask(cards, walk, now, null, Park.Punched, Park.WriteReport("Maze_CollectActivationProp0", true, 1, false, maze.Id, maze.Type, walk.Token)).Outcome.Player!;
            expect(Park.Rows(data, cards).Single(r => r.Id == "Maze_CollectActivationProp0") is var row && row.Done == i && row.State == (i == 15 ? 2 : 1), $"maze cards {i}");
        }
        var out1 = Ask(rich, walk, now.AddSeconds(60), null, Park.Submit, Wrapper.Guid(walk.Token), Park.Write(Made(maze, walk.Token, "B", 10)));
        var late = Ask(out1.Outcome.Player!, out1.Playing, now.AddSeconds(61), null, Park.Punched, Park.WriteReport("Maze_ReachRegion2", false, 0, false, maze.Id, maze.Type, walk.Token));
        expect(Reply(late.Outcome, Park.Stamped) is { } fixedUp && fixedUp.Values[2].Type == 36, "a late stamp corrects the result");

        // The message that the client of the player sent on entering (31/12, 14:57): five hedges up, none down.
        string[] hedges = ["W_Pukaland_Maze_A", "W_Pukaland_Maze_B", "W_Pukaland_Maze_C", "W_Pukaland_Maze_D", "W_Pukaland_Maze_E"];
        var layers = Ask(rich, null, now, null, Park.Walls, Wrapper.Name(maze.Id), Wrapper.Names(hedges), Wrapper.Names([])).Outcome.Messages.OfType<LayerRpc>().ToList();
        expect(layers.Count == 5 && layers.All(l => l.Action == QuestSystem.LayerActive), "hedges of the maze");
        expect(Ask(rich, null, now, null, Park.Walls, Wrapper.Name(maze.Id), Wrapper.Names(["Wonder_City"]), Wrapper.Names([])).Outcome.Messages.Count == 0, "only the hedges can be moved");
        // While it is played they come inside an operation: first those that go, then those that come.
        var moved = Ask(rich, walk, now, null, Park.Handler, Wrapper.Enum(3), Wrapper.Name(maze.Id), Wrapper.Names(["W_Pukaland_Maze_A_01"]), Wrapper.Names(["W_Pukaland_Maze_A_02", "W_Pukaland_Maze_B_01"])).Outcome.Messages.OfType<LayerRpc>().ToList();
        expect(moved.Count == 3 && moved.Single(l => l.Layer == data.World.LayerNames["W_Pukaland_Maze_A_01"]).Action == QuestSystem.LayerInactive && moved.Count(l => l.Action == QuestSystem.LayerActive) == 2, "hedges chosen by the game");
        // Hidden cookies: four for each account, told at the start and each time that one is found.
        int? Cookies(Outcome o) => Reply(o, 5) is { } m && m.Values[0].Word == maze.Id && m.Values[1].Number == 4 && m.Values[2] is { Type: 36, TypeName: "FHTPukalandMazeRecord" } r ? BitConverter.ToInt32(r.Data.AsSpan(^4)) : null;
        expect(Cookies(Ask(rich, null, now, maze.Entrance, Park.Start, Wrapper.Name(maze.Id)).Outcome) == 4, "cookies of a new account");
        var bitten = Ask(rich, walk, now, null, Park.Handler, Wrapper.Enum(2), Wrapper.Name(maze.Id), Wrapper.Name("Cookie"), Wrapper.Int32(1)).Outcome;
        expect(Cookies(bitten) == 3 && Cookies(Ask(bitten.Player!, null, now, maze.Entrance, Park.Start, Wrapper.Name(maze.Id)).Outcome) == 3, "a cookie that was found does not come back");
        expect(Cookies(Ask(bitten.Player!, walk, now, null, Park.Handler, Wrapper.Enum(2), Wrapper.Name(maze.Id), Wrapper.Name("Cookie"), Wrapper.Int32(9)).Outcome) == 0
            && Ask(rich, walk, now, null, Park.Handler, Wrapper.Enum(2), Wrapper.Name(maze.Id), Wrapper.Name("Cookie"), Wrapper.Int32(-5)).Outcome.Player is null, "cookies out of count");
        var mine = t.Games["MineRollerCoaster_01"];
        var cart = Ask(rich, null, now, mine.Entrance, Park.Start, Wrapper.Name(mine.Id));
        var home = new Wrapper(23, [.. new double[] { 0, 0, 0, 1, mine.Entrance.X, mine.Entrance.Y, mine.Entrance.Z, 1, 1, 1 }.SelectMany(BitConverter.GetBytes)]);
        var ridden = Ask(rich, cart.Playing, now.AddSeconds(60), null, Park.Submit, Wrapper.Guid(cart.Playing!.Token), Park.Write(Made(mine, cart.Playing.Token, "S", 9040)));
        expect(ridden.Playing is { Over: true } && Ask(ridden.Outcome.Player!, ridden.Playing, now.AddSeconds(63), mine.Entrance, Park.Move, home, Wrapper.Enum(4)).Outcome.Messages is [TransferOrder], "back to the door after the mine");
        expect(Ask(rich, cart.Playing, now, null, Park.Abort, Wrapper.Guid(cart.Playing.Token)).Playing is { Over: true }, "leaving the mine");

        // Missions that ask to play.
        var asking = data.World.Quests.Values.SelectMany(q => q.Objectives.Where(o => o.Type == "PUKALAND_MINIGAME").Select(o => (Quest: q, Goal: o))).ToList();
        expect(asking.Count > 0 && asking.All(q => q.Goal.Targets.Count == 1 && t.Games.ContainsKey(q.Goal.Targets[0])), $"missions with a park game: {asking.Count}");
        foreach (var (quest, goal) in asking)
        {
            var g = t.Games[goal.Targets[0]];
            var on = rich with { Quests = [new PlayerQuest(quest.Id, new Dictionary<string, int>(quest.Objectives.TakeWhile(o => o.Id != goal.Id).ToDictionary(o => o.Id, o => o.Amount)))] };
            var play = Ask(on, null, now, g.Entrance, Park.Start, Wrapper.Name(g.Id)).Playing!;
            var done = Ask(on, play, now.AddSeconds(60), g.Entrance, Park.Submit, Wrapper.Guid(play.Token), Park.Write(Made(g, play.Token, "A", 50))).Outcome;
            expect(QuestSystem.IsDone(done.Player!, quest.Id) || done.Player!.Quests!.Any(q => q.QuestId == quest.Id && q.Progress.GetValueOrDefault(goal.Id) >= goal.Amount), $"{quest.Id}: counts {g.Id}");
        }

        var open = Park.Handle(data, rich, 4, Park.OpenedFn, Args(_ => { }), null, null, now, random)!.Value.Outcome.Player!;
        expect(Park.Of(open).Opened && Park.Properties(open, now).Any(x => x.Name == "bConfigActPukalandHasRead"), "page of the event read");
    }

    /// <summary>The haunted house from its door to the way back (E-85).</summary>
    static void House(GameDataManager data, PlayerProfile rich, Action<bool, string> expect)
    {
        const string Street = "91000.000000,149000.000000,3100.000000|0.000000,0.000000,0.000000|1.000000,1.000000,1.000000";
        static RpcReader Args(Action<RpcWriter> write) { var w = new BitWriter(); write(new RpcWriter(w)); return new RpcReader(new BitReader(w.ToRawBytes()), w.Position); }
        var now = DateTimeOffset.UtcNow;
        var random = new Random(3);
        var own = rich with { Sex = 0, Quests = [] };
        if (CloneSystem.Handle(data, own, 4, CloneSystem.RequestFn, Args(OpActivitySystem.HottaMessage(CloneSystem.RequestFn, 0x4C, Wrapper.Name(CloneTables.House), Wrapper.Int32(1)).Args), null, 77, 0, now, random)
            is not { Run: { House: true } run, Outcome: { Player: { } entered } way }) { expect(false, "the house does not open"); return; }
        var trip = way.Messages.OfType<TransferOrder>().Single();
        expect(trip.Point.Level == CloneTables.House && trip.Point.Transform.StartsWith("-3200.51", StringComparison.Ordinal) && CloneSystem.InHouse(entered), $"way into the house: {trip.Point}");
        entered = CloneSystem.From(entered, Street);
        var team = QuestSystem.Trial(data, entered);
        expect(team is { KeepsOwnTeam: false } && team.Party(["1075", "1044"]).SequenceEqual(["1051"]) && QuestSystem.Trial(data, entered with { Sex = 1 })!.Party(["1075"]).SequenceEqual(["1046"]) && QuestSystem.Trial(data, own) is null, "the protagonist plays alone in the house");

        var open = CloneSystem.Begin(entered, data, run, 77, 0)!;
        expect(open.Messages.OfType<LayerRpc>().Count(l => l.Action == QuestSystem.LayerActive) == 3 && CloneSystem.Begin(entered, data, run, 77, 0) is null, "zones of the house");
        var w = new BitWriter();
        open.Messages.OfType<ObjectRpc>().Single().Args(new RpcWriter(w), 9);
        // Read back as the client does: message, role, state, the structure and its two lists.
        var body = new RpcReader(new BitReader(w.ToRawBytes()), w.Position);
        body.HottaMessage();
        var r = body.Raw;
        string Text() { int n = r.ReadInt32(); return System.Text.Encoding.ASCII.GetString(r.ReadBytes(n)).TrimEnd('\0'); }
        bool head = r.ReadBit() && r.ReadUInt32() == 77 && r.ReadUInt32() == 0 && r.ReadBit() && r.ReadInt32() == 0 && r.ReadUInt32() == 0 && !r.ReadBit() && !r.ReadBit() && r.ReadBit() && r.ReadPackedUInt64() == 9;
        var zones = Enumerable.Range(0, r.ReadUInt16()).Select(_ => Text()).ToList();
        int count = r.ReadUInt16();
        expect(head && zones.SequenceEqual(CloneSystem.HouseZones) && count == 2 && run.Tasks.Distinct().Count() == 2 && run.Tasks.All(CloneSystem.HouseTasks.Contains), $"data of the house: {string.Join(",", zones)}, {count} tasks");
        expect(CloneSystem.Defeated(data, entered, run, 5, 77, 0, random) is null, "a ghost that falls does not win the house");

        var key = data.Pukaland.Games["HauntedHouse_01"].Items.First(i => i.Value.Clear).Key;
        var carrying = RewardSystem.Apply(data, entered, [new(key, 2)]);
        var left = CloneSystem.Handle(data, carrying, 4, CloneSystem.ExitFn, Args(_ => { }), run, 77, 0, now, random)!.Value;
        expect(left.Run is null && !CloneSystem.InHouse(left.Outcome.Player!) && left.Outcome.Messages.OfType<TransferOrder>().Single().Point is { Level: QuestSystem.BigWorld, Transform: Street }
            && !(left.Outcome.Player!.Items ?? []).Any(i => i.ItemId == key) && QuestSystem.Trial(data, left.Outcome.Player!) is null, "out of the house: to the street, without its keys and with the own team");
        var back = CloneSystem.Out(data, carrying);
        expect(back is { Map: null, Transform: Street } && !CloneSystem.InHouse(back) && !(back.Items ?? []).Any(i => i.ItemId == key), "an account that was closed inside comes back to the street");
        // R in the haunted house: the battery leaves the bag and the client hears that it was used (E-88).
        foreach (var (gameId, thing) in new[] { ("HauntedHouse_01", "HauntedHouse_battery"), ("HauntedHouse_01", "HauntedHouse_Spray"), ("Maze_01", "Maze_magiclook") })
        {
            var holder = RewardSystem.Apply(data, entered, [new(thing, 1)]);
            var stack = holder.Items!.First(i => i.ItemId == thing);
            var round = new Park.Game(data.Pukaland.Games[gameId], new byte[16], now, new HashSet<string>());
            Outcome? Press(PlayerProfile who, Park.Game? playing) => QuickBarSystem.Handle(data, who, 4, 850, Args(x => x.ItemId(InventorySystem.StackSolt, stack.Serial).Int64(1).Wrappers(Wrapper.Name(""))), 0, new Dictionary<string, double>(), playing);
            var used = Press(holder, round);
            expect(used?.Player is { } spent && !(spent.Items ?? []).Any(i => i.ItemId == thing && i.Amount > 0) && used.Messages[0] is PlayerComponentRpc { Function: QuickBarSystem.UsedFn } && used.Messages.Count > 1,
                $"{thing} is used: {used?.Description}");
            expect(Press(used!.Player!, round)?.Player is null && Press(holder, round with { Over = true })?.Player is null && Press(holder, null)?.Player is null, $"{thing} without one left or out of its game");
        }
        expect(CloneSystem.Out(data, CloneSystem.From(carrying, null!)).Transform is { Length: > 0 }, "without a street it comes back to the door");
        expect(data.Kits.Of("GE_HauntedHouse") is not null && Park.EffectsOf(data.Pukaland.Games["HauntedHouse_01"]).Contains("GE_HauntedHouse"), "effect of the house");
    }
}
