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
