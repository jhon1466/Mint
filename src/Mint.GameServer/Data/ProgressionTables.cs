using System.Globalization;
using System.Text.Json;

namespace Mint.GameServer.Data;

/// <summary>One portrait: automatic for everybody, or tied to a protagonist (0 female, 1 male).</summary>
public sealed record AvatarInfo(bool Automatic, bool NeedsSex, int Sex)
{
    public bool Fits(int sex) => !NeedsSex || Sex == sex;
}

public sealed record ItemCost(string ItemId, long Amount);
/// <param name="AutoUse">The client uses the item as soon as it is received: it never stays in the bag.</param>
/// <param name="AutoUseDropId">Drop given instead of the item when it is used on pickup ("gold_1000").</param>
public sealed record ItemInfo(string Type, long MaxAmount, int Exp, IReadOnlyList<ItemCost> ExpCost, string? AutoUseDropId,
    bool AutoUse = false, string? AppearanceId = null, string? MaleAppearanceId = null,
    string Quality = "", IReadOnlyList<ItemCost>? Melt = null, bool CanDiscard = false);
public sealed record VehicleInfo(string ItemId, string VehicleId, string Name, string VehicleName, string VehicleType, string SourceType,
    string KeyType = "", bool SpawnNear = false, double Cooldown = 0);
/// <summary>A part of a vehicle, including its paint. <paramref name="Needs"/> are the items that unlock it; null when Mint cannot check the condition.</summary>
public sealed record VehiclePart(string Id, string VehicleId, string Type, bool Factory, string Currency, int Price, string FitCurrency, int FitPrice,
    IReadOnlyList<string>? Needs);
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
    /// <summary>Decorations and the part of the body where each one goes.</summary>
    public Dictionary<string, string> Decorations { get; } = new(Ids);
    /// <summary>Dice of the gacha; the item that gives one has the same id.</summary>
    public List<string> DiceSkins { get; } = [];
    /// <summary>Songs of the radio, in the order of the table (F-271).</summary>
    public List<SongInfo> Songs { get; } = [];
    /// <summary>Songs of each record or album of the bag.</summary>
    public Dictionary<string, IReadOnlyList<string>> Records { get; } = new(Ids);
    public Dictionary<string, VehiclePart> VehicleParts { get; } = new(Ids);
    /// <summary>Items that unlock a part of a vehicle (paint, smoke, marks).</summary>
    public HashSet<string> VehiclePaints { get; } = new(Ids);
    /// <summary>Factory parts of each vehicle.</summary>
    public Dictionary<string, List<string>> VehicleModules { get; } = new(Ids);
    /// <summary>Health and endurance of each part of a new vehicle, in the order of the table (F-229). Boats have none.</summary>
    public Dictionary<string, (float Health, IReadOnlyList<(string Part, float Endurance)> Parts)> VehicleCondition { get; } = new(Ids);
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
        Rows(directory, "Vehicle/DT_VehicleData", (id, v) =>
        {
            var name = Object(v, "Name");
            string label = Text(name, "SourceString") is { Length: > 0 } source ? source : Text(name, "LocalizedString");
            vehicleData[id] = (label, Text(v, "VehicleType").Split("::")[^1], Text(v, "GetVehicleSourceType").Split("::")[^1],
                Text(v, "VehicleKeyType").Split("::")[^1], Bool(v, "IsSpawnNear"));
        });
        foreach (string file in (string[])["Inventory/DT_ItemConfig", "Inventory/DT_CapitalItemConfig", "Character/DT_Character", "Fork/DT_ForkItemData", "Equipment/DT_Equipment", "Food/DT_FoodItemData"])
            Rows(directory, file, (id, v) =>
            {
                var element = Object(v, "ElementData");
                string? drop = null;
                var name = Object(v, "ItemName");
                t.Names[id] = Text(name, "SourceString") is { Length: > 0 } text ? text : Text(name, "CultureInvariantString");
                bool autoUse = Bool(v, "bAutoUseWhenAdd");
                string? look = null, maleLook = null;
                if (autoUse && v.TryGetProperty("ToolDatas", out var tools) && tools.ValueKind == JsonValueKind.Array)
                {
                    string? Look(string key) => tools.EnumerateArray().Select(d => Text(d, key)).FirstOrDefault(d => d is not ("" or "None"));
                    (look, maleLook) = (Look("AppearanceID"), Look("MaleAppearanceID"));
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
                    v.TryGetProperty("bCanDiscard", out var discard) && discard.ValueKind == JsonValueKind.True && Text(v, "DiscardDropID") is "" or "None");
            });
        Rows(directory, "Music/DT_PlayerMusic", (id, v) => t.Songs.Add(new SongInfo(id, Text(Object(v, "MusicTitle"), "SourceString"),
            Text(v, "SourceItemID") is "" or "None" && Text(v, "SourceQuestID") is "" or "None", Bool(v, "bIsListMusic"))));
        Rows(directory, "Vehicle/DT_vehicleModuleData", (id, v) =>
        {
            string vehicle = Text(v, "VehicleID");
            List<string>? needs = [];
            if (v.TryGetProperty("FeatureActiveData", out var feature) && feature.ValueKind == JsonValueKind.Object &&
                feature.TryGetProperty("Requires", out var requires) && requires.ValueKind == JsonValueKind.Array)
                foreach (var need in requires.EnumerateArray())
                    if (Text(need, "ActiveType").EndsWith("::EFAT_Item", StringComparison.Ordinal)) needs?.Add(Text(need, "ID"));
                    else needs = null;
            t.VehiclePaints.UnionWith(needs ?? []);
            t.VehicleParts[id] = new VehiclePart(id, vehicle, Text(v, "ModuleType"), Bool(v, "bWasDefault"), Text(v, "CurrencyID"), (int)Number(v, "ModulePrice"),
                Text(v, "ModifyCostId"), (int)Number(v, "ModifyPrice"), needs);
            if (!Bool(v, "bWasDefault")) return;
            if (!t.VehicleModules.TryGetValue(vehicle, out var modules)) t.VehicleModules[vehicle] = modules = [];
            modules.Add(id);
        });
        Rows(directory, "Vehicle/VehicleDeformDataTable", (id, v) => t.VehicleCondition[id] = ((float)Number(v, "MaxHP"),
            v.TryGetProperty("PartEnduranceMap", out var parts) && parts.ValueKind == JsonValueKind.Array
                ? [.. parts.EnumerateArray().Select(p => (Text(p, "Key").Split("::")[^1], p.GetProperty("Value").GetSingle()))] : []));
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
    internal static long Number(JsonElement v, string name) =>
        Object(v, name) is { ValueKind: JsonValueKind.Number } n ? (long)n.GetDouble() : 0;
}
