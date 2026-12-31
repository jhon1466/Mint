using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Every item of the game, one by one: it is used at once, waits for the player, or is in the list of what Mint lacks (E-89).</summary>
internal static class ItemUseCheck
{
    public static void Run(GameDataManager data, PlayerProfile empty, Action<bool, string> expect)
    {
        if (empty.Characters is not { Count: > 0 }) empty = empty with { Characters = [new PlayerCharacter("1051", 1)] };
        var random = new Random(7);
        var now = DateTimeOffset.UtcNow;
        var items = data.Progression.Items;
        PlayerProfile Give(PlayerProfile p, string id, long n = 1)
        {
            var given = RewardSystem.Apply(data, p, [new(id, n)]);
            var messages = new List<Outgoing>();
            ProgressionSystem.AddStacks(messages, p, given, 1);
            _last = AppearanceSystem.AfterChange(data, p, ItemUseSystem.Absorb(data, p, new Outcome(given, "", messages), now, random));
            return _last.Player!;
        }
        IEnumerable<PlayerItem> Bag(PlayerProfile p) => (p.Items ?? []).Where(i => !CosmeticSystem.Hidden(data, i.ItemId));

        // Unlocks: each one reaches its list, never the bag, and can be chosen.
        int unlocks = 0;
        foreach (var (id, item) in items.Where(i => i.Value.Unlock is not null))
        {
            var p = Give(empty, id);
            var unlock = item.Unlock!;
            if (p.Items?.Any(i => i.ItemId == id) != true) { expect(false, $"{id} ({item.Type}) is not kept: {string.Join(",", item.Uses!.Select(u => u.Kind))}"); continue; }
            if (Bag(p).Any(i => i.ItemId == id) || _last!.Messages.Any(m => m is ItemNotice { Item: PlayerItem x } && x.ItemId == id)) expect(false, $"{id} is shown in the bag");
            if (!CosmeticSystem.Unlocked(data, p, unlock.Kind).Contains(unlock.Id)) expect(false, $"{id} does not unlock {unlock.Id}");
            var used = QuickBar(data, p, id);
            if (used?.Player is null) expect(false, $"use of {id}: {used?.Description}");
            var chosen = unlock.Kind switch
            {
                CosmeticKind.Portrait => Edit(data, p, 1, Wrapper.Name(unlock.Id)),
                CosmeticKind.Frame => Edit(data, p, 2, Wrapper.Name(unlock.Id)),
                CosmeticKind.Card => Edit(data, p, 17, Wrapper.Name(unlock.Id)),
                CosmeticKind.Title => Edit(data, p, 20, Wrapper.Name(unlock.Id)),
                CosmeticKind.Medal => Edit(data, p, 19, Wrapper.Int32(2), Wrapper.Name(unlock.Id)),
                CosmeticKind.Theme => Phone(data, p, 1, Wrapper.Name(unlock.Id)),
                _ => Phone(data, p, 2, Wrapper.Name(p.Characters![0].CharacterId), Wrapper.Name(unlock.Id)),
            };
            if (chosen?.Player is null) expect(false, $"choosing {unlock.Kind} {unlock.Id}: {chosen?.Description}");
            unlocks++;
        }
        expect(unlocks > 350, $"only {unlocks} unlocks");
        expect(Edit(data, empty, 1, Wrapper.Name("Avatar_Pukaland"))?.Player is null, "a portrait that is not owned is refused");

        // What is used at once leaves nothing in the bag.
        int atOnce = 0, unknown = 0;
        foreach (var (id, item) in items.Where(i => i.Value is { AutoUse: true, Unlock: null } && i.Value.Uses?.Any(u => u.Kind == ItemUseKind.Pack) == true))
        {
            if (RewardSystem.Resolve(data, item.Uses!.First(u => u.Kind == ItemUseKind.Pack).Target, empty.RoleLevel, 0, random) is not { Count: > 0 }) { unknown++; continue; }
            if (Bag(Give(empty, id)).Any(i => i.ItemId == id)) expect(false, $"pack {id} is still closed");
            atOnce++;
        }
        expect(atOnce >= 40, $"only {atOnce} packs open ({unknown} without content in the tables)");
        Packs = (unlocks, atOnce, unknown);

        // Dyes, stamina.
        var dye = items.First(i => i.Value.Type != "FASHION" && i.Value.Uses?.Any(u => u.Kind == ItemUseKind.Dye) == true);
        expect(CosmeticSystem.Dyes(data, Give(empty, dye.Key)).ContainsKey(dye.Value.Uses![0].Target), $"dye {dye.Key}");
        foreach (string potion in new[] { "Stamina_addpotion", "CityStamina_addpotion" })
        {
            var p = Give(empty, potion, 2);
            string name = items[potion].Uses![0].Target;
            int before = CityStaminaSystem.Now(data, p, name, now).Value;
            var after = QuickBar(data, p, potion)?.Player;
            expect(after is not null && CityStaminaSystem.Now(data, after, name, now).Value == before + (int)items[potion].Uses![0].Add && after.Items!.First(i => i.ItemId == potion).Amount == 1, $"{potion}");
        }

        // Food: the effect of every meal is known, and it does what its table says.
        var food = items.Where(i => i.Value.Type == "COOK_FOOD").ToList();
        foreach (var (id, item) in food)
            if (item.Uses is not { Count: > 0 } || item.Uses.Any(u => u.Kind == ItemUseKind.Meal && !Meals.Known(u.Target))) expect(false, $"food {id} does nothing");
        expect(food.Count == 143 && food.Count(f => f.Value.Revives) == 12, $"food {food.Count}, {food.Count(f => f.Value.Revives)} revive");
        var meals = new Meals();
        var stats = new CharacterStats(1000, 100, 50, 100);
        ItemUse Meal(string id) => items[id].Uses!.First(u => u.Kind == ItemUseKind.Meal);
        meals.Eat(Meal("Food_001"), 0);
        expect(meals.Fit(stats, 1000).Atk == 175 && meals.Fit(stats, 180_000).Atk == 100, "attack for 180 s");
        meals.Eat(Meal("Food_038"), 0); meals.Eat(Meal("Food_002"), 0);
        expect(meals.Fit(stats, 1) is { Atk: 100, Def: 100 } && Math.Abs(meals.StaminaCost(1) - 0.8f) < 0.001f && meals.StaminaRefill(1) == 1, "one meal of each group");
        meals.Eat(Meal("Food_006"), 0);
        expect(Math.Abs(meals.Fit(stats, 1).Added["CritBase"] - 0.04f) < 0.0001f, "critical rate");

        // Costumes: their effect is one that Mint can give.
        foreach (string costume in data.Progression.Costumes) if (data.Kits.Of(costume) is null) expect(false, $"costume {costume}");

        // Nothing with a use is left without an answer: it works or it is in the list of what Mint does not have.
        var silent = items.Where(i => i.Value.Uses is { Count: > 0 } && i.Value.Unlock is null && !i.Value.AutoUse && i.Value.Uses!.All(u => u.Kind is ItemUseKind.Keepsake or ItemUseKind.Pack or ItemUseKind.Dye)).Select(i => i.Key).ToList();
        expect(silent.Count == 0, $"items without an answer: {string.Join(", ", silent.Take(8))}");
    }

    public static (int Unlocks, int Packs, int Unknown) Packs { get; private set; }
    static Outcome? _last;

    static RpcReader Reader(Action<RpcWriter> write)
    {
        var w = new BitWriter();
        write(new RpcWriter(w));
        return new RpcReader(new BitReader(w.ToRawBytes()), w.Position);
    }
    static Outcome? Edit(GameDataManager data, PlayerProfile p, int type, params Wrapper[] values) => ProfileSystem.Handle(data, p, 4, ProfileSystem.EditFn, Reader(w => w.Int32(type).Wrappers(values)));
    static Outcome? Phone(GameDataManager data, PlayerProfile p, int type, params Wrapper[] values) => CosmeticSystem.Handle(data, p, 4, CosmeticSystem.ThemeRequestFn, Reader(w => w.Enum(type, 2).Wrappers(values)));
    static Outcome? QuickBar(GameDataManager data, PlayerProfile p, string id) => QuickBarSystem.Handle(data, p, 4, QuickBarSystem.UseFn,
        Reader(w => w.ItemId(InventorySystem.StackSolt, p.Items!.First(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)).Serial).Int64(1).Wrappers()), 0, new Dictionary<string, double>());
}
