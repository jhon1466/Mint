using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>What the guide, the pass and the achievements count of the other systems, and items thrown away.</summary>
internal static class CounterCheck
{
    public static void Run(GameDataManager data, PlayerProfile p, Action<bool, string> expect)
    {
        var random = new Random(4);
        long Feat(PlayerProfile who, string id) => who.Achievements?.FirstOrDefault(a => a.Id == id)?.Progress ?? 0;
        PlayerProfile Change(PlayerProfile before, PlayerProfile after) => AccountSystem.AfterChange(data, before, new Outcome(after, "", []), random).Player!;
        long Guide(PlayerProfile who, string id) => GuideTasks.Progress(who, data).First(g => g.Task.Id == id).Done;
        var now = DateTimeOffset.UtcNow;

        // Every achievement of these kinds is counted.
        var counted = new HashSet<string> { "EquipmentFixed", "ProactiveSkillUpgrade", "LikeabilityLevel", "LikeabilityFixedLevel", "LikeabilityGiveGift", "BuyVehicle", "BuyRealEstate",
            "FurnitureUpgrade", "CommonStaminaConsumed", "CityEventEvil", "TaxiFinished", "OrderFinished", "Fish", "RollDice" };
        foreach (var a in data.World.Achievements.Values.Where(a => counted.Contains(a.Type))) expect(AchievementSystem.IsMeasured(p, a, data), $"achievement {a.Id} ({a.Type}) is not counted");

        var one = data.Characters.Keys.First(id => (data.CharacterAbilities.GetValueOrDefault(id) ?? []).Any(s => s.SkillTag == "Ability.Skill"));
        string skill = data.CharacterAbilities[one].First(s => s.SkillTag == "Ability.Skill").SkillId;
        var start = p with { Characters = [new PlayerCharacter(one, SkillLevel: 1)], RoleLevel = 30, Achievements = [] };
        string orange = data.Equipment.Modules.First(m => m.Value.Core && data.Progression.Items.GetValueOrDefault(m.Key)?.Quality == "ORANGE").Key;
        var grown = TycoonSystem.Add(TycoonSystem.Add(start, "TaxiGameplayFinishedCnt", 5), LikeabilitySystem.GiftsGiven + "1019", 3) with
        {
            Characters = [new PlayerCharacter(one, SkillLevel: 1, Abilities: new Dictionary<string, int> { [skill] = 6 })],
            Modules = [new PlayerModule(orange, 50, [], [], 10)],
            Likeability = new PlayerLikeability([new LikeabilityRole("1019", 0, 5)]),
        };
        var after = Change(start, grown);
        expect(Feat(after, "develop_33") == 5 && Feat(after, "develop_36") == 0, $"five upgrades of a skill: {Feat(after, "develop_33")}");
        expect(Feat(after, "develop_29") == 1 && Feat(after, "develop_30") == 0 && Feat(after, "develop_25") == 0, "a core module of level 10");
        expect(Feat(after, "Play_30") == 5 && Feat(after, "friendship_32") == 3 && Feat(after, "friendship_2") == 5 && Feat(after, "friendship_54") == 1, "taxi, gifts and affinity");
        var late = AchievementSystem.CatchUp(data, grown);
        expect(Feat(late, "develop_33") == 5 && Feat(late, "Play_30") == 5 && ReferenceEquals(AchievementSystem.CatchUp(data, late), late), "what was done before is counted once");

        // Dungeons in the guide.
        expect(Guide(start, "AD3006") == 0 && Guide(TycoonSystem.Add(start, "Clone:Talent_Clone"), "AD3006") == 1 && Guide(TycoonSystem.Add(start, "Clone:Weekly_Clone"), "AD6005") == 0
            && Guide(TycoonSystem.Add(start, "Clone:WeeklyClone_Boss05"), "AD6005") == 1 && Guide(TycoonSystem.Add(start, "Clone:AirCurtain_Clone", 9), "AD6008") == 5, "dungeons in the guide");
        var tycoon = start with { Events = EventSystem.Of(start) with { Tycoon = new PlayerTycoon(Level: 7) } };
        expect(Guide(tycoon, "AD6001") == 5 && Guide(tycoon, "AD7002") == 7, "tycoon level in the guide");

        // Equipping any Fork or module (E-65). Only the one that came with the protagonist does not count.
        var starter = new PlayerFork(RewardSystem.DefaultStarter.ForkId, 1, data.Protagonists[0]);
        PlayerProfile Carrying(params PlayerFork[] forks) => start with { Forks = [.. forks], Modules = [] };
        expect(Guide(Carrying(starter), "AD1006") == 0 && Guide(Carrying(starter with { CharacterId = data.Protagonists[1] }), "AD1006") == 0 && Guide(Carrying(starter, starter with { Serial = 2, CharacterId = null }), "AD1006") == 0, "the first Fork counts as equipped");
        expect(Guide(Carrying(starter, starter with { Serial = 2, CharacterId = "1078" }), "AD1006") == 1 && Guide(Carrying(starter with { CharacterId = "1078" }), "AD1006") == 1
            && Guide(Carrying(starter with { Serial = 2 }), "AD1006") == 1, "a Fork like the first one on another character");
        expect(Guide(start with { Modules = [new PlayerModule(orange, 50, [], [])] }, "AD2003") == 0 && Guide(start with { Modules = [new PlayerModule(orange, 50, [], [], CharacterId: one)] }, "AD2003") == 1, "a module equipped");

        // Quests that ask for an item (E-67): what is already in the bag, what arrives later and in several times.
        var wanted = data.World.Quests.Values.SelectMany(q => q.Objectives.Where(o => o.Type == "ITEM_BAG").Select(o => (Quest: q, Goal: o))).ToList();
        expect(wanted.Count == 14 && wanted.All(q => q.Goal.Targets.Count == 1), $"quests that ask for an item: {wanted.Count}");
        foreach (var (quest, goal) in wanted.Where(q => !q.Goal.OnlyNew.Added))
        {
            string item = goal.Targets[0];
            var earlier = quest.Objectives.TakeWhile(o => o.Id != goal.Id).ToDictionary(o => o.Id, o => o.Amount);
            var asked = start with { Quests = [new PlayerQuest(quest.Id, earlier)], CompletedQuests = [], Items = [] };
            bool Doing(PlayerProfile who) => QuestSystem.IsDoing(data, who, quest.Id, goal.Id);
            PlayerProfile With(long amount) => asked with { Items = [new PlayerItem(item, amount, 90)] };
            expect(Doing(Change(asked, asked with { Items = [new PlayerItem("Gold", 5, 91)] })), $"{quest.Id} without {item}");
            expect(!Doing(Change(asked, With(goal.Amount))) && !Doing(Change(With(goal.Amount), With(goal.Amount) with { RoleExp = 1 })), $"{quest.Id} with {item}");
            if (goal.Amount > 1) expect(Doing(Change(asked, With(1))) && !Doing(Change(Change(asked, With(1)), With(goal.Amount) with { Quests = Change(asked, With(1)).Quests })), $"{quest.Id} in two times");
            if (earlier.Count > 0) expect(Change(asked, With(goal.Amount) with { Quests = [new PlayerQuest(quest.Id, [])] }).Quests!.Single(q => q.QuestId == quest.Id).Progress.Count == 0, $"{quest.Id} before its turn");
        }
        // The purchase itself, and the talk that takes the item.
        var shopping = start with { Quests = [new PlayerQuest("q110164", [])], TrackedQuest = "q110164", CompletedQuests = [], Items = [new PlayerItem("Fons", 5000, 92)] };
        RpcReader Args(Action<RpcWriter> write) { var w = new BitWriter(); write(new RpcWriter(w)); return new RpcReader(new BitReader(w.ToRawBytes()), w.Position); }
        var bought = AccountSystem.AfterChange(data, shopping, ShopSystem.Handle(data, shopping, ShopSystem.BuyFn, Args(w => { w.Name(data.Progression.Goods["Shop_023_01_12"].ShopId).Name("Shop_023_01_12").Int64(1).Bool(true); w.Raw.WriteBits(0, 64); }), now, random)!, random);
        expect(bought.Player is { } buyer && buyer.CompletedQuests!.Contains("q110164") && buyer.Quests!.Any(q => q.QuestId == "q1101641"), $"purchase of a quest: {bought.Description}");
        if (bought.Player is { } carrier)
        {
            Outcome Give(string id, int amount) => QuestSystem.Handle(data, carrier, 4, QuestSystem.TakeItemFn, Args(w => w.Name(id).Int32(amount).Text("q1101641")), random)!;
            expect(Give("toy_01", 1) is { Player: { } without } handed && without.Items!.All(i => i.ItemId != "toy_01") && handed.Messages.Count == 1, "quest item handed over");
            expect(Give("toy_01", 2).Player is null && Give("Fons", 1).Player is null && Give("toy_01", -1).Player is null, "what a talk cannot take");
        }

        // Activating a tower (E-69): the notice, the map animation and the experience, bit by bit as the official server.
        var visitor = start with { RoleLevel = 3, RoleExp = 200, Teleports = [] };
        var tower = ExplorationSystem.Handle(data, visitor, 3, ExplorationSystem.ActivateTeleportFn, Args(w => w.Name("WertheimerTower_001")), new HashSet<string>(), random)!;
        string Sent(Outgoing m) { var w = new BitWriter(); ((StateRpc)m).Args(new RpcWriter(w)); return $"{((StateRpc)m).Function}:{w.Position}:{Convert.ToHexString(w.ToRawBytes())}"; }
        string[] official = ["376:292:11000000C0C0C400000000000401000070552647875696D6562647F5765726070000000000", "476:194:29000000AECAE4E8D0CAD2DACAE4A8DEEECAE4BE6060620002", "352:167:070000000E00000044060000C8120000900C000000"];
        expect(tower.Player is { RoleExp: 300 } && tower.Messages.Select(Sent).SequenceEqual(official), $"tower: {string.Join(" ", tower.Messages.Select(Sent))}");
        expect(ExplorationSystem.Handle(data, tower.Player!, 3, ExplorationSystem.ActivateTeleportFn, Args(w => w.Name("WertheimerTower_001")), new HashSet<string>(), random)!.Player is null, "tower twice");
        foreach (var point in data.TeleportPoints.Values.Where(t => t.RewardId.Length > 0 && t.RewardId != "None"))
            expect(ExplorationSystem.Handle(data, visitor, 3, ExplorationSystem.ActivateTeleportFn, Args(w => w.Name(point.Id)), new HashSet<string>(), random)!.Messages.Count == (point.UnlockFogId.Length > 0 ? 3 : 2), $"{point.Id}: notices");

        // Claw machines (E-68): the whole try, with both prizes and what must be refused.
        expect(data.Claw.Machines.Count == 9 && data.Claw.Machines.Values.All(m => m.Price.Amount > 0 && m.Consolation.Count > 0 && m.Dolls.Count > 0 && m.Dolls.All(d => data.Claw.Dolls.GetValueOrDefault(d, "") is { Length: > 0 } item && data.Progression.Items.ContainsKey(item))),
            $"claw machines: {data.Claw.Machines.Count}");
        foreach (var machine in data.Claw.Machines.Values)
        {
            (Outcome Outcome, ClawSystem.Try? Playing) Claw(PlayerProfile who, ClawSystem.Try? playing, int type, Random dice, DateTimeOffset at, params string[] names) =>
                ClawSystem.Handle(data, who, 4, ClawSystem.RequestFn, Args(w => w.Int32(type).Wrappers([.. names.Select(Wrapper.Name)])), playing, at, dice)!.Value;
            long Amount(PlayerProfile who, string id) => (who.Items ?? []).Where(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
            var poor = start with { Items = [] };
            expect(Claw(poor, null, ClawSystem.Begin, random, now, machine.Id) is { Outcome.Player: null, Playing: null }, $"{machine.Id}: a try without paying");
            var rich = start with { Items = [new PlayerItem("Fons", 100000, 95), new PlayerItem("DSDshop_RaffleTickets", 1, 96)] };
            bool won = false, lost = false;
            for (int seed = 0; seed < 60 && !(won && lost); seed++)
            {
                var (paid, playing) = Claw(rich, null, ClawSystem.Begin, new Random(seed), now, machine.Id);
                expect(paid.Player is { } p1 && (machine.Price.Item == "Fons" ? Amount(p1, "Fons") == 95000 : Amount(p1, machine.Price.Item) == 0 && Amount(p1, "Fons") == 100000), $"{machine.Id}: price");
                if (paid.Player is not { } payer || playing is null) break;
                var began = Args(((StateRpc)paid.Messages[^1]).Args);
                expect(((StateRpc)paid.Messages[^1]).Function == ClawSystem.ReplyFn && began.Int32() == ClawSystem.Begin && GachaSystem.Int(GachaSystem.Values(began), 0) == (playing.Holds ? 1 : 0), $"{machine.Id}: answer to the start");
                expect(Claw(payer, playing, ClawSystem.Begin, random, now, machine.Id).Outcome.Player is null, $"{machine.Id}: two tries at once");
                var (ended, rest) = Claw(payer, playing, ClawSystem.Get, random, now, machine.Id, machine.Dolls[0]);
                expect(rest is null && ended.Player is not null && Claw(ended.Player!, rest, ClawSystem.Get, random, now, machine.Id, machine.Dolls[0]).Outcome.Player is null, $"{machine.Id}: one prize for each try");
                string item = data.Claw.Dolls[machine.Dolls[0]];
                var told = Args(((StateRpc)ended.Messages[^1]).Args);
                expect(told.Int32() == ClawSystem.Get, $"{machine.Id}: kind of the answer");
                var values = GachaSystem.Values(told);
                if (playing.Holds)
                {
                    won = true;
                    var kept = AccountSystem.AfterChange(data, payer, ended, random).Player!;
                    expect(Amount(kept, item) == 1 && values.Count == 3 && values[0].Data[0] == 0 && GachaSystem.Name(values, 1) == machine.Dolls[0] && GachaSystem.Name(values, 2) == item, $"{machine.Id}: doll");
                    expect(Feat(kept, "Life_76") == 1 && Gate.PlayerRecords.LiveRows("ClawMachineHistoryRecord", kept, data).Count == 1, $"{machine.Id}: achievement and history");
                    var dropped = Claw(payer, playing, ClawSystem.Get, random, now, machine.Id, "None").Outcome.Player!;
                    expect(Amount(dropped, item) == 0 && Amount(dropped, machine.Consolation[0].Item) == machine.Consolation[0].Amount, $"{machine.Id}: consolation when the doll does not arrive");
                    expect(Amount(Claw(payer, playing, ClawSystem.Get, random, now, machine.Id, "Doll_other").Outcome.Player!, item) == 0, $"{machine.Id}: a doll of another machine");
                }
                else
                {
                    lost = true;
                    expect(Amount(ended.Player!, item) == 0 && values.Count == 2 && values[0].Data[0] == 1 && values[1] is { Type: 36, TypeName: "FAwardInfo" } &&
                        Amount(ended.Player!, machine.Consolation[0].Item) == machine.Consolation[0].Amount && Gate.PlayerRecords.LiveRows("ClawMachineHistoryRecord", ended.Player!, data).Count == 0, $"{machine.Id}: consolation prize");
                }
                expect(Claw(payer, playing, ClawSystem.Begin, random, now + TimeSpan.FromMinutes(3), machine.Id).Outcome.Player is not null, $"{machine.Id}: after an abandoned try");
            }
            expect(won && lost, $"{machine.Id}: both results");
            expect(Claw(rich, null, ClawSystem.Opened, random, now).Outcome.Player is not null && Claw(rich, null, ClawSystem.Begin, random, now, "Nowhere").Outcome.Player is null, $"{machine.Id}: page and unknown machine");
        }

        // The pass tells one energy from the other.
        var tired = TycoonSystem.Add(TycoonSystem.Add(start, CityStaminaSystem.Used + "Stamina", 40), ModuleSystem.Rolled, 10);
        var pass = PassSystem.Track(data, start, TycoonSystem.Add(TycoonSystem.Add(tired, "Clone:Weekly_Clone"), "Clone:AirCurtain_Clone", 2), now);
        long Task(string id) => EventSystem.Of(pass).Pass?.Tasks?.FirstOrDefault(t => t.Id == id)?.Done ?? 0;
        if (data.Events.SeasonAt(now) is not null)
            expect(Task("CombatAwardWeeklyQuest_01") == 40 && Task("CombatAwardWeeklyQuest_02") == 0 && Task("CombatAwardWeeklyQuest_04") == 10 && Task("CombatAwardWeeklyQuest_05") == 2 && Task("CombatAwardWeeklyQuest_06") == 1,
                $"tasks of the pass: {Task("CombatAwardWeeklyQuest_01")} {Task("CombatAwardWeeklyQuest_02")} {Task("CombatAwardWeeklyQuest_04")} {Task("CombatAwardWeeklyQuest_05")} {Task("CombatAwardWeeklyQuest_06")}");

        // Items thrown away.
        var bag = start with { Items = [new PlayerItem("EquipmentUpMaterial_lv1", 5, 9), new PlayerItem("Gold", 100, 10)] };
        Outcome Throw(uint serial, long amount)
        {
            var w = new BitWriter();
            new RpcWriter(w).Materials([(InventorySystem.StackSolt, serial, amount)], wide: true);
            return ProgressionSystem.Handle(data, bag, 627, new RpcReader(new BitReader(w.ToRawBytes()), w.Position), (_, _) => null, _ => 0, random)!;
        }
        expect(Throw(9, 2).Player?.Items?.First(i => i.Serial == 9).Amount == 3 && Throw(9, 5).Player?.Items?.Count == 1, "items thrown away");
        expect(Throw(9, 6).Player is null && Throw(9, 0).Player is null && Throw(10, 1).Player is null && Throw(77, 1).Player is null, "what cannot be thrown away");
    }
}
