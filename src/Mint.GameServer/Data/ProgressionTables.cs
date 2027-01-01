using System.Globalization;
using System.Text.Json;

namespace Mint.GameServer.Data;

/// <summary>One portrait: automatic for everybody, or tied to a protagonist (0 female, 1 male).</summary>
public sealed record AvatarInfo(bool Automatic, bool NeedsSex, int Sex)
{
    public bool Fits(int sex) => !NeedsSex || Sex == sex;
}

public sealed record ItemCost(string ItemId, long Amount);
public enum CosmeticKind { Portrait, Frame, Card, Medal, Title, Theme, Shell }
public enum ItemUseKind { Heal, Meal, Stamina, Affinity, Pack, Keepsake, Dye, Costume }
/// <summary>One thing that an item does (a row of its ToolDatas). <paramref name="Target"/>: effect, stamina, drop or outfit.</summary>
public sealed record ItemUse(ItemUseKind Kind, float Add = 0, float Mult = 0, float Seconds = 0, float Period = 0, string Target = "",
    IReadOnlyList<(string Role, int Weight, int Min, int Max)>? Roles = null, IReadOnlyList<int>? Dyes = null);
/// <summary>What an item unlocks when it arrives (F-321). <paramref name="Hours"/>: how long it lasts; 0, for ever.</summary>
public sealed record CosmeticUnlock(CosmeticKind Kind, string Id, int Hours = 0);
/// <param name="AutoUse">The client uses the item as soon as it is received: it never stays in the bag.</param>
/// <param name="AutoUseDropId">Drop given instead of the item when it is used on pickup ("gold_1000").</param>
public sealed record ItemInfo(string Type, long MaxAmount, int Exp, IReadOnlyList<ItemCost> ExpCost, string? AutoUseDropId,
    bool AutoUse = false, string? AppearanceId = null, string? MaleAppearanceId = null,
    string Quality = "", IReadOnlyList<ItemCost>? Melt = null, bool CanDiscard = false, CosmeticUnlock? Unlock = null,
    IReadOnlyList<ItemUse>? Uses = null, double Cooldown = 0, bool Revives = false, bool Spent = true);
public sealed record VehicleInfo(string ItemId, string VehicleId, string Name, string VehicleName, string VehicleType, string SourceType,
    string KeyType = "", bool SpawnNear = false, double Cooldown = 0);
/// <summary>A part of a vehicle, including its paint. <paramref name="Needs"/> are the items that unlock it; null when Mint cannot check the condition.
/// <paramref name="Furniture"/> is the special furniture, and its level, that one of them asks for.</summary>
public sealed record VehiclePart(string Id, string VehicleId, string Type, bool Factory, string Currency, int Price, string FitCurrency, int FitPrice,
    IReadOnlyList<string>? Needs, (string Id, int Level)? Furniture = null);
public sealed record CharacterUpgradeInfo(string UpgradePack, string BreakthroughPack, IReadOnlyList<ItemCost> AwakenCost,
    int MaxAwaken, IReadOnlyDictionary<int, string> AwakenDrops);
public sealed record ForkUpgradeInfo(string UpgradePack, string BreakthroughPack, string StarPack, int MaxBreakthrough, int MaxStar);
public sealed record BreakthroughInfo(int MaxLevel, int WorldLevel, IReadOnlyList<ItemCost> Cost, IReadOnlyList<ItemCost> Rewards);
/// <summary>Cost of leaving a level of one ability.</summary>
public sealed record AbilityLevelInfo(int Breakthrough, int Awaken, IReadOnlyList<ItemCost> Cost);
/// <summary>A good of a shop. Its conditions are checked by ShopSystem.Unavailable.</summary>
public sealed record GoodsInfo(string Id, string ShopId, string ItemId, int ItemAmount, long MaxPerPurchase, long Limit, string Refresh,
    string CurrencyId, long BasePrice, long? OffPrice, SalePeriod? OffPeriod, SalePeriod Sale, string UnlockId, bool RealMoney, IReadOnlyList<GoodsCondition> Conditions)
{
    public long PriceAt(DateTimeOffset now) => OffPrice is { } off && (OffPeriod is null || OffPeriod.Contains(now)) ? off : BasePrice;
}
/// <summary>Dates of the overseas version; null = no limit.</summary>
public sealed record SalePeriod(DateTimeOffset? Start, DateTimeOffset? End)
{
    public bool Contains(DateTimeOffset now) => (Start is null || now >= Start) && (End is null || now < End);
}
public sealed record GoodsCondition(string Type, string TargetId, long Amount);

