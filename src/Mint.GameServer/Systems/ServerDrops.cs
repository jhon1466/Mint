using System.Text.RegularExpressions;
using Mint.GameServer.Data;
using static Mint.GameServer.Systems.RewardSystem;

namespace Mint.GameServer.Systems;

/// <summary>
/// Rewards of the map whose group only the official server has (F-329). Each one says where its content comes from;
/// those without evidence are not here and stay refused.
/// </summary>
internal static class ServerDrops
{
    static readonly Dictionary<string, Reward> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        // Official openings of 27/12: one of each. The box even has the name of the item.
        ["drop_yahaha_a01_HunterBox_Lv3_001"] = new("CharacterUpMaterial_lv3", 1),
        // Magician's cards: each box shows the picture of its card. The heart (c) gave one in the capture.
        ["drop_yahaha_a01_CharacterUpBox_A_Lv1_001"] = new("SkillUpMaterial_02_lv1", 1), // rose
        ["drop_yahaha_a01_CharacterUpBox_B_Lv1_001"] = new("SkillUpMaterial_05_lv1", 1), // club
        ["drop_yahaha_a01_CharacterUpBox_c_Lv1_001"] = new("SkillUpMaterial_04_lv1", 1), // heart
        ["drop_yahaha_a01_CharacterUpBox_D_Lv1_001"] = new("SkillUpMaterial_03_lv1", 1), // hat
        ["drop_yahaha_a01_CharacterUpBox_E_Lv1_001"] = new("SkillUpMaterial_01_lv1", 1), // dove
        // Chameleons carry the icon of their item on the body. Amount as in the boxes above.
        ["drop_yahaha_a01_EquipmentUpMaterial_001"] = new("EquipmentUpMaterial_lv2", 1),
        ["drop_yahaha_a01_WeaponUpMaterial_001"] = new("WeaponUpMaterial_lv2", 1),
        // Boxes of figures and of wooden furniture (E-126): each one shows the name of its item, the same one of the item table.
        ["drop_yahaha_a01_PropBox_Geft_A_Area01_001"] = new("Furniture_Gacha_Blue_003", 1),
        ["drop_yahaha_a01_PropBox_Geft_B_Area01_001"] = new("Furniture_Gacha_Blue_004", 1),
        ["drop_yahaha_a01_PropBox_Geft_C_Area01_001"] = new("Furniture_Gacha_Blue_005", 1),
        ["drop_yahaha_a01_PropBox_Geft_D_Area01_001"] = new("Furniture_Gacha_Red_003", 1),
        ["drop_yahaha_a01_PropBox_Geft_E_Area01_001"] = new("Furniture_Gacha_Red_004", 1),
        ["drop_yahaha_a01_PropBox_Geft_F_Area01_001"] = new("Furniture_Gacha_Red_005", 1),
        ["drop_yahaha_a01_PropBox_Geft_G_Area01_001"] = new("Furniture_Gacha_Pink_003", 1),
        ["drop_yahaha_a01_PropBox_Geft_H_Area01_001"] = new("Furniture_Gacha_Pink_004", 1),
        ["drop_yahaha_a01_PropBox_Geft_I_Area01_001"] = new("Furniture_Gacha_Pink_005", 1),
        ["drop_yahaha_a01_FurnitureBox_A_Area01_001"] = new("Furniture_shelf_001", 1),
        ["drop_yahaha_a01_FurnitureBox_B_Area01_001"] = new("Furniture_shelf_002", 1),
        ["drop_yahaha_a01_FurnitureBox_C_Area01_001"] = new("Furniture_shelf_003", 1),
        ["drop_yahaha_a01_FurnitureBox_D_Area01_001"] = new("Furniture_shelf_004", 1),
        ["drop_yahaha_a01_FurnitureBox_E_Area01_001"] = new("Furniture_teapoy_006", 1),
        ["drop_yahaha_a01_FurnitureBox_F_Area01_001"] = new("Furniture_teapoy_007", 1),
        ["drop_yahaha_a01_FurnitureBox_G_Area01_001"] = new("Furniture_teapoy_009", 1),
        // Big safes: amounts published by players, whose weekly safes match the 1250 Fons of the game tables.
        ["drop_surprise_bank"] = new("Fons", 200_000),
        ["drop_surprise_midas"] = new("Fons", 100_000),
        ["drop_surprise_humanhold"] = new("Fons", 50_000),
        // DEDUCIDO: what those shops sell with that name.
        ["drop_steal_bread"] = new("Food_050", 1),
        ["drop_steal_Food_chocolate"] = new("Food_023", 1),
        // DEDUCIDO: keys of the hospital, in the order of the item table and of their floors.
        ["drop_Hospital_Pickup_1FKey1"] = new("ClinicRoomKey_1f", 1),
        ["drop_Hospital_Pickup_1FKey2"] = new("StairwellKey_1f", 1),
        ["drop_Hospital_Pickup_2FKey1"] = new("SmallWardKey_2f", 1),
        ["drop_Hospital_Pickup_2FKey2"] = new("BigWardKey_2f", 1),
        ["drop_Hospital_Pickup_2FKey3"] = new("HallKey_2f", 1),
        ["drop_Hospital_Pickup_2FKey4"] = new("StairwellKey_2f", 1),
        ["drop_Hospital_Pickup_3FKeyN1"] = new("NorthSidekey_3F", 1),
        ["drop_Hospital_Pickup_3FKeyS1"] = new("SouthSidekey_3F", 1),
        ["drop_Hospital_Pickup_3FKeyS2"] = new("SouthOfficekey_3F", 1),
        ["drop_Hospital_Pickup_Jigsaw_Fake2"] = new("HospitalJigsawFake_2", 1),
        ["drop_easteregg_w106201_yahaha"] = new("item_quest_CD_XMKK_W106201", 1),
        // Papers of the hospital (F-330): each point is on the paper with the same number, and its text is the one of the item.
        // The last one is the note that the hidden author leaves.
        ["drop_Hospital_Ending_Clue01"] = new("BandageClue_1", 1),
        ["drop_Hospital_Ending_Clue02"] = new("BandageClue_2", 1),
        ["drop_Hospital_Ending_Clue03"] = new("BandageClue_3", 1),
        ["drop_Hospital_Ending_Clue04"] = new("BandageClue_4", 1),
        ["drop_Hospital_Ending_Clue05"] = new("BandageClue_5", 1),
        ["drop_Hospital_Ending_Clue06"] = new("MysteriousVisitorClue_1", 1),
        ["drop_Hospital_Ending_Clue07"] = new("MysteriousVisitorClue_2", 1),
        ["drop_Hospital_Ending_Clue08"] = new("MysteriousVisitorClue_3", 1),
        ["drop_Hospital_Ending_Clue09"] = new("MysteriousVisitorClue_4", 1),
        ["drop_Hospital_Ending_Clue10"] = new("MysteriousVisitorClue_5", 1),
        ["drop_Hospital_Ending_Clue11"] = new("ExperimentClue_1", 1),
        ["drop_Hospital_Ending_Clue12"] = new("ExperimentClue_2", 1),
        ["drop_Hospital_Ending_Clue13"] = new("ExperimentClue_3", 1),
        ["drop_Hospital_Ending_Clue14"] = new("ExperimentClue_4", 1),
        ["drop_Hospital_Ending_Clue15"] = new("ExperimentClue_5", 1),
        ["drop_Hospital_Ending_Clue16"] = new("ExperimentClue_6", 1),
        ["drop_Hospital_Ending_Clue17"] = new("MetaClue_1", 1),
        // VALOR DE MINT: a character of the abyss gives it once when talking. Nothing published says what it is.
        ["drop_Abyss_CNPC_098001"] = new("Fons", 1000),
    };

    /// <summary>One of them at random.</summary>
    static readonly Dictionary<string, Reward[]> OneOf = new(StringComparer.OrdinalIgnoreCase)
    {
        // DEDUCIDO: the game has four coupons with this name, one for each food.
        ["drop_Coupon_003"] = [new("Coupon_003_01", 1), new("Coupon_003_02", 1), new("Coupon_003_03", 1), new("Coupon_003_04", 1)],
        // DEDUCIDO: shelves of the market, from the kind in the name of their point (fruit, vegetable, meat).
        ["drop_steal_food_material_01"] = [.. Enumerable.Range(15, 4).Select(n => new Reward($"food_material_{n:0000}", 1))],
        ["drop_steal_food_material_02"] = [.. Enumerable.Range(8, 7).Append(35).Select(n => new Reward($"food_material_{n:0000}", 1))],
        ["drop_steal_food_material_03"] = [.. Enumerable.Range(2, 3).Select(n => new Reward($"food_material_{n:0000}", 1))],
        // VALOR DE MINT: boxes of the street. The game only says what they are (parcel, ingredients, odds and ends, fruit); no guide lists the content.
        ["drop_yahaha_a01_PropBox_BOX01"] = [new("CharacterUpMaterial_lv1", 2), new("WeaponUpMaterial_lv1", 2), new("EquipmentUpMaterial_lv1", 2)],
        ["drop_yahaha_a01_PropBox_BOX02"] = [.. Enumerable.Range(1, 14).Select(n => new Reward($"food_material_{n:0000}", 5))],
        ["drop_yahaha_a01_PropBox_BOX03"] = [new("Fons", 500), new("CharacterUpMaterial_lv1", 1), new("WeaponUpMaterial_lv1", 1)],
        ["drop_yahaha_a01_PropBox_BOX04"] = [.. Enumerable.Range(15, 4).Select(n => new Reward($"food_material_{n:0000}", 5))],
    };

    /// <summary>Only for what is picked up or opened in the map: packs, mail and shops read the game tables alone.</summary>
    public static IReadOnlyList<Reward>? Resolve(GameDataManager data, string drop, int roleLevel, int worldLevel, Random random) =>
        RewardSystem.Resolve(data, drop, roleLevel, worldLevel, random) ?? Of(data, drop, random);

    static IReadOnlyList<Reward>? Of(GameDataManager data, string drop, Random random)
    {
        bool Exists(string item) => data.Progression.Items.ContainsKey(item);
        if (Known.TryGetValue(drop, out var known)) return Exists(known.ItemId) ? [known] : null;
        // Painting of the museum: its item is not in the item table. It is taken all the same, so that its story goes on.
        if (drop.Equals("drop_Yahaha_Mu_Lamp01_Painting", StringComparison.OrdinalIgnoreCase)) return [];
        if (OneOf.TryGetValue(drop, out var some)) return some.All(r => Exists(r.ItemId)) ? [some[random.Next(some.Length)]] : null;
        // Many name their item: "drop_yahaha_a01_Food_016" gave one Food_016, "drop_Coupon_007" one Coupon_007.
        var named = Regex.Match(drop, @"^drop_(?:yahaha_a\d+_|steal_)?(\w+)$", RegexOptions.IgnoreCase);
        if (!named.Success) return null;
        string item = named.Groups[1].Value;
        if (Regex.IsMatch(item, @"^Hospital_Pickup_Smoke\d$")) item = "PortableVision_Hospital_Smoke";
        else if (item.StartsWith("Hospital_Pickup_Jigsaw_", StringComparison.Ordinal)) item = "HospitalJigsaw_" + item["Hospital_Pickup_Jigsaw_".Length..];
        if (Exists(item)) return [new Reward(item, 1)];
        // "drop_food_material_0011_5": five of them.
        var amount = Regex.Match(item, @"^(\w+)_(\d{1,2})$");
        return amount.Success && Exists(amount.Groups[1].Value) ? [new Reward(amount.Groups[1].Value, long.Parse(amount.Groups[2].Value))] : null;
    }
}
