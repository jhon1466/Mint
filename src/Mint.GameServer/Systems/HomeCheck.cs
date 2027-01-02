using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Gate;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Offline check of houses and furniture (F-247).</summary>
internal static class HomeCheck
{
    public static bool Run(GameDataManager data, Action<string> log)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        var t = data.Homes;
        Expect(t.Houses.Count == 7 && t.Plans.Count == 11 && t.Attributes.Count == 443 && t.Collection.Count == 30 && t.Special.Count == 18 && t.Motions.Count == 354 && t.MaxCount.Count == 449,
            $"tables {t.Houses.Count} {t.Plans.Count} {t.Attributes.Count} {t.Collection.Count} {t.Special.Count} {t.Motions.Count} {t.MaxCount.Count}");
        Expect(t.Furniture.GetValueOrDefault("Furniture_Bed_001") is { Type: 17, Kind: "EBed", Room: true, Figure: false }, $"bed {t.Furniture.GetValueOrDefault("Furniture_Bed_001")}");
        foreach (var (house, spots) in t.Spots)
            Expect(spots.Count(s => !t.Furniture.ContainsKey(s.Item)) <= 1, $"{house}: unknown furniture {string.Join(",", spots.Where(s => !t.Furniture.ContainsKey(s.Item)).Select(s => s.Item))}");
        Expect(data.Equipment.Modifies.ContainsKey("yaodao_0"), "attributes of the special furniture");
        // CRC32 with every letter as four bytes, computed apart in Python.
        Expect(HomeTables.Id("A", 0, 0, 0) == IdOf("A_0_0_0") && HomeTables.Id("Bed", 10.6, -3.4, 2.5) == IdOf("Bed_10_-4_2"), "id of a placed piece");
        Expect(HomeTables.Write(new Place(0, 0, 0.70710678, 0.70710678, 1, 2, 3)) == "1.000000,2.000000,3.000000|0.000000,90.000000,0.000000|1.000000,1.000000,1.000000", HomeTables.Write(new Place(0, 0, 0.70710678, 0.70710678, 1, 2, 3)));

        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var random = new Random(1);
        string room = "";
        var start = RewardSystem.Apply(data, new PlayerProfile(1, 1, "0,0,0|0,0,0|1,1,1", "x") { Characters = [new PlayerCharacter("1051"), new PlayerCharacter("1025")], RoleLevel = 20 }, [new("fons", 3_000_000), new("Furniture_Bed_001", 2)]);
        PlayerProfile Level(PlayerProfile p, int level) => p with { Events = EventSystem.Of(p) with { Tycoon = TycoonSystem.Of(p) with { Level = level } } };
        Outcome Send(PlayerProfile player, StateRpc message)
        {
            var w = new BitWriter();
            message.Args(new RpcWriter(w));
            var reader = new BitReader(w.ToRawBytes());
            var step = HomeSystem.Handle(data, player, 4, message.Function, new RpcReader(reader, w.Position), room, now, random)!.Value;
            Expect(reader.Position == w.Position, $"request {message.Function} read until {reader.Position} of {w.Position}");
            room = step.Room;
            return AccountSystem.AfterChange(data, player, step.Outcome, random);
        }
        Outcome Ask(PlayerProfile player, int type, params Wrapper[] values) => Send(player, new StateRpc(HomeSystem.RoomFn, w => w.Int32(type).Wrappers(values)));
        Outcome Buy(PlayerProfile player, string house) => Send(player, new StateRpc(HomeSystem.BuyFn, w => w.Name(house)));
        long Has(PlayerProfile? p, string id) => p?.Items?.FirstOrDefault(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase))?.Amount ?? 0;
        static bool Replied(Outcome o, int function) => o.Messages.OfType<StateRpc>().Any(m => m.Function == function);
        int Rows(PlayerProfile p, string table) => HomeSystem.Rows(table, p, data)!.Count;

        int Furniture(string house) => t.Spots[house].Where(s => t.Furniture.ContainsKey(s.Item)).DistinctBy(s => HomeTables.Id(s.Item, s.At.X, s.At.Y, s.At.Z)).Count();
        const string House = "bigword_L_1", BedItem = "Furniture_Bed_001";
        Expect(Buy(start, House).Player is null, "house without its right");
        int needed = data.Tycoon.Levels.Values.First(l => l.Rights.Contains("RealEstate_01")).Level;
        var rich = Level(start, needed);
        Expect(Buy(rich, "bigword_none").Player is null, "house that does not exist");
        // E-120: one Fons short is refused with the notice of the game, not in silence.
        var few = Buy(rich with { Items = [.. rich.Items!.Select(x => x.ItemId.Equals("fons", StringComparison.OrdinalIgnoreCase) ? x with { Amount = 199_999 } : x)] }, House);
        Expect(few.Player is null && Replied(few, AppearanceSystem.MessageFn), $"house without money: {few.Description}, {few.Messages.Count} messages");
        var bought = Buy(rich, House);
        var owner = bought.Player ?? rich;
        Expect(bought.Player is not null && Has(owner, "fons") == 2_800_000 && Replied(bought, HomeSystem.BoughtFn), $"buy: {bought.Description}, {Has(owner, "fons")} fons");
        Expect(Rows(owner, "RealEstateDataRec") == 1 && Rows(owner, "FurnitureLayoutDataRec") == Furniture(House) && Rows(owner, "RoomDecorationRec") == 1, "rows of a new house");
        Expect(Buy(owner, House).Player is null, "house bought twice");
        Expect((owner.Teleports ?? []).Any(p => p.PointId == t.Houses[House].Teleport) == data.TeleportPoints.ContainsKey(t.Houses[House].Teleport), "teleport of the house");
        foreach (string any in t.Houses.Keys)
        {
            var rows = HomeSystem.Rows("FurnitureLayoutDataRec", Buy(Level(RewardSystem.Apply(data, start, [new("fons", 100_000_000)]), 60), any).Player ?? start, data)!;
            Expect(rows.Count == Furniture(any) && rows.Select(r => r[0]).Distinct().Count() == rows.Count, $"furniture of {any}: {rows.Count} of {Furniture(any)}");
        }
        Expect(Send(owner, new StateRpc(HomeSystem.ShowFn, w => w.Name(House))).Player is not null && Send(owner, new StateRpc(HomeSystem.ShowFn, w => w.Name("bigword_LL_1"))).Player is null, "house shown");

        // Placing, moving and storing a bed.
        var here = HomeSystem.Transform(new Place(0, 0, 0, 1, 100, 200, 300));
        var there = HomeSystem.Transform(new Place(0, 0, 0, 1, 150, 200, 300));
        // The order in which the game reads them (0xA0F3280): piece, where it was, where it goes, the same again, house, and two more that Mint does not need (E-146).
        Wrapper[] Lay(string item, Wrapper from, Wrapper to) => [Wrapper.Name(item), from, to, to, Wrapper.Name(House), Wrapper.Int32(0), Wrapper.Bool(false)];
        Expect(Ask(owner, HomeSystem.PlaceItem, Lay(BedItem, here, here)).Player is null, "furniture outside of the house");
        Ask(owner, HomeSystem.EnterRoom, Wrapper.Name(House));
        Expect(room == House, $"in room {room}");
        var laid = Ask(owner, HomeSystem.PlaceItem, Lay(BedItem, here, here));
        var with = laid.Player ?? owner;
        Expect(Has(with, BedItem) == 1 && Rows(with, "FurnitureLayoutDataRec") == Rows(owner, "FurnitureLayoutDataRec") + 1 && HomeSystem.Of(with).Comfort == HomeSystem.Of(owner).Comfort + t.Attributes[BedItem].Comfort, $"bed: {laid.Description}");
        // What the screen of the house reads: written as the official server does (F-370).
        string Bits(StateField field) { var w = new BitWriter(); field.Write(w); var raw = w.ToRawBytes(); return string.Concat(Enumerable.Range(0, w.Position).Select(i => raw[i / 8] >> (i % 8) & 1)); }
        PlayerProfile Furnished(params string[] items) => owner with { Events = (owner.Events ?? PlayerEvents.Empty) with { Home = HomeSystem.Of(owner) with { Houses = [House], Placed = [.. items.Select(i => new PlacedFurniture(House, i, [0, 0, 0, 1, 0, 0, 0, 1, 1, 1]))] } } };
        if (File.Exists("temp/room_official.txt"))
        {
            string official = File.ReadAllText("temp/room_official.txt"), ours = Bits(HomeSystem.Rooms(data, Furnished("SF_0010", "Furniture_cabinet_0012", "Furniture_teapoy_006", "Furniture_Ornament_051_TV", "SF_0018", "SF_0001",
                "Furniture_Chair_001", "Furniture_Bed_001", "SF_0016", "SF_0012", "SF_0003", "SF_0002")));
            // The saved evidence lacks the piece that was split between two packets: all the rest has to be equal around that gap.
            int head = official.Zip(ours).TakeWhile(p => p.First == p.Second).Count(), tail = official.Reverse().Zip(ours.Reverse()).TakeWhile(p => p.First == p.Second).Count();
            Expect(ours.Length - official.Length == 257 && head + tail >= official.Length, $"rooms: {ours.Length} bits, official {official.Length}, equal {head} and {tail}");
        }
        var told = new List<Outgoing>();
        HomeSystem.Follow(data, owner, with, told);
        Expect(told is [StateField { Handle: HomeSystem.RoomsHandle } news] && Bits(news) != Bits(HomeSystem.Rooms(data, owner)), "comfort of the house after placing a piece");
        Expect(Ask(with, HomeSystem.PlaceItem, Lay(BedItem, here, here)).Player is null or { Items: not null } && Has(Ask(with, HomeSystem.PlaceItem, Lay(BedItem, here, here)).Player ?? with, BedItem) == 1, "the same bed again takes nothing");
        var moved = Ask(with, HomeSystem.PlaceItem, Lay(BedItem, here, there));
        Expect(Has(moved.Player, BedItem) == 1 && HomeSystem.Of(moved.Player ?? with).Placed.Count(p => p.Item == BedItem) == 1 && HomeSystem.Of(moved.Player ?? with).Placed.Any(p => p.At[4] == 150), $"move: {moved.Description}");
        var stored = Ask(moved.Player ?? with, HomeSystem.StoreItem, Wrapper.Name(BedItem), there, Wrapper.Name(House));
        Expect(Ask(with, HomeSystem.PlaceItem, Wrapper.Name(BedItem), here, there, there, Wrapper.Name("bigword_LL_1"), Wrapper.Int32(0), Wrapper.Bool(false)).Player is null, "furniture for another house");
        Expect(Has(stored.Player, BedItem) == 2 && Replied(stored, HomeSystem.RoomReplyFn) && HomeSystem.Of(stored.Player ?? with).Comfort == HomeSystem.Of(with).Comfort, $"store: {stored.Description}");
        Expect((stored.Player?.Obtained?.GetValueOrDefault(BedItem.ToLowerInvariant()) ?? 0) == 2, "stored furniture counts as new");
        Expect(Ask(owner, HomeSystem.PlaceItem, Lay("gold", here, here)).Player is null && Ask(owner, HomeSystem.PlaceItem, Lay("Furniture_Bed_002", here, here)).Player is null, "furniture that is not in the bag");
        bool refused = false;
        try { Ask(owner, HomeSystem.PlaceItem, Lay(BedItem, here, HomeSystem.Transform(new Place(0, 0, 0, 1, double.NaN, 0, 0)))); } catch (InvalidDataException) { refused = true; }
        Expect(refused, "a place that is not a number");

        // A shelf with figures.
        string shelf = t.Furniture.Values.First(f => f.Kind == "EHandmadeShelf" && f.Room).Id, figure = t.Furniture.Values.First(f => f.Figure).Id;
        var collector = RewardSystem.Apply(data, owner, [new(shelf, 1), new(figure, 1)]);
        var set = Ask(collector, HomeSystem.PlaceItem, Lay(shelf, here, here)).Player!;
        var place = HomeSystem.Vector(100, 200, 300);
        var full = Ask(set, HomeSystem.PutFigure, Wrapper.Name(shelf), place, Wrapper.Name(figure), Wrapper.Int32(2));
        Expect(Has(full.Player, figure) == 0 && HomeSystem.Of(full.Player ?? set).Placed[^1].Shelf?.GetValueOrDefault(2) == figure, $"figure: {full.Description}");
        Expect(Encoding.Unicode.GetString([]) == "" && HomeSystem.Rows("FurnitureLayoutDataRec", full.Player ?? set, data)![^1][5].ToString()!.Contains("{\"HandmadeItems\":[{\"index\":2,\"itemID\":\"" + figure + "\"}]}"), $"text of the shelf {HomeSystem.Rows("FurnitureLayoutDataRec", full.Player ?? set, data)![^1][5]}");
        Expect(Has(Ask(full.Player ?? set, HomeSystem.PutFigure, Wrapper.Name(shelf), place, Wrapper.Name("None"), Wrapper.Int32(2)).Player, figure) == 1, "figure back");
        Expect(Has(Ask(full.Player ?? set, HomeSystem.StoreItem, Wrapper.Name(shelf), here, Wrapper.Name("None")).Player, figure) == 1, "figures of a stored shelf");
        Expect(Ask(set, HomeSystem.PutFigure, Wrapper.Name(shelf), place, Wrapper.Name("gold"), Wrapper.Int32(2)).Player is null, "a figure that is not one");
        Expect(Has(Ask(set, HomeSystem.PutFigures, Wrapper.Name(shelf), place, new Wrapper(14, Wrapper.Name("{\"HandmadeItems\":[{\"index\":0,\"itemID\":\"" + figure + "\"}]}").Data)).Player, figure) == 0, "several figures at once");

        // Camp plans: saved, used on another ground, recovered and cleared.
        {
            var camper = full.Player ?? set;
            string Row(string item, string used, string text, Place at) => $"\x1E{item}\x1F{t.Furniture[item].Type}\x1F{used}\x1F{text}\x1F{HomeTables.Write(at)}";
            string Spots(PlayerProfile p, Func<PlacedFurniture, Place?> ground) => "CT1" + string.Concat(HomeSystem.Of(p).Placed.Where(f => f.Room == House && !t.Special.ContainsKey(f.Item))
                .Select(f => $"\x1E{f.Item}\x1F{HomeTables.Write(HomeSystem.At(f.At))}\x1F{(ground(f) is { } g ? HomeTables.Write(g) : "")}"));
            Wrapper Text(string s) => new(14, s.Length == 0 ? new byte[4] : Wrapper.Name(s).Data);
            (bool Done, string Rows, int Skipped)? Answer(Outcome o)
            {
                if (o.Messages.OfType<StateRpc>().FirstOrDefault(m => m.Function == CampSystem.ResultFn) is not { } m) return null;
                var w = new BitWriter(); m.Args(new RpcWriter(w));
                var r = new RpcReader(new BitReader(w.ToRawBytes()), w.Position);
                r.Int32(); r.Int32(); bool done = r.Bool(); r.Text(); r.Int32(); string rows = r.Text(1 << 20);
                return (done, rows, r.Int32());
            }
            Outcome Use(PlayerProfile p, string spots, string held = "CP1", int plan = 2) => Ask(p, CampSystem.Use, Wrapper.Int32(plan), Text(House), Text("CP1"), Wrapper.Int32(7), Wrapper.Int32(0), Text(spots), Text(held));
            long Pieces(PlayerProfile? p) => p is null ? -1 : (p.Items ?? []).Where(i => t.Furniture.ContainsKey(i.ItemId)).Sum(i => i.Amount) + HomeSystem.Of(p).Placed.Sum(f => 1L + (f.Shelf?.Count ?? 0) + (f.Used.Length > 0 ? 1 : 0));

            var turned = new Place(0.1, 0.2, 0.3, Math.Sqrt(0.86), 1.5, -2, 3e5);
            var back = HomeTables.Read(HomeTables.Write(turned))!.Value;
            Expect(Math.Abs(back.Qx - 0.1) + Math.Abs(back.Qy - 0.2) + Math.Abs(back.Qz - 0.3) + Math.Abs(back.Z - 3e5) < 1e-5 && HomeTables.Read("1,2|3,4,5|1,1,1") is null, $"place read again {back}");

            Expect(Answer(Ask(camper, CampSystem.Save, Wrapper.Int32(4), Text(House), Wrapper.Int32(5)))?.Done is false && Answer(Ask(camper, CampSystem.Save, Wrapper.Int32(1), Text("bigword_LL_1"), Wrapper.Int32(5)))?.Done is false, "plans that do not exist");
            var stay = Ask(camper, CampSystem.Save, Wrapper.Int32(2), Text(House), Wrapper.Int32(5)).Player ?? camper;
            int count = HomeSystem.Of(stay).Camps?.FirstOrDefault()?.Pieces?.Count ?? 0;
            Expect(count > 1 && Rows(stay, CampSystem.Table) == count && HomeSystem.Rows(CampSystem.Table, stay, data)![0][6].ToString()!.Contains(House + "2"), $"saved plan: {count} pieces");
            Place Up(PlacedFurniture f, double z) => HomeSystem.At(f.At) with { Z = f.At[6] + z };
            var raised = Use(stay, Spots(stay, f => Up(f, 40)));
            Expect(Answer(raised) is { Done: true, Skipped: 0 } said && said.Rows.Split('\x1E').Length == count + 1 && HomeSystem.Of(raised.Player!).Placed.Any(f => f.Item == shelf && f.At[6] == 340 && f.Shelf?.GetValueOrDefault(2) == figure), $"plan used: {raised.Description}");
            Expect(Pieces(raised.Player) == Pieces(stay) && Has(raised.Player, figure) == 0, "a plan neither makes nor loses furniture");
            var partly = Use(stay, Spots(stay, f => f.Item == shelf ? null : Up(f, 0)));
            Expect(Answer(partly) is { Done: true, Skipped: 1 } && Has(partly.Player, shelf) == 1 && Has(partly.Player, figure) == 1 && Pieces(partly.Player) == Pieces(stay), $"a piece that does not fit: {partly.Description}");
            Expect(Answer(Use(stay, Spots(stay, f => HomeSystem.At(f.At) with { X = f.At[4] + 5 })))?.Done is false && Answer(Use(stay, "CT1"))?.Done is false && Answer(Use(stay, "none"))?.Done is false && Answer(Use(stay, Spots(stay, f => Up(f, 0)), plan: 3))?.Done is false, "false places");
            var empty = Ask(partly.Player ?? stay, CampSystem.Recover, Wrapper.Name(House), Wrapper.Int32(9), Wrapper.Int32(0), Text(Spots(partly.Player ?? stay, _ => null)));
            Expect(Answer(empty) is { Done: true, Rows: "CP1" } && Pieces(empty.Player) == Pieces(stay) && HomeSystem.Of(empty.Player!).Placed.All(f => t.Special.ContainsKey(f.Item)), $"nothing fits: {empty.Description}");
            var poor = empty.Player! with { Items = [.. empty.Player.Items!.Where(i => i.ItemId != shelf)] };
            var second = Use(poor, Spots(stay, f => Up(f, 0)));
            Expect(Answer(second)?.Done is true && HomeSystem.Of(second.Player!).Placed.Count(f => !t.Special.ContainsKey(f.Item)) == count - 1 && Has(second.Player, figure) == 1, $"a plan with a piece that is no longer owned: {second.Description}");
            var still = Use(stay, Spots(stay, _ => null), "CP1" + Row(shelf, "", "", HomeSystem.At(HomeSystem.Of(stay).Placed.First(f => f.Item == shelf).At)));
            Expect(HomeSystem.Of(still.Player ?? stay).Placed.Count(f => f.Item == shelf) == 1 && Has(still.Player, shelf) == 0, "what a guest uses stays");
            var named = Send(stay, new StateRpc(CampSystem.SetNameFn, w => w.Int32(2).Text(House).Text("Mío")));
            Expect(HomeSystem.Of(named.Player ?? stay).Camps![0].Name == "Mío" && Replied(named, CampSystem.NameFn) && Send(stay, new StateRpc(CampSystem.SetNameFn, w => w.Int32(5).Text(House).Text("x"))).Player is null, "name of a plan");
            var cleared = Ask(named.Player ?? stay, CampSystem.Remove, Wrapper.Int32(2), Text(House));
            Expect(Answer(cleared)?.Done is true && Rows(cleared.Player ?? stay, CampSystem.Table) == 0 && HomeSystem.Of(cleared.Player ?? stay).Camps!.Count == 1, "plan removed");
        }

        // Collection.
        var counted = Send(owner, OpActivitySystem.HottaMessage(HomeSystem.CollectFn, 2)).Player ?? owner;
        Expect(HomeSystem.Collection(data, counted) == t.Attributes[BedItem].Collect && Rows(counted, "FurnitureActivateDataRec") == 1, $"collection {HomeSystem.Collection(data, counted)}");
        var all = counted with { Events = EventSystem.Of(counted) with { Home = HomeSystem.Of(counted) with { Collected = [.. t.Attributes.Keys] } } };
        var paid = Send(all, OpActivitySystem.HottaMessage(HomeSystem.CollectFn, 0));
        Expect(HomeSystem.Of(paid.Player ?? all).Awards.Count == t.Collection.Count(l => l.Value.Points <= HomeSystem.Collection(data, all)), $"collection rewards: {paid.Description}");
        Expect(paid.Player is null || Send(paid.Player, OpActivitySystem.HottaMessage(HomeSystem.CollectFn, 0)).Player is null, "collection rewards twice");

        // Decoration plans.
        var plan = t.Plans.Values.FirstOrDefault(p => p.Room == House && p.Id != t.Houses[House].Plan);
        if (plan is not null)
        {
            Expect(Ask(owner, HomeSystem.UsePlan, Wrapper.Name(House), Wrapper.Name(plan.Id)).Player is null, "plan that was not bought");
            var decorated = Ask(owner, HomeSystem.BuyPlan, Wrapper.Name(plan.Id));
            Expect(HomeSystem.Of(decorated.Player ?? owner).Plans.Count == 2 && Has(decorated.Player, "fons") == Has(owner, "fons") - plan.Price, $"plan: {decorated.Description}");
            var used = Ask(decorated.Player ?? owner, HomeSystem.UsePlan, Wrapper.Name(House), Wrapper.Name(plan.Id));
            Expect(HomeSystem.Rows("RoomDecorationRec", used.Player ?? owner, data)![0][1].ToString()!.Contains(plan.Id), $"plan in use: {used.Description}");
        }

        // Special pieces: levels, limits of level, rewards, cotton and attributes.
        var special = RewardSystem.Apply(data, owner, [new("Visions_furniture_11_unlock", 1), new("Visions_furniture_11_UpMaterial", 100)]);
        var before = AttributeSystem.Total(data, "1051", data.GetCharacterStats("1051", 1, 0)!, null, [], HomeSystem.Attributes(data, special));
        special = Ask(special, HomeSystem.ActivateSpecial, Wrapper.Name("SF_0011")).Player ?? special;
        var after = AttributeSystem.Total(data, "1051", data.GetCharacterStats("1051", 1, 0)!, null, [], HomeSystem.Attributes(data, special));
        Expect(MathF.Abs(after.Atk - before.Atk - 2) < 0.01f, $"attack of the blade {before.Atk} -> {after.Atk}");
        for (int i = 0; i < 12; i++) special = Ask(special, HomeSystem.UpgradeSpecial, Wrapper.Name("SF_0011")).Player ?? special;
        Expect(HomeSystem.Of(special).Special.First(s => s.Id == "SF_0011").Level == 6, $"level without the other house {HomeSystem.Of(special).Special.First(s => s.Id == "SF_0011").Level}");
        Expect(Ask(owner, HomeSystem.ActivateSpecial, Wrapper.Name("SF_0011")).Messages.Count == 1, "piece without its material");
        var ball = Ask(owner, HomeSystem.ActivateSpecial, Wrapper.Name("SF_0004")).Player;
        Expect(ball is not null, "the ball with its character");
        var ate = Ask(ball ?? owner, HomeSystem.TakeReward, Wrapper.Name("SF_0004"));
        var again = Ask(ate.Player ?? owner, HomeSystem.TakeReward, Wrapper.Name("SF_0004"));
        Expect((ate.Player?.Modules?.Count ?? 0) > 0 && (again.Player?.Modules?.Count ?? 0) == ate.Player?.Modules?.Count, $"module of the day: {ate.Description}; {again.Description}");
        now = now.AddDays(1);
        Expect((Ask(ate.Player ?? owner, HomeSystem.TakeReward, Wrapper.Name("SF_0004")).Player?.Modules?.Count ?? 0) > (ate.Player?.Modules?.Count ?? 0), "module of the next day");

        var box = RewardSystem.Apply(data, owner, [new("Visions_furniture_07_unlock", 1)]);
        box = Ask(box, HomeSystem.ActivateSpecial, Wrapper.Name("SF_0007")).Player ?? box;
        Expect(Has(Ask(box, HomeSystem.TakeReward, Wrapper.Name("SF_0007")).Player, "gold") == Has(box, "gold") + 1000, "gold of the box");
        var cosy = owner with { Events = EventSystem.Of(owner) with { Home = HomeSystem.Of(owner) with { Comfort = 100 } } };
        var flower = Ask(cosy, HomeSystem.ActivateSpecial, Wrapper.Name("SF_0010")).Player ?? cosy;
        now = now.AddDays(4);
        var cotton = Ask(flower, HomeSystem.TakeReward, Wrapper.Name("SF_0010"));
        Expect(Has(cotton.Player, "Visions_furniture_10_Output") == 1, $"cotton: {cotton.Description}");
        now = now.AddDays(60);
        Expect(Has(Ask(cotton.Player ?? flower, HomeSystem.TakeReward, Wrapper.Name("SF_0010")).Player, "Visions_furniture_10_Output") == 3, "cotton stops when it is full");
        int stamina = CityStaminaSystem.Max(data, with, data.City.Stamina[CityStaminaSystem.City]);
        var asleep = Ask(with, HomeSystem.ActivateSpecial, Wrapper.Name("SF_0009")).Player ?? with;
        Expect(CityStaminaSystem.Max(data, asleep, data.City.Stamina[CityStaminaSystem.City]) == stamina + 15, "city stamina with the net");
        Expect(Ask(owner, HomeSystem.ActivateSpecial, Wrapper.Name("SF_0009")).Messages.Count == 1, "net without a bed");

        // Special pieces of the room and guests.
        var filled = Ask(owner, HomeSystem.PlaceSpecials).Player ?? owner;
        int pieces = HomeSystem.Of(filled).Placed.Count(p => t.Special.ContainsKey(p.Item));
        Expect(pieces == t.SpecialSpots[House].Count && Rows(Ask(filled, HomeSystem.StoreSpecials).Player ?? owner, "FurnitureLayoutDataRec") == Rows(owner, "FurnitureLayoutDataRec"), $"{pieces} special pieces");
        // E-124: house first, then the character, as the game sends it (log of 01/01 15:03:36).
        Expect(t.Guests.Count == 18 && t.Guests["1075"] is { Level: 4, Gender: 2, Affinity: "1075" } && t.Points.Count == 42, $"{t.Guests.Count} guests, {t.Points.Count} points");
        foreach (var h in t.Houses.Values)
            Expect(h.Guests > 0 && h.Arrive.Concat(h.Stay).All(t.Points.ContainsKey) && h.Arrive.Count > 0 && h.Stay.Count > 0, $"{h.Id}: places of the guests");
        PlayerProfile Friends(PlayerProfile p, int level, params string[] who) => p with
        {
            Characters = [.. p.Characters!.Where(c => !who.Contains(c.CharacterId)), .. who.Select(w => new PlayerCharacter(w))],
            Likeability = (p.Likeability ?? PlayerLikeability.Empty) with { Roles = [.. who.Select(w => new LikeabilityRole(t.Guests[w].Affinity, 0, level))] },
        };
        Wrapper[] Move(string house, string who, int place) => [Wrapper.Name(house), Wrapper.Name(who), Wrapper.Int32(place)];
        var near = Friends(owner, 4, "1075", "1019", "1071");
        var guest = Ask(near, HomeSystem.Invite, Move(House, "1075", 0));
        var lodged = guest.Player ?? near;
        Expect(HomeSystem.Of(lodged).Guests is [{ Room: House, Character: "1075", Index: 0 }] && TycoonSystem.Count(lodged, "InviteCharacter") == 1 && Replied(guest, HomeSystem.RoomReplyFn), $"guest: {guest.Description}");
        Expect(Ask(Friends(owner, 3, "1075"), HomeSystem.Invite, Move(House, "1075", 0)).Player is null, "guest without the affinity");
        Expect(Ask(near, HomeSystem.Invite, Move(House, "1075", 1)).Player is null && Ask(near, HomeSystem.Invite, Move("bigword_LL_1", "1075", 0)).Player is null
            && Ask(near, HomeSystem.Invite, Move(House, "1051", 0)).Player is null && Ask(owner, HomeSystem.Invite, Move(House, "1075", 0)).Player is null, "place, house or character that can not be");
        var changed = Ask(lodged, HomeSystem.Invite, Move(House, "1019", 0));
        Expect(HomeSystem.Of(changed.Player ?? lodged).Guests is [{ Character: "1019" }], $"one guest for another: {changed.Description}");
        var landlord = lodged with { Events = EventSystem.Of(lodged) with { Home = HomeSystem.Of(lodged) with { Houses = [House, "bigword_LL_1"] } } };
        var settled = Ask(landlord, HomeSystem.Invite, Move("bigword_LL_1", "1075", 1)).Player ?? landlord;
        Expect(HomeSystem.Of(settled).Guests is [{ Room: "bigword_LL_1", Index: 1 }], "a guest lives in one house");
        var mixed = Ask(settled, HomeSystem.Invite, Move("bigword_LL_1", "1071", 0));
        Expect(mixed.Player is null && Replied(mixed, AppearanceSystem.MessageFn) && Replied(mixed, HomeSystem.RoomReplyFn), $"guests that do not go together: {mixed.Description}");
        Expect(HomeSystem.Of(Ask(settled, HomeSystem.Invite, Move("bigword_LL_1", "1019", 0)).Player ?? settled).Guests.Count == 2, "two guests in a house for two");
        Expect(Ask(lodged, HomeSystem.SendAway, Wrapper.Name("bigword_LL_1"), Wrapper.Name("1075")).Player is null
            && HomeSystem.Of(Ask(lodged, HomeSystem.SendAway, Wrapper.Name(House), Wrapper.Name("1075")).Player ?? lodged).Guests.Count == 0, "guest sent away");
        // The answer goes before the new list, or the client does not find who has to leave (E-147).
        foreach (var answer in new[] { guest, changed, Ask(lodged, HomeSystem.SendAway, Wrapper.Name(House), Wrapper.Name("1075")) })
            Expect(answer.Messages.Count >= 2 && answer.Messages[0] is StateRpc { Function: HomeSystem.RoomReplyFn } && answer.Messages.Skip(1).Any(m => m is StateRpc), "the answer about a guest goes first");
        // Beside the guest: the bits of a request of the client of 02/01 (F-371).
        var ask = new BitWriter();
        new RpcWriter(ask).Text(QuestSystem.BigWorld);
        ask.WriteBit(true);
        foreach (double v in new[] { 0, 0, 0.6241039427780505, -172803.38141101153, 118600, 10837, 1, 1, 1 }) ask.WriteUInt64(BitConverter.DoubleToUInt64Bits(v));
        new RpcWriter(ask).VarList(1);
        Expect(ask.Position == 851, $"request to go beside the guest: {ask.Position} bits");
        Outcome Beside(string room, double x) => HomeSystem.Beside(owner, new RpcReader(new BitReader(ask.ToRawBytes()), ask.Position), room, (x, 118600, 10837));
        Expect(Beside(House, -172700).Messages is [TransferOrder { LoadingType: 1, Silent: false } go] && go.Point.Transform.StartsWith("-172803.381411,118600.000000,10837.000000|0.000000,77.2", StringComparison.Ordinal), "beside the guest");
        Expect(Beside("", -172700).Player is null && Beside(House, -160000).Player is null, "moved outside of the house");
        Expect(HomeSystem.Tools.All(e => data.Kits.Of(e) is { Grants.Count: 1, Seconds: < 0 }), "water gun and spray");
        // The game opens and removes the body of a guest by itself (0xA10B640, 0xA0F6A90): one from the server would be a second one that stays (E-147).
        foreach (var answer in new[] { guest, changed, Ask(lodged, HomeSystem.SendAway, Wrapper.Name(House), Wrapper.Name("1075")) })
            Expect(answer.Messages.All(m => m is StateRpc or StateField), $"only data for the guests: {string.Join(" ", answer.Messages.Select(m => m.GetType().Name))}");
        Expect(typeof(Mint.GameServer.World.WorldServer).GetMethods(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).All(m => !m.Name.Contains("Guest")), "the server opens bodies for the guests");
        var page = Ask(owner, HomeSystem.ScreenClosed);
        Expect(Replied(page, HomeSystem.ManualFn) && Ask(page.Player ?? owner, HomeSystem.ScreenClosed) is { Player: not null, Messages.Count: 0 }, $"page of the manual once: {page.Description}");

        // Motions and food of the characters.
        var pose = t.Motions.Values.First(m => m.Character == "1019" && m.Times == 1);
        var friend = owner with { Characters = [.. owner.Characters!, new PlayerCharacter("1019")] };
        var posed = Ask(friend, HomeSystem.UseMotion, Wrapper.Name(pose.Id), Wrapper.Name("None"));
        int Affinity(PlayerProfile p) => LikeabilitySystem.Roles(data, p).Where(r => r.RoleId == "1019").Select(r => r.Level * 100000 + r.Value).FirstOrDefault();
        Expect(posed.Player is not null && Affinity(posed.Player) > Affinity(friend) && Ask(posed.Player!, HomeSystem.UseMotion, Wrapper.Name(pose.Id), Wrapper.Name("None")) is { Messages.Count: 0 } twice && Affinity(twice.Player!) == Affinity(posed.Player!), $"motion {pose.Id}");
        var fed = owner;
        for (int i = 0; i < 3; i++) { var step = Ask(fed, HomeSystem.CookReward); Expect(step.Player is not null, $"food {i}: {step.Description}"); fed = step.Player ?? fed; }
        Expect(Ask(fed, HomeSystem.CookReward).Player is null && Ask(fed, HomeSystem.CharacterCookReward, Wrapper.Name("1090")).Player is { } elyms && Ask(elyms, HomeSystem.CharacterCookReward, Wrapper.Name("1090")).Player is null
            && Has(elyms, "Food_143") == Has(fed, "Food_143") + 1, "food of the day");
        var noon = now; now = now.AddDays(1);
        Expect(Ask(fed, HomeSystem.CookReward).Player is not null, "food of the next day"); now = noon;

        // Aquarium.
        Expect(t.Feeds.Count == 2 && t.Waters.Count == 2 && t.ControllerLife == 1000 && t.ControllerWear == (2, 8) && t.ControllerPh == 0.5 && t.Weather.ContainsKey("Sunny") && data.Fishing.Curves.Count == 7, "tables of the aquarium");
        var kept = data.Fishing.Fish.Values.First(f => f.Keeping is { Weight: not null, GreatFood: false });
        var choosy = data.Fishing.Fish.Values.First(f => f.Keeping is { GreatFood: true });
        PlayerProfile Catch(PlayerProfile p, FishInfo f, uint serial, bool locked) => p with { Items = [.. p.Items ?? [], new PlayerItem(f.Id, 1, serial, 0, 3000, locked)] };
        Expect(Math.Abs(kept.Keeping!.Weight!.At(-1) - kept.Keeping.Weight.Points[0].Value) < 1e-9 && data.Fishing.Curves["Fish_HungerDamage"].At(0.75) is > 2 and < 2.2, "curves");
        var sea = RewardSystem.Apply(data, owner, [new("Furniture_Fishtank_001", 1), new("fish_feed_basic_01", 900), new("fish_feed_luxury_01", 500), new("temperature_controller", 1), new("weakly_acidic_water", 2)]);
        sea = AquariumSystem.Complete(data, Catch(Catch(Catch(sea, kept, 900001, true), choosy, 900002, true), kept, 900003, false));
        Expect(sea.Items!.First(i => i.Serial == 900001).Life is { Food: 1, Health: > 500 }, "health of a fish");
        var spot = new Place(0, 0, 0, 1, 50, 60, 70);
        var basin = Ask(sea, HomeSystem.PlaceItem, Wrapper.Name("Furniture_Fishtank_001"), HomeSystem.Transform(spot), HomeSystem.Transform(spot), HomeSystem.Transform(spot), Wrapper.Name(House));
        Expect(basin.Player is not null, $"aquarium: {basin.Description}");
        Wrapper Fish(uint serial) => new(14, Wrapper.Name($"{InventorySystem.StackSolt}-{serial}").Data);
        Wrapper Tank = Wrapper.Name("Furniture_Fishtank_001"), There = HomeSystem.Transform(spot);
        var water = Ask(basin.Player ?? sea, AquariumSystem.Ensure, Tank, There).Player ?? sea;
        Expect(HomeSystem.Rows("FishKeepFishTankDataRec", water, data) is [var first] && (uint)first[0].Int == HomeTables.Id("Furniture_Fishtank_001", 50, 60, 70), "row of the aquarium");
        var one = Ask(water, AquariumSystem.Put, Tank, There, Fish(900001));
        var two = Ask(one.Player ?? water, AquariumSystem.Put, Tank, There, Fish(900002)).Player ?? water;
        Expect(Ask(two, AquariumSystem.Put, Tank, There, Fish(900003)).Player is { } same && HomeSystem.Of(same).Tanks![0].Fish.Count == 2 && Ask(two, AquariumSystem.Put, Tank, There, Fish(900001)).Player is { } repeated && HomeSystem.Of(repeated).Tanks![0].Fish.Count == 2, "fish that is not marked, or is already there");
        Expect(AquariumSystem.Swims(two.Items!.First(i => i.Serial == 900001)) && one.Messages.OfType<ItemNotice>().Count() == 2, "fish in the water");
        PlayerItem Of(PlayerProfile p, uint serial) => p.Items!.First(i => i.Serial == serial);
        now = noon.AddHours(100);
        var hungry = Ask(two, AquariumSystem.Ensure, Tank, There).Player ?? two;
        Expect(Of(hungry, 900001).Life!.Food < 0.6 && HomeSystem.Of(hungry).Tanks![0].Time == noon.AddHours(100).ToUnixTimeSeconds(), $"hunger {Of(hungry, 900001).Life}");
        var auto = Ask(two with { }, AquariumSystem.Automatic, Tank, There, Wrapper.Int32(1), Wrapper.Int32(1)).Player ?? two;
        now = noon.AddHours(200);
        var cared = Ask(auto, AquariumSystem.Ensure, Tank, There).Player ?? auto;
        Expect(Of(cared, 900001).Life!.Food > 0.98 && Of(cared, 900002).Life!.Food > 0.98 && Has(cared, "fish_feed_basic_01") < 900 && Has(cared, "fish_feed_luxury_01") < 500 && Has(cared, "temperature_controller") == 0
            && HomeSystem.Of(cared).Controller is > 0 and < 1000, $"care {Of(cared, 900001).Life} {Of(cared, 900002).Life} {Has(cared, "fish_feed_basic_01")} {Has(cared, "fish_feed_luxury_01")} {HomeSystem.Of(cared).Controller}");
        now = noon.AddHours(100 + 24 * 60);
        var dead = hungry;
        for (int i = 0; i < 9; i++) dead = Ask(dead, AquariumSystem.Ensure, Tank, There).Player ?? dead;
        Expect(Of(dead, 900001).Life is { Health: 0, Food: 0 }, $"nobody cared {Of(dead, 900001).Life}");
        Expect(Ask(dead, AquariumSystem.Remove, Fish(900001)).Player is { } clean && clean.Items!.All(i => i.Serial != 900001) && HomeSystem.Of(clean).Tanks![0].Fish.Count == 1, "dead fish out");
        now = noon;
        Expect(Ask(two, AquariumSystem.Acidity, Tank, There, Wrapper.Int32(0), Wrapper.Float(200)).Player is { } sour && Math.Abs(HomeSystem.Of(sour).Tanks![0].Ph - 7.5) < 0.001 && Has(sour, "weakly_acidic_water") == 1, "water");
        Expect(Ask(two, AquariumSystem.TakeOut, Tank, There, Fish(900001)).Player is { } dry && !AquariumSystem.Swims(Of(dry, 900001)) && HomeSystem.Of(dry).Tanks![0].Fish.Count == 1, "fish out");
        Expect(Ask(two, AquariumSystem.ChangeStyle, Tank, There, Wrapper.Int32(1)).Player is { } other && HomeSystem.Of(other).Tanks![0] is { Style: 1, Fish.Count: 0 }, "style");
        var next = new Place(0, 0, 0, 1, 90, 60, 70);
        var carried = Ask(two, HomeSystem.PlaceItem, Tank, There, HomeSystem.Transform(next), HomeSystem.Transform(next), Wrapper.Name(House)).Player ?? two;
        Expect(HomeSystem.Of(carried).Tanks![0].At[4] == 90 && Of(carried, 900001).Life!.At![4] == 90, "aquarium moved");
        var emptied = Ask(two, HomeSystem.StoreItem, Tank, There).Player ?? two;
        Expect(HomeSystem.Of(emptied).Tanks!.Count == 0 && !AquariumSystem.Swims(Of(emptied, 900001)), "aquarium put away");
        string file = Path.Combine(Path.GetTempPath(), $"mint-home-{Environment.ProcessId}.db");
        try
        {
            const string Transform = "0,0,0|0,0,0|1,1,1", Pawn = "/Game/X.X_C";
            var store = new PlayerDatabase(Transform, Pawn, file);
            store.GetOrCreatePlayer("u");
            store.Update("u", p => p with { Items = two.Items, NextItemSerial = 900010 });
            Expect(new PlayerDatabase(Transform, Pawn, file).FindPlayer("u")?.Items?.FirstOrDefault(i => i.Serial == 900001)?.Life is { At.Count: 10, Tank: "Furniture_Fishtank_001" }, "fish kept in the database");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); foreach (string f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(file) + "*")) try { File.Delete(f); } catch (IOException) { } }

        // The live tables follow the changes, and also lose the row of what was stored.
        var sync = new RecordSync(owner, data);
        int added = sync.Update(with, data).Count, removed = sync.Update(owner, data).Count;
        Expect(added > 0 && removed > 0 && sync.Update(owner, data).Count == 0, $"live tables {added} {removed}");
        // Login of an account without a house, as in the official captures.
        var login = HomeSystem.Properties(data, start).ToDictionary(p => p.Item1, p => { var w = new BitWriter(); p.Item2(w); return w.ToRawBytes(); });
        Expect(login["SaveDecorationPlan"].SequenceEqual(new byte[2]) && login["FurnitureActivateStates"].Length >= 2 && login["MaxComfort"].SequenceEqual(new byte[4]) && login["InviteCharacterDataArray"].SequenceEqual(new byte[2]) && login["CurDecorationPlans"][0] == 5,
            $"login {string.Join(" ", login.Select(l => $"{l.Key}={Convert.ToHexString(l.Value)[..Math.Min(8, l.Value.Length * 2)]}"))}");

        foreach (string f in failures) log($"FAIL {f}");
        log(failures.Count == 0 ? "home-check: PASS" : $"home-check: {failures.Count} failures");
        return failures.Count == 0;
    }

    static uint IdOf(string text)
    {
        var bytes = text.SelectMany(c => new byte[] { (byte)c, 0, 0, 0 }).ToArray();
        uint crc = 0xFFFFFFFF;
        foreach (byte b in bytes) { crc ^= b; for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xEDB88320 & (uint)-(int)(crc & 1)); }
        return crc ^ 0xFFFFFFFF;
    }
}