/// <param name="Free">Everybody has it: no item nor quest gives it.</param>
/// <param name="Listed">It is for the radio; the others belong to other screens.</param>
public sealed record SongInfo(string Id, string Title, bool Free, bool Listed);

/// <summary>Upgrade, item and shop tables of the 1.6.0 client (exported with Mint.TableExport, F-157).</summary>
public sealed class ProgressionTables
{
    static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase; // UE FNames ignore case

    public Dictionary<string, ItemInfo> Items { get; } = new(Ids);
    Dictionary<string, string>? _itemIds;
    /// <summary>An item id with the capitals of its table: other tables do not always write them the same way.</summary>
    public string ItemId(string id) => (_itemIds ??= Items.Keys.ToDictionary(k => k, Ids)).GetValueOrDefault(id, id);
    /// <summary>Item names in Spanish (source text in Chinese if there is no translation), for the GM tool only.</summary>
    public Dictionary<string, string> Names { get; } = new(Ids);
    /// <summary>Vehicle keys (DT_VehicleItemData) connected to their row in DT_VehicleData.</summary>
    public Dictionary<string, VehicleInfo> Vehicles { get; } = new(Ids);
    /// <summary>Who can ride in which vehicle, and the memento that allows it (F-331).</summary>
    public List<(string Character, string Keepsake, HashSet<string> Vehicles)> Companions { get; } = [];
    /// <summary>Seats for companions of each vehicle, 1 to 5.</summary>
    public Dictionary<string, int> CompanionSeats { get; } = new(Ids);
    /// <summary>Vehicles that can carry a fish, and the fish that can be hung.</summary>
    public HashSet<string> FishVehicles { get; } = new(Ids);
    public HashSet<string> HookedFish { get; } = new(Ids);
    /// <summary>Decorations and the part of the body where each one goes.</summary>
    public Dictionary<string, string> Decorations { get; } = new(Ids);
    /// <summary>Dice of the gacha; the item that gives one has the same id.</summary>
    public List<string> DiceSkins { get; } = [];
    /// <summary>Effects of the items that change the look of the character for a while.</summary>
    public HashSet<string> Costumes { get; } = new(Ids);
    /// <summary>Songs of the radio, in the order of the table (F-271).</summary>
    public List<SongInfo> Songs { get; } = [];
    /// <summary>Songs of each record or album of the bag.</summary>
    public Dictionary<string, IReadOnlyList<string>> Records { get; } = new(Ids);
    public Dictionary<string, VehiclePart> VehicleParts { get; } = new(Ids);
    /// <summary>Items that unlock a part of a vehicle (paint, smoke, marks).</summary>
    public HashSet<string> VehiclePaints { get; } = new(Ids);
    /// <summary>Level where each vehicle can be tried.</summary>
    public Dictionary<string, (string Vehicle, string Clone)> TestDrives { get; } = new(Ids);
    /// <summary>Factory parts of each vehicle.</summary>
    public Dictionary<string, List<string>> VehicleModules { get; } = new(Ids);
    /// <summary>Health and endurance of each part of a new vehicle, in the order of the table (F-229). Boats have none.</summary>
    public Dictionary<string, (float Health, IReadOnlyList<(string Part, float Endurance)> Parts)> VehicleCondition { get; } = new(Ids);
    /// <summary>What repairing each vehicle costs: curve of each part by the endurance lost, each tire, each special glass and the extra when it blew up.</summary>
    public Dictionary<string, VehicleRepair> VehicleRepairs { get; } = new(Ids);
    /// <summary>Discounts on repairs by city ability and level: each one lowers what the previous ones left.</summary>
    public Dictionary<string, List<(int Level, float Discount)>> RepairDiscounts { get; } = new(Ids);
    public Dictionary<string, CharacterUpgradeInfo> Characters { get; } = new(Ids);
    public Dictionary<string, ForkUpgradeInfo> Forks { get; } = new(Ids);
    /// <summary>"&lt;pack&gt;_&lt;level&gt;" -> experience to reach that level from the previous one.</summary>
    public Dictionary<string, int> NeedExp { get; } = new(Ids);
    /// <summary>"&lt;pack&gt;_&lt;stage&gt;".</summary>
    public Dictionary<string, BreakthroughInfo> Breakthroughs { get; } = new(Ids);
    /// <summary>"&lt;pack&gt;_&lt;star&gt;": gold for reaching that star.</summary>
    public Dictionary<string, IReadOnlyList<ItemCost>> StarCost { get; } = new(Ids);
    public Dictionary<(string Character, string Ability), Dictionary<int, AbilityLevelInfo>> Abilities { get; } = [];
    public Dictionary<string, GoodsInfo> Goods { get; } = new(Ids);

