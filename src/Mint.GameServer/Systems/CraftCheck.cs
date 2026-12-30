using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Offline check of the workshop (F-246).</summary>
internal static class CraftCheck
{
    public static bool Run(GameDataManager data, Action<string> log)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        var c = data.Crafts;
        Expect(c.Compose.Count == 45 && c.TakeApart.Count == 45 && c.Conversions.Count == 49 && c.Rates.Count == 4 && c.Boxes.Count == 55, "tables");
        var start = RewardSystem.Apply(data, new PlayerProfile(1, 1, "0,0,0|0,0,0|1,1,1", "x") { Characters = [new PlayerCharacter("1051")], RoleLevel = 1 }, [new("gold", 100_000)]);

        Outcome Ask(PlayerProfile player, int type, params Wrapper[] values)
        {
            var w = new BitWriter();
            OpActivitySystem.HottaMessage(CraftSystem.RequestFn, type, values).Args(new RpcWriter(w));
            var reader = new BitReader(w.ToRawBytes());
            var result = CraftSystem.Handle(data, player, 4, CraftSystem.RequestFn, new RpcReader(reader, w.Position))!;
            Expect(reader.Position == w.Position, $"request {type} read until {reader.Position} of {w.Position}");
            return result;
        }
        PlayerProfile Give(params (string Id, long Amount)[] items) => RewardSystem.Apply(data, start, [.. items.Select(i => new RewardSystem.Reward(i.Id, i.Amount))]);
        long Has(Outcome o, string id) => o.Player?.Items?.FirstOrDefault(i => i.ItemId == id)?.Amount ?? 0;
        static Wrapper List(params (string Id, long Amount)[] items) => new(36, GachaSystem.Join(items, i => new VehicleSystem.Bytes().Text(i.Id).Raw(BitConverter.GetBytes(i.Amount))), "FHTItemInfo");
        static Wrapper Serials(uint solt, IEnumerable<uint> list) => new(36, GachaSystem.Join(list.ToList(), s => new VehicleSystem.Bytes().Int((int)solt).Int((int)s)), "FHTItemNetID");

        var tickets = Give(("Equipment_BlueTicket", 52));
        var made = Ask(tickets, CraftSystem.Compose, Wrapper.Name("Equipment_PurpleTicket"), Wrapper.Int32(10));
        Expect(Has(made, "Equipment_BlueTicket") == 2 && Has(made, "Equipment_PurpleTicket") == 10 && Has(made, "gold") == 99_000, $"compose: {made.Description}");
        Expect(Ask(tickets, CraftSystem.Compose, Wrapper.Name("Equipment_PurpleTicket"), Wrapper.Int32(11)).Player is null, "compose without materials");
        foreach (int bad in (int[])[0, -5, int.MinValue, int.MaxValue])
            Expect(Ask(tickets, CraftSystem.Compose, Wrapper.Name("Equipment_PurpleTicket"), Wrapper.Int32(bad)).Player is null, $"compose x{bad}");

        var skill = Give(("SkillUpMaterial_01_lv1", 5), ("SkillUpMaterial_01_lv3", 1), ("Common_material_01", 9));
        var apart = Ask(skill, CraftSystem.TakeApart, Wrapper.Name("SkillUpMaterial_01_lv3"), Wrapper.Int32(1));
        Expect(Has(apart, "SkillUpMaterial_01_lv2") == 3 && Has(apart, "SkillUpMaterial_01_lv3") == 0, $"take apart: {apart.Description}");
        var turned = Ask(skill, CraftSystem.Convert, Wrapper.Name("SkillUpMaterial_02_lv1"), Wrapper.Name("SkillUpMaterial_01_lv1"), Wrapper.Int32(2));
        Expect(Has(turned, "SkillUpMaterial_02_lv1") == 2 && Has(turned, "SkillUpMaterial_01_lv1") == 1, $"convert: {turned.Description}");
        var common = Ask(skill, CraftSystem.Convert, Wrapper.Name("SkillUpMaterial_02_lv3"), Wrapper.Name("Common_material_01"), Wrapper.Int32(1));
        Expect(Has(common, "SkillUpMaterial_02_lv3") == 1 && Has(common, "Common_material_01") == 0, $"convert from the common one: {common.Description}");
        Expect(Ask(skill, CraftSystem.Convert, Wrapper.Name("SkillUpMaterial_02_lv2"), Wrapper.Name("SkillUpMaterial_01_lv1"), Wrapper.Int32(1)).Player is null, "convert between qualities");

        // Two of level 2: one from three of level 1, the other from the only one of level 3, with its change.
        var traded = Ask(skill, CraftSystem.Exchange, List(("SkillUpMaterial_01_lv2", 2)), Wrapper.Bool(false));
        Expect(Has(traded, "SkillUpMaterial_01_lv1") == 2 && Has(traded, "SkillUpMaterial_01_lv3") == 0 && Has(traded, "SkillUpMaterial_01_lv2") == 4, $"exchange: {traded.Description}");
        Expect(Ask(skill, CraftSystem.Exchange, List(("SkillUpMaterial_01_lv2", 9)), Wrapper.Bool(false)).Player is null, "exchange of more than there is");
        var marks = new Wrapper(36, GachaSystem.Join([0], _ => new VehicleSystem.Bytes().Text("SkillUpMaterial_01_lv1").Text("Common_material_01").Byte(1)), "FOptionalBoxSelection");
        var boxed = Ask(Give(("Common_material_01", 9)), CraftSystem.Exchange, List(("SkillUpMaterial_01_lv1", 4)), Wrapper.Bool(true), marks);
        Expect(Has(boxed, "SkillUpMaterial_01_lv1") == 4 && Has(boxed, "Common_material_01") == 5, $"exchange with boxes: {boxed.Description}");
        var ticketTrade = Ask(tickets, CraftSystem.Exchange, List(("Equipment_OrangeTicket", 2)), Wrapper.Bool(false));
        Expect(Has(ticketTrade, "Equipment_OrangeTicket") == 2 && Has(ticketTrade, "Equipment_BlueTicket") == 2 && Has(ticketTrade, "gold") == 98_800, $"exchange over two levels: {ticketTrade.Description} gold {Has(ticketTrade, "gold")}");

        var orange = data.Equipment.Modules.Values.First(m => !m.Core && m.Quality == "ITEM_QUALITY_ORANGE");
        var core = data.Equipment.Modules.Values.First(m => m.Core && m.Quality == "ITEM_QUALITY_PURPLE");
        var owner = Give((orange.Id, 2), (core.Id, 1));
        owner = owner with { Modules = [.. owner.Modules!.Select((m, i) => i == 0 ? m with { Level = 10 } : m)] };
        var all = owner.Modules!.Select(m => m.Serial).ToList();
        int spent = data.Equipment.Experience(orange, 0, 10);
        var broken = Ask(owner, CraftSystem.DismantleModules, Wrapper.Bool(false), Serials(ModuleSystem.Solt, all));
        long cards = EquipmentTables.ExpCards.Sum(id => Has(broken, id) * data.Progression.Items[id].Exp);
        Expect(broken.Player?.Modules?.Count == 0 && Has(broken, "Equipment_OrangeTicket") == 16 && Has(broken, "Equipment_PurpleTicket") == 12 && cards <= spent && cards > spent - 1000 && cards > 0,
            $"dismantle into tickets: {broken.Description}, cards {cards} of {spent}");
        var melted = Ask(owner, CraftSystem.DismantleModules, Wrapper.Bool(true), Serials(ModuleSystem.Solt, all));
        Expect(EquipmentTables.ExpCards.Sum(id => Has(melted, id) * data.Progression.Items[id].Exp) > cards && Has(melted, "Equipment_OrangeTicket") == 0, $"dismantle into cards: {melted.Description}");
        Expect(Ask(owner with { Modules = [.. owner.Modules!.Select(m => m with { Locked = true })] }, CraftSystem.DismantleModules, Wrapper.Bool(false), Serials(ModuleSystem.Solt, all)).Player is null, "dismantle locked modules");
        Expect(Ask(owner, CraftSystem.DismantleModules, Wrapper.Bool(false), Serials(ModuleSystem.Solt, [all[0], all[0]])).Player is null, "dismantle the same twice");

        string weapon = data.Progression.Forks.Keys.First(f => data.Progression.Items.TryGetValue(f, out var i) && i.Exp > 0);
        var armed = Give((weapon, 2));
        var arms = armed.Forks!.Select(f => f.Serial).ToList();
        var smelted = Ask(armed, CraftSystem.DismantleForks, Serials(InventorySystem.ForkSolt, arms));
        Expect(smelted.Player?.Forks?.Count == 0 && smelted.Player.Items!.Any(i => i.ItemId.StartsWith("WeaponUpMaterial")), $"dismantle weapons: {smelted.Description}");
        Expect(Ask(armed, CraftSystem.DismantleForks, Serials(ModuleSystem.Solt, arms)).Player is null, "weapons asked as modules");

        Outcome Open(PlayerProfile player, string box, long amount, params Wrapper[] values) =>
            BoxSystem.Use(data, player, player.Items!.First(i => i.ItemId == box), amount, values, new Random(3))!;
        var pieces = Open(Give(("equipmentbox_basessr", 3)), "equipmentbox_basessr", 2);
        Expect(pieces.Player?.Modules?.Count == 2 && Has(pieces, "equipmentbox_basessr") == 1 && pieces.Player.Modules.All(m => m.ItemId.EndsWith("_Orange")), $"box of pieces: {pieces.Description}");
        foreach (string quality in (string[])["r", "sr", "ssr"])
            for (int series = 1; series <= 3; series++)
            {
                string id = $"equipmentbox_core{quality}{series}";
                var opened = Open(Give((id, 1)), id, 1);
                Expect(opened.Player?.Modules is [var only] && data.Equipment.Modules[only.ItemId].Core, $"{id}: {opened.Description}");
            }
        var chosen = Open(Give(("skillbreakbox_01", 2)), "skillbreakbox_01", 2, Wrapper.Name("SkillUpMaterial_01_lv2"));
        Expect(Has(chosen, "SkillUpMaterial_01_lv2") == 20 && Has(chosen, "skillbreakbox_01") == 0, $"box to choose from: {chosen.Description}");
        Expect(Open(Give(("skillbreakbox_01", 2)), "skillbreakbox_01", 2, Wrapper.Name("gold")).Player is null, "choice that the box does not have");
        Expect(Open(Give(("equipmentbox_basessr", 3)), "equipmentbox_basessr", 4).Player is null, "more boxes than there are");

        foreach (string failure in failures) log($"  {failure}");
        log($"{(failures.Count == 0 ? "PASS" : "FAIL")} workshop: make, take apart, convert, exchange and dismantle");
        return failures.Count == 0;
    }
}