    /// <summary>Portraits (AvatarDataTable): given to everybody, and whether they belong to one protagonist.</summary>
    public Dictionary<string, AvatarInfo> Avatars { get; } = new(Ids);

    public static ProgressionTables Load(string directory)
    {
        var t = new ProgressionTables();
        var vehicleData = new Dictionary<string, (string Name, string Type, string Source, string Key, bool Near)>(Ids);
        // What a repeated character or outfit becomes.
        var melt = new Dictionary<string, List<ItemCost>>(Ids);
        Rows(directory, "Character/BP_EquipMeltPackData", (id, v) => melt[id] = Costs(Text(v, "ReturnItems").Replace(';', ',')));
        Rows(directory, "Character/Appearance/DT_DecorationData", (id, v) => t.Decorations[id] = Text(v, "Part"));
        Rows(directory, "Monopoly/DT_MonopolyDiceSkinConfig", (id, _) => t.DiceSkins.Add(id));
        Rows(directory, "Vehicle/DT_VehicleFishHookData", (id, _) => t.HookedFish.Add(id));
        Rows(directory, "Vehicle/DT_VehicleData", (id, v) =>
        {
            if (Bool(v, "CanFishHook")) t.FishVehicles.Add(id);
            var name = Object(v, "Name");
            string label = Text(name, "SourceString") is { Length: > 0 } source ? source : Text(name, "LocalizedString");
            vehicleData[id] = (label, Text(v, "VehicleType").Split("::")[^1], Text(v, "GetVehicleSourceType").Split("::")[^1],
                Text(v, "VehicleKeyType").Split("::")[^1], Bool(v, "IsSpawnNear"));
            if (Bool(v, "CanTryDrive") && Text(v, "CanTryDriveCloneID") is not ("" or "None") and var track) t.TestDrives[id] = (id, track);
            t.CompanionSeats[id] = Math.Clamp((int)Number(v, "MaxVehiclePeerCount"), 1, 5);
        });
        Rows(directory, "Vehicle/DT_VehiclePeerConditionData", (_, v) => t.Companions.Add((Text(v, "Character"), Text(v, "CharacterUnlockItemID"),
            v.TryGetProperty("VehicleIDs", out var rides) && rides.ValueKind == JsonValueKind.Array ? rides.EnumerateArray().Select(r => r.GetString()!).ToHashSet(Ids) : [])));
        // The same field "ItemID" names a card or a medal: the table that has the row tells which.
        var unlocks = new Dictionary<(CosmeticKind, string), CosmeticUnlock>();
        foreach (var (kind, file) in new[] { (CosmeticKind.Portrait, "Avarta/AvatarDataTable"), (CosmeticKind.Frame, "Avarta/AvatarFrameDataTable"), (CosmeticKind.Card, "PlayerInfo/DT_BusinessCardConfig"),
            (CosmeticKind.Medal, "PlayerInfo/DT_MedalConfig"), (CosmeticKind.Title, "PlayerInfo/DT_TitleSystemConfig"), (CosmeticKind.Theme, "MenuWallpaper/BP_MenuThemeData"), (CosmeticKind.Shell, "MenuWallpaper/DT_MobileShellData") })
            Rows(directory, file, (id, v) => unlocks[(kind, id.ToLowerInvariant())] = new CosmeticUnlock(kind, id, Bool(v, "bLimitedtime") ? (int)Number(v, "Hour") : 0));
        foreach (string file in (string[])["Inventory/DT_ItemConfig", "Inventory/DT_CapitalItemConfig", "Character/DT_Character", "Fork/DT_ForkItemData", "Equipment/DT_Equipment", "Food/DT_FoodItemData"])
            Rows(directory, file, (id, v) =>
            {
                var element = Object(v, "ElementData");
                string? drop = null;
                var name = Object(v, "ItemName");
                t.Names[id] = Text(name, "SourceString") is { Length: > 0 } text ? text : Text(name, "CultureInvariantString");
                bool autoUse = Bool(v, "bAutoUseWhenAdd");
                string? look = null, maleLook = null;
                CosmeticUnlock? unlock = null;
                var uses = Uses(v, autoUse);
                if (autoUse && v.TryGetProperty("ToolDatas", out var tools) && tools.ValueKind == JsonValueKind.Array)
                {
                    string? Look(string key) => tools.EnumerateArray().Select(d => Text(d, key)).FirstOrDefault(d => d is not ("" or "None"));
                    (look, maleLook) = (Look("AppearanceID"), Look("MaleAppearanceID"));
                    foreach (var (field, kind) in new[] { ("AvatarID", CosmeticKind.Portrait), ("AvatarFrameID", CosmeticKind.Frame), ("ItemID", CosmeticKind.Card), ("ItemID", CosmeticKind.Medal),
                        ("TitleConfigID", CosmeticKind.Title), ("ThemeID", CosmeticKind.Theme), ("ShellID", CosmeticKind.Shell) })
                        if (unlock is null && !Text(v, "ItemType").EndsWith("::ITEM_TYPE_CHARACTER", StringComparison.Ordinal) && Look(field) is { } target) unlock = unlocks.GetValueOrDefault((kind, target.ToLowerInvariant()));
                    drop = tools.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.Object && Text(d, "TreasureBoxType").EndsWith("_FiXED", StringComparison.Ordinal))
                        .Select(d => Text(d, "DropID")).FirstOrDefault(d => d is not ("" or "None"));
                }
                if (Text(v, "ItemType").EndsWith("::ITEM_TYPE_MUSIC", StringComparison.Ordinal) && v.TryGetProperty("ToolDatas", out var music) && music.ValueKind == JsonValueKind.Array)
                {
                    var songs = music.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.Object).SelectMany(d =>
                        d.TryGetProperty("MusicIDs", out var many) && many.ValueKind == JsonValueKind.Array ? many.EnumerateArray().Select(m => m.GetString() ?? "") : [Text(d, "MusicID")])
                        .Where(m => m is not ("" or "None")).ToList();
                    if (songs.Count > 0) t.Records[id] = songs;
                }
                t.Items[id] = new ItemInfo(Text(v, "ItemType").Split("::ITEM_TYPE_")[^1], Number(v, "MaxAmount"),
                    (int)Number(element, "EXP"), Costs(Text(element, "CostGold")), drop, autoUse, look, maleLook,
                    Text(v, "ItemQuality").Split("QUALITY_")[^1], melt.GetValueOrDefault(Text(v, "MeltPackID")),
                    v.TryGetProperty("bCanDiscard", out var discard) && discard.ValueKind == JsonValueKind.True && Text(v, "DiscardDropID") is "" or "None", unlock,
                    uses, Number(v, "ItemCD"), Text(v, "ItemType").EndsWith("_FOOD", StringComparison.Ordinal) && Text(Object(v, "UseContext"), "SourceString").StartsWith("复活", StringComparison.Ordinal), Number(v, "ItemUseCount") > 0);
                t.Costumes.UnionWith(uses.Where(u => u.Kind == ItemUseKind.Costume).Select(u => u.Target));
            });
        Rows(directory, "Music/DT_PlayerMusic", (id, v) => t.Songs.Add(new SongInfo(id, Text(Object(v, "MusicTitle"), "SourceString"),
            Text(v, "SourceItemID") is "" or "None" && Text(v, "SourceQuestID") is "" or "None", Bool(v, "bIsListMusic"))));
        // The boats have a table of their own with the same columns.
        foreach (string table in new[] { "Vehicle/DT_vehicleModuleData", "Vehicle/DT_WaterVehicleModuleData" }) Rows(directory, table, (id, v) =>
        {
            string vehicle = Text(v, "VehicleID");
            List<string>? needs = [];
            (string, int)? furniture = null;
            if (v.TryGetProperty("FeatureActiveData", out var feature) && feature.ValueKind == JsonValueKind.Object &&
                feature.TryGetProperty("Requires", out var requires) && requires.ValueKind == JsonValueKind.Array)
                foreach (var need in requires.EnumerateArray())
                    if (Text(need, "ActiveType").EndsWith("::EFAT_Item", StringComparison.Ordinal)) needs?.Add(Text(need, "ID"));
                    // MaxValue counts from 0: its text asks for level 6 and the column says 5.
                    else if (Text(need, "ActiveType").EndsWith("::EFAT_SpFurniture", StringComparison.Ordinal)) furniture = (Text(need, "ID"), (int)Number(need, "MaxValue") + 1);
                    else needs = null;
            t.VehiclePaints.UnionWith(needs ?? []);
            t.VehicleParts[id] = new VehiclePart(id, vehicle, Text(v, "ModuleType"), Bool(v, "bWasDefault"), Text(v, "CurrencyID"), (int)Number(v, "ModulePrice"),
                Text(v, "ModifyCostId"), (int)Number(v, "ModifyPrice"), needs, furniture);
            if (!Bool(v, "bWasDefault")) return;
            if (!t.VehicleModules.TryGetValue(vehicle, out var modules)) t.VehicleModules[vehicle] = modules = [];
            modules.Add(id);
        });
        Rows(directory, "Vehicle/VehicleDeformDataTable", (id, v) => t.VehicleCondition[id] = ((float)Number(v, "MaxHP"),
            v.TryGetProperty("PartEnduranceMap", out var parts) && parts.ValueKind == JsonValueKind.Array
                ? [.. parts.EnumerateArray().Select(p => (Text(p, "Key").Split("::")[^1], p.GetProperty("Value").GetSingle()))] : []));
        var curves = new Dictionary<string, IReadOnlyDictionary<string, (float, float)[]>>(Ids);
        Rows(directory, "Vehicle/DT_VehicleData", (id, v) =>
        {
            string path = Text(Object(v, "EnduranceProps"), "ObjectPath").Split('.')[0];
            const string Root = "/Game/DataTable/";
            if (path.StartsWith(Root, StringComparison.Ordinal) && !curves.ContainsKey(path))
            {
                var parts = new Dictionary<string, (float, float)[]>(Ids);
                Rows(directory, path[Root.Length..], (part, c) => parts[part] = [.. c.GetProperty("Keys").EnumerateArray().Select(k => (Real(k, "Time"), Real(k, "Value")))]);
                curves[path] = parts;
            }
            t.VehicleRepairs[id] = new(Text(v, "RepairCurrentId"), curves.GetValueOrDefault(path) ?? new Dictionary<string, (float, float)[]>(),
                Real(v, "RepairTireCost"), Real(v, "RepairSpecialGlassCost"), Real(v, "ExplosionExtraCost"));
        });
        Rows(directory, "Character/DT_CharacterAbilityCityGroupConfig", (id, v) =>
        {
            foreach (var level in v.GetProperty("AbilityCityAttributeArray").EnumerateArray())
                foreach (var a in level.GetProperty("AbilityCityAttribute").EnumerateArray())
                    if (Real(a, "VehicleMaintainDiscount") is > 0 and var discount)
                    {
                        if (!t.RepairDiscounts.TryGetValue(id, out var list)) t.RepairDiscounts[id] = list = [];
                        list.Add(((int)Number(level, "AttributeLevel"), discount));
                    }
        });
        Rows(directory, "Vehicle/DT_VehicleItemData", (id, v) =>
        {
            var name = Object(v, "ItemName");
            string label = Text(name, "SourceString") is { Length: > 0 } source ? source : Text(name, "CultureInvariantString");
            string vehicleId = "";
            if (v.TryGetProperty("ToolDatas", out var tools) && tools.ValueKind == JsonValueKind.Array)
                foreach (var tool in tools.EnumerateArray())
                    if (Text(tool, "VehicleID") is { Length: > 0 } wanted) { vehicleId = wanted; break; }
            var meta = vehicleData.GetValueOrDefault(vehicleId, (Name: "", Type: "", Source: "", Key: "", Near: false));
            t.Names[id] = label;
            t.Items[id] = new ItemInfo("VEHICLE_KEY", Number(v, "MaxAmount"), 0, [], null);
            t.Vehicles[id] = new VehicleInfo(id, vehicleId, label, meta.Name, meta.Type, meta.Source, meta.Key, meta.Near,
                v.TryGetProperty("ItemCD", out var wait) && wait.ValueKind == JsonValueKind.Number ? wait.GetDouble() : 0);
        });

        // Spanish names taken from the client's own translation (F-176); the source text stays for what has none.
        string spanish = Path.Combine(directory, "Mint", "Names.es.json");
        if (File.Exists(spanish))
            foreach (var (id, name) in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(spanish))!) t.Names[id] = name;

        Rows(directory, "Character/DT_Character", (id, v) =>
        {
            var e = Object(v, "ElementData");
            var drops = new Dictionary<int, string>();
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("AwakenAwards", out var awards) && awards.ValueKind == JsonValueKind.Array)
                foreach (var award in awards.EnumerateArray())
                    if (int.TryParse(Text(award, "Key"), out int level)) drops[level] = Text(award, "Value");
            t.Characters[id] = new CharacterUpgradeInfo(Text(e, "UpgradePackId"), Text(e, "BreakthroughPackId"),
                Costs(Text(e, "AwakenCostItem")), (int)Number(e, "MaxAwakenLevel"), drops);
        });
        Rows(directory, "Fork/DT_ForkItemData", (id, v) =>
        {
            var e = Object(v, "ElementData");
            t.Forks[id] = new ForkUpgradeInfo(Text(e, "UpgradePackId"), Text(e, "BreakthroughPackId"), Text(e, "UpgradeStarPackID"),
                (int)Number(e, "MaxBreakthrough"), (int)Number(e, "MaxUpgradeStar"));
        });
        foreach (string file in (string[])["Character/DT_CharacterUpgradeDataTable", "Fork/DT_ForkUpgradeData"])
            Rows(directory, file, (id, v) => t.NeedExp[id] = (int)Number(v, "NeedExp"));
        foreach (string file in (string[])["Character/DT_CharacterBreakthroughDataTable", "Fork/DT_ForkBreakthroughData"])
            Rows(directory, file, (id, v) => t.Breakthroughs[id] = new BreakthroughInfo(
                (int)(Number(v, "MaxCharacterLevel") + Number(v, "MaxForkLevel")), (int)Number(v, "NeedMaxWorldLevel"),
                [.. Costs(Text(v, "NeedItems")), .. Costs(Text(v, "NeedGolds"))],
                v.TryGetProperty("RewardItems", out var rewards) && rewards.ValueKind == JsonValueKind.Array
                    ? rewards.EnumerateArray().Select(r => new ItemCost(Text(r, "ItemID"), Number(r, "Amount"))).ToList() : []));
        Rows(directory, "Fork/DT_ForkUpgradeStarDataTable", (id, v) => t.StarCost[id] = Costs(Text(v, "NeedGolds")));
        Rows(directory, "Character/DT_CharacterAbilityConfig", (id, v) =>
        {
            foreach (var ability in ((string[])["CharacterAbilityList", "PassiveAbilityList", "CityList"])
                .SelectMany(l => v.TryGetProperty(l, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : Enumerable.Empty<JsonElement>()))
            {
                var levels = new Dictionary<int, AbilityLevelInfo>();
                foreach (var level in Object(ability, "Value").GetProperty("LevelsCostItems").EnumerateArray())
                    levels[(int)Number(level, "Level")] = new AbilityLevelInfo((int)Number(level, "RequireTupoLevel"), (int)Number(level, "RequireAwakenLevel"),
                        level.GetProperty("CostItems").EnumerateArray().Select(c => new ItemCost(Text(c, "ID"), Number(c, "Number"))).ToList());
                t.Abilities[(id, Text(ability, "Key"))] = levels;
            }
        });
        Rows(directory, "Avarta/AvatarDataTable", (id, v) => t.Avatars[id] = new AvatarInfo(
            v.TryGetProperty("bAutoUnlock", out var given) && given.ValueKind == JsonValueKind.True,
            v.TryGetProperty("bNeedMatchSex", out var needs) && needs.ValueKind == JsonValueKind.True,
            Text(v, "RoleSex").EndsWith("::Male", StringComparison.Ordinal) ? 1 : 0));
        Rows(directory, "shop/GoodsDataTable", (id, v) =>
        {
            static bool Named(string text) => text is not ("" or "None");
            var conditions = Object(v, "UnlockCondition") is { ValueKind: JsonValueKind.Object } c && c.TryGetProperty("ShopUnlockDataArray", out var u)
                ? u.EnumerateArray().Select(x => new GoodsCondition(Text(x, "UnlockType").Split("::")[^1], Text(x, "TargetId"), Number(x, "TargetNum"))).ToList() : [];
            t.Goods[id] = new GoodsInfo(id, Text(v, "OwnerShopID"), Text(v, "ItemID"), (int)Number(v, "MixAmount"), Number(v, "MaxAmount"),
                Number(v, "LimitAmount"), Text(v, "RefreshType").Split("::")[^1], Text(v, "CurrencyID"), Number(v, "Price"),
                Bool(v, "bUseOff") ? Number(v, "OffPrice") : null,
                Bool(v, "bUseOffTime") ? new SalePeriod(OverseaDate(v, "OffStartTime"), OverseaDate(v, "OffEndTime")) : null,
                new SalePeriod(Bool(v, "UseLimitStartTime") ? OverseaDate(v, "LimitStartTime") : null, Bool(v, "UseLimitEndTime") ? OverseaDate(v, "LimitEndTime") : null),
                Named(Text(v, "UnLockID")) ? Text(v, "UnLockID") : "", Named(Text(v, "ProductId")), conditions);
        });
        return t;
    }

    static List<ItemUse> Uses(JsonElement item, bool autoUse)
    {
        var uses = new List<ItemUse>();
        if (!item.TryGetProperty("ToolDatas", out var tools) || tools.ValueKind != JsonValueKind.Array) return uses;
        foreach (var d in tools.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.Object))
        {
            static float Real(JsonElement v, string name) => v.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number ? n.GetSingle() : 0;
            if (Real(d, "HPAdd") > 0 || Real(d, "HPMult") > 0) uses.Add(new(ItemUseKind.Heal, Real(d, "HPAdd"), Real(d, "HPMult")));
            if (Object(d, "BuffData") is { ValueKind: JsonValueKind.Object } buff)
            {
                string effect = Text(Object(d, "BuffClass"), "AssetPathName").Split('.')[0].Split('/')[^1];
                if (effect.StartsWith("Buff_Food_", StringComparison.Ordinal))
                    uses.Add(new(ItemUseKind.Meal, Real(buff, "fStrengthAdd"), Real(buff, "fStrengthMult"), Real(buff, "fDuration"), Real(buff, "fPeriod"), effect["Buff_Food_".Length..]));
                else if (Text(Object(d, "BuffClass"), "AssetPathName").Contains("/Ginger/", StringComparison.Ordinal)) uses.Add(new(ItemUseKind.Costume, Target: effect));
            }
            if (Real(d, "AddStaminaValue") > 0) uses.Add(new(ItemUseKind.Stamina, Real(d, "AddStaminaValue"), Target: Text(d, "StaminaName")));
            if (autoUse && Text(d, "DropID") is not ("" or "None") and var drop && !Text(d, "TreasureBoxType").EndsWith("_RAND", StringComparison.Ordinal)) uses.Add(new(ItemUseKind.Pack, Target: drop));
            if (d.TryGetProperty("AddValueInfos", out var infos) && infos.ValueKind == JsonValueKind.Array && infos.GetArrayLength() > 0)
                uses.Add(new(ItemUseKind.Affinity, Roles: [.. infos.EnumerateArray().Select(i => (Text(i, "LikeabilityID"), (int)Number(i, "Height"), (int)Number(i, "Min"), (int)Number(i, "Max")))]));
            if (d.TryGetProperty("FashionDyeIds", out var dyes) && dyes.ValueKind == JsonValueKind.Array)
                foreach (string outfit in (string[])[Text(d, "FashionID"), Text(d, "MaleFashionID")])
                    if (outfit is not ("" or "None")) uses.Add(new(ItemUseKind.Dye, Target: outfit, Dyes: [.. dyes.EnumerateArray().Select(n => n.GetInt32())]));
        }
        return uses;
    }

    /// <summary>"OverseaTime" of a dated field, in UTC.</summary>
    internal static DateTimeOffset OverseaDate(JsonElement v, string name)
    {
        var d = Object(Object(v, name), "OverseaTime");
        return new DateTimeOffset((int)Number(d, "Year"), (int)Number(d, "Month"), (int)Number(d, "Day"), (int)Number(d, "Hour"),
            (int)Math.Max(Number(d, "minute"), Number(d, "Minute")), (int)Number(d, "Second"), TimeSpan.Zero);
    }

    internal static void Rows(string directory, string file, Action<string, JsonElement> row)
    {
        string path = Path.Combine(directory, file + ".json");
        if (!File.Exists(path)) return;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        if (doc.RootElement[0].TryGetProperty("Rows", out var rows) && rows.ValueKind == JsonValueKind.Object)
            foreach (var p in rows.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Object) row(p.Name, p.Value);
    }

    /// <summary>"item:amount,item:amount".</summary>
    static List<ItemCost> Costs(string text) => text.Split(',').Where(part => part.Contains(':')).Select(part =>
    {
        int colon = part.LastIndexOf(':');
        return new ItemCost(part[..colon].Trim(), long.Parse(part[(colon + 1)..], CultureInfo.InvariantCulture));
    }).ToList();

    static JsonElement Object(JsonElement v, string name)
    {
        if (v.ValueKind != JsonValueKind.Object) return default;
        if (v.TryGetProperty(name, out var exact)) return exact;
        // Property names of the engine ignore capitals and an update of the game does change them (AwardId, AwardID).
        foreach (var p in v.EnumerateObject())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return default;
    }
    internal static string Text(JsonElement v, string name) =>
        Object(v, name) is { ValueKind: JsonValueKind.String } s ? s.GetString()! : "";
    static bool Bool(JsonElement v, string name) => Object(v, name).ValueKind == JsonValueKind.True;
    /// <summary>A number with its decimals, which <see cref="Number"/> drops.</summary>
    static float Real(JsonElement v, string name) => Object(v, name) is { ValueKind: JsonValueKind.Number } n ? n.GetSingle() : 0;
    internal static long Number(JsonElement v, string name) =>
        Object(v, name) is { ValueKind: JsonValueKind.Number } n ? (long)n.GetDouble() : 0;
}

/// <summary>Prices of repairing one vehicle (client RVA 0x7C51A30).</summary>
public sealed record VehicleRepair(string Currency, IReadOnlyDictionary<string, (float Lost, float Price)[]> Parts, float Tire, float Glass, float Explosion)
{
    /// <summary>Linear between the points and flat outside them, as the curves say.</summary>
    public float Part(string part, float lost)
    {
        if (!Parts.TryGetValue(part, out var keys) || keys.Length == 0) return 0;
        int next = Array.FindIndex(keys, k => lost < k.Lost);
        if (next <= 0) return keys[next < 0 ? ^1 : 0].Price;
        var (a, b) = (keys[next - 1], keys[next]);
        return a.Price + (b.Price - a.Price) * (lost - a.Lost) / (b.Lost - a.Lost);
    }
}
