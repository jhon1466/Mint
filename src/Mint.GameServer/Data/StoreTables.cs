using System.Globalization;
using System.Text.Json;

namespace Mint.GameServer.Data;

/// <summary>Something that a store asks for: level of tycoon or of manager, units sold or level of a dish.</summary>
public sealed record StoreCondition(string Type, int Value, string Item = "");
/// <param name="Property">EStoreProperty.</param>
public sealed record StoreBonus(int Property, double Value);
public sealed record StoreBrandInfo(string Id, string Type, StoreCondition? Unlock, long Price, IReadOnlyList<StoreBonus> Bonuses);
public sealed record StoreItemLevel(int Level, double Price, StoreBonus? Bonus, IReadOnlyList<(string Item, int Amount)> Cost, IReadOnlyList<StoreCondition> Conditions);
public sealed record StoreItemInfo(string Id, IReadOnlyList<string> Entries, IReadOnlyList<(string Item, double Amount)> Materials, IReadOnlyList<StoreCondition> Unlock, bool Default, IReadOnlyList<StoreItemLevel> Levels);
public sealed record StoreFitmentInfo(string Id, IReadOnlyList<string> Brands, string Kind, IReadOnlyList<string> Items, string Default);
/// <summary>What the city ability of an employee gives to the dishes.</summary>
/// <param name="Kind">EEmployeeSkillEffectType.</param>
/// <param name="Entry">Label of the dishes that it counts.</param>
public sealed record StoreEffect(int Level, string Kind, StoreBonus Bonus, string Entry, int Count, int ItemLevel);
public sealed record StoreVane(string Id, DateTime Start, DateTime End, IReadOnlyList<string> Items, IReadOnlyList<StoreBonus> Bonuses);
public sealed record StoreWave(string Id, IReadOnlyList<(string Id, double Weight)> Pools, IReadOnlyList<(string Id, double Weight)> Menus, int Clients, double Every, double Next, bool Warning);
public sealed record StoreChallenge(int Type, double Seconds, int Stamina);
public sealed record StoreOnlineLevel(int Id, IReadOnlyList<(string Id, double Weight)> Waves, int WaveLimit, int ClientLimit, double Seconds,
    IReadOnlyList<StoreChallenge> Challenges, IReadOnlyList<StoreCondition> Unlock, int Min, int Max, bool BreakEnds);
public sealed record StoreOnlineItem(string Id, string Kind, string Base, string Cup, double Patience, IReadOnlyDictionary<int, int> Scores);
/// <param name="Effect">EStoreOnlineEmployeeSkillEffectType.</param>
public sealed record StoreOnlineEmployee(string Id, int Effect, double Value, int Limit, string Item, double Weight, string Ability, int AbilityLevel);
public sealed record StoreSection(int Id, IReadOnlyList<int> Levels, int NeedsSection, int NeedsStars, IReadOnlyList<(int Stars, string Drop)> Awards);
/// <param name="Type">Name of its condition; the exporter loses it and it was read from the package itself.</param>
public sealed record StoreGuideTask(string Drop, string Type, int Count, string Item, int Level);
public sealed record StoreGuideChapter(int Index, string Drop, IReadOnlyList<StoreGuideTask> Tasks);

/// <summary>Tables of the own store (F-251).</summary>
public sealed class StoreTables
{
    public Dictionary<string, StoreBrandInfo> Brands { get; } = [];
    public Dictionary<string, StoreItemInfo> Items { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Employees { get; } = [];
    public Dictionary<string, StoreFitmentInfo> Fitments { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, (int Popularity, StoreBonus? Bonus)> Pieces { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<(int Popularity, double Bonus)>> Popularity { get; } = [];
    /// <summary>City ability to what it does in the store.</summary>
    public Dictionary<string, List<StoreEffect>> Effects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<StoreVane> Vanes { get; } = [];
    public Dictionary<string, (int Seconds, double Weight)> Events { get; } = [];
    public List<List<TimeSpan>> Intervals { get; } = [];
    public Dictionary<int, StoreOnlineLevel> Online { get; } = [];
    public Dictionary<string, StoreWave> Waves { get; } = [];
    public Dictionary<string, List<(string Id, double Weight)>> Pools { get; } = [];
    public Dictionary<string, List<(string Id, double Weight)>> Menus { get; } = [];
    public Dictionary<string, (bool Vision, double Patience)> Clients { get; } = [];
    public Dictionary<string, StoreOnlineItem> OnlineItems { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, StoreOnlineEmployee> OnlineEmployees { get; } = [];
    public SortedDictionary<int, StoreSection> Sections { get; } = [];
    public SortedDictionary<int, StoreGuideChapter> Guide { get; } = [];
    /// <summary>Experience to leave each manager level.</summary>
    public SortedDictionary<int, int> Levels { get; } = [];
    public Dictionary<int, int> StorageHours { get; } = [];
    public Dictionary<int, double> Delivery { get; } = [];
    public Dictionary<int, int> Combo { get; } = [];
    public int MaxMinutes { get; private set; } = 4320;
    public int VaneLevel { get; private set; } = 20;
    public int RestockLevel { get; private set; } = 40;
    public int Cakes { get; private set; } = 6;
    public int Hammer { get; private set; } = 20;
    public string Stamina { get; private set; } = "CityStamina";
    public IReadOnlyList<string> Special { get; private set; } = [];

    static readonly string[] Properties = ["Store_Property_None", "Property_Store_Brand_ID", "Cuisine_Price_Base_Property", "Cuisine_Price_Extra_Property", "Cuisine_Price_Percentage_Property",
        "Passenger_Flow_Volume_Base_Property", "Passenger_Flow_Volume_Extra_Property", "Passenger_Flow_Volume_Percentage_Property", "Consume_Will_Base_Property", "Consume_Will_Extra_Property",
        "Consume_Will_Percentage_Property", "Guaranteed_Consume_Will_Property", "New_Materials_Consume_Reduce_Property", "Event_Income_Extra_Property", "Business_Income_Increase_Property",
        "Store_Property_Max", "Business_Experience_Percentage_Property"];
    static readonly string[] OnlineEffects = ["None", "Coffee_Making", "Auto_Attack_Vision", "Patience_Increase", "Tip", "Weight", "Add_Item", "Item_Price_Increase", "Double_Hit_Increase_Score", "Double_Hit", "Item_Price_Increase_Per"];
    static readonly string[] Challenges = ["None", "Turnover", "Double_Hit", "Turnover_And_Double_Hit", "Finish_Turnover_In_Time"];

    public static StoreTables Load(string directory)
    {
        var t = new StoreTables();
        static JsonElement Get(JsonElement v, string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var o) ? o : default;
        static double Real(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : 0;
        static int Whole(JsonElement v, string name) => (int)Real(v, name);
        static bool Yes(JsonElement v, string name) => Get(v, name).ValueKind == JsonValueKind.True;
        static IEnumerable<JsonElement> List(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];
        static string Text(JsonElement v, string name) => ProgressionTables.Text(v, name);
        static string Word(JsonElement v, string name) => Text(v, name).Split("::")[^1];
        static IReadOnlyList<string> Names(JsonElement v, string name) => [.. List(v, name).Select(x => (x.GetString() ?? "").Split("::")[^1])];
        static string Named(string text) => text == "None" ? "" : text;
        static StoreBonus? Bonus(JsonElement v) =>
            Array.IndexOf(Properties, Word(v, "PropertyType")) is > 0 and var id ? new StoreBonus(id, Real(Get(v, "PropertyData"), "PropertyValue")) : null;
        static StoreCondition Condition(JsonElement v)
        {
            var data = Get(v, "ConditionData");
            string type = Word(v, "ConditionType");
            int value = data.ValueKind != JsonValueKind.Object ? 0 : data.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Number).Select(p => (int)p.Value.GetDouble()).FirstOrDefault();
            string item = data.ValueKind != JsonValueKind.Object ? "" : data.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).Select(p => p.Value.GetString() ?? "").FirstOrDefault() ?? "";
            return new StoreCondition(type, value, item);
        }
        static IReadOnlyList<StoreCondition> Conditions(JsonElement v, string name) => [.. List(v, name).Select(Condition).Where(c => c.Type != "Store_Brand_None")];
        static List<(string Id, double Weight)> Weights(JsonElement v, string name) => [.. List(v, name).Select(x => (Text(x, "ID"), Real(x, "Weight")))];
        static DateTime Date(JsonElement v) => Whole(v, "Year") is > 0 and var year ? new DateTime(year, Whole(v, "Month"), Whole(v, "Day"), Whole(v, "Hour"), Whole(v, "minute"), Whole(v, "Second"), DateTimeKind.Utc) : default;
        void Rows(string file, Action<string, JsonElement> row) => ProgressionTables.Rows(directory, "StoreManagement/" + file, row);

        Rows("DT_StoreBrand", (id, v) => t.Brands[id] = new(id, Word(v, "StoreType"), Condition(Get(v, "StoreUnlockCondition")) is { Type: not ("" or "Store_Brand_None") } c ? c : null,
            (long)Real(v, "SellingPrice"), [.. List(v, "PropertyDatas").Select(Bonus).OfType<StoreBonus>()]));
        Rows("DT_StoreStaticItemData", (id, v) => t.Items[id] = new(id, Names(v, "ItemEntrys"), [.. List(v, "ConsumeItems").Select(x => (Text(x, "ItemID"), Real(x, "ItemCount")))],
            Conditions(v, "UnlockConditions"), Yes(v, "IsDefaultUnlock"), [.. List(v, "ItemBaseInfos").Select(x => new StoreItemLevel(Whole(x, "ItemLevel"), Real(x, "ItemSellPrice"), Bonus(Get(x, "PropertyData")),
                [.. List(x, "UpgradeConsumeItems").Select(i => (Text(i, "ItemID"), Whole(i, "ItemCount")))], Conditions(x, "UpgradeConditions")))]));
        Rows("DT_StoreEmployee", (id, _) => t.Employees.Add(id));
        Rows("DT_StoreBrandFitment", (id, v) => t.Fitments[id] = new(id, Names(v, "BelongStoreBrandIDs"), Word(v, "FitmentType"), Names(v, "ItemIds"), Text(v, "DefaultFitmentItemID") is { Length: > 0 } d ? d : "None"));
        Rows("DT_StoreBrandFitmentMesh", (id, v) => t.Pieces[id] = (Whole(v, "PopularityValue"), Bonus(Get(v, "PropertyData"))));
        Rows("DT_StoreBrandPopularity", (id, v) => t.Popularity[id] = [.. List(v, "PopularityValues").Select(x => (Whole(x, "PopularityValue"), Real(x, "AddPer")))]);
        Rows("DT_StoreWeathervane", (id, v) => t.Vanes.Add(new(id, Date(Get(v, "StartTime")), Date(Get(v, "EndTime")), Names(v, "ItemIds"), [.. List(v, "EventPropertyNodes").Select(Bonus).OfType<StoreBonus>()])));
        Rows("DT_StoreEvent", (id, v) => t.Events[id] = (Whole(v, "StoreEventCD"), Real(v, "Weight")));
        Rows("DT_StoreBrandIntervalModel", (_, v) => t.Intervals.Add([.. List(v, "BrandIntervals").Select(x => new TimeSpan(Whole(x, "Hour"), Whole(x, "minute"), 0))]));
        Rows("DT_StoreBrandOnlineWave", (id, v) => t.Waves[id] = new(id, Weights(v, "ClientWaves"), Weights(v, "MenuWaves"), Whole(v, "ClientCount"), Real(v, "ClientRefreshInterval"), Real(v, "WaveRefreshInterval"), Yes(v, "bClientWarningUI")));
        Rows("DT_StoreBrandOnlineClientPool", (id, v) => t.Pools[id] = Weights(v, "ClientPool"));
        Rows("DT_StoreBrandOnlineMenu", (id, v) => t.Menus[id] = [.. List(v, "Items").Select(x => (Text(x, "ItemID"), Real(x, "Weight")))]);
        Rows("DT_StoreBrandOnlineClientConfig", (id, v) => t.Clients[id] = (Yes(v, "bIsVision"), Real(v, "PatiencePer")));
        Rows("DT_StoreBrandOnlineItemConifg", (id, v) => t.OnlineItems[id] = new(id, Word(v, "ItemType"), Word(v, "OnlineBaseType"), Word(v, "CoffeeCupType"), Real(v, "PatienceValue"),
            List(v, "ItemScoreArray").ToDictionary(x => Whole(x, "Level"), x => Whole(x, "Score"))));
        Rows("DT_StoreOnlineEmployeeConfig", (id, v) =>
        {
            var effect = Get(v, "EmployeeSkillEffect");
            var item = Get(effect, "OnlineItemID");
            t.OnlineEmployees[id] = new(id, Array.IndexOf(OnlineEffects, Word(effect, "EmployeeSkillEffectType").Split("Skill_Effect_")[^1]), Real(effect, "Value"), Whole(effect, "IncreaseCountLimit"),
                Named(Text(item, "ItemID")), Real(item, "Weight"), Text(v, "CityAbilityId"), Whole(v, "CityAbilityLevel"));
        });
        var rules = new Dictionary<string, JsonElement>();
        Rows("DT_StoreBrandOnlineLevelConfig", (id, v) => rules[id] = v.Clone());
        Rows("DT_StoreBrandOnline", (id, v) =>
        {
            if (!int.TryParse(id, out int number) || !rules.TryGetValue(id, out var rule)) return;
            t.Online[number] = new(number, Weights(v, "Waves"), Whole(v, "WaveLimit"), Whole(v, "ClientLimit"), Real(v, "OnlineTime"),
                [.. List(rule, "OnlineChallenges").Select(x => new StoreChallenge(Array.IndexOf(Challenges, Word(x, "OnlineChallengeType").Split("Online_Challenge_")[^1]), Real(x, "ChallengTime"), Whole(x, "ConsumeStaminaCount")))],
                Conditions(rule, "UnlockConditions"), Whole(rule, "OnlineChallengeCurrencyCountMin"), Whole(rule, "OnlineChallengeCurrencyCountMax"), Yes(rule, "bBreakDoubleHitToGameOver"));
        });
        Rows("DT_StoreBrandOnlineSectionConfig", (id, v) =>
        {
            var stars = List(v, "SectionConditions").FirstOrDefault(x => Word(x, "SectionConditionType") == "Store_Online_Section_Star_Count");
            t.Sections[int.Parse(id, CultureInfo.InvariantCulture)] = new(int.Parse(id, CultureInfo.InvariantCulture), [.. Names(v, "ChallengeLevelIDs").Select(int.Parse)], Whole(stars, "Section"), Whole(stars, "StarCount"),
                [.. List(v, "StarAwards").Select(x => (Whole(x, "StarCount"), Text(x, "DropID")))]);
        });
        Rows("DT_GuideStoreBrandDataTable", (_, v) => t.Guide[Whole(v, "ChapterIndex")] = new(Whole(v, "ChapterIndex"), Text(v, "ChapterDropID"), [.. List(v, "SectionArray").Select(x =>
            Get(x, "Condition") is var c ? new StoreGuideTask(Text(x, "DropID"), Text(c, "Type"), Whole(c, "ReqCnt"), Text(c, "TargetItemID"), Whole(c, "ReqLevel")) : null!)]));
        ProgressionTables.Rows(directory, "Character/DT_CharacterAbilityCityGroupConfig", (id, v) =>
        {
            var effects = List(v, "AbilityCityAttributeArray").SelectMany(level => List(level, "AbilityCityAttribute").SelectMany(a => List(a, "SkillEffects"))
                .Select(e => Bonus(Get(e, "PropertyFiltrateData")) is { } bonus
                    ? new StoreEffect(Whole(level, "AttributeLevel"), Word(e, "SkillEffectType"), bonus, Word(e, "ItemEntry"), Whole(e, "EntryCount"), Whole(e, "SellItemLevel")) : null)).OfType<StoreEffect>().ToList();
            if (effects.Count > 0) t.Effects[id] = effects;
        });
        string asset = Path.Combine(directory, "StoreManagement", "StoreManagementDataAsset.json");
        if (!File.Exists(asset)) return t;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(asset));
        var p = Get(doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement[0] : doc.RootElement, "Properties");
        foreach (var x in List(p, "StoreManagerLevelMap")) t.Levels[int.Parse(Text(x, "Key"))] = Whole(x, "Value");
        foreach (var x in List(p, "RepertoryTimeMap")) t.StorageHours[int.Parse(Text(x, "Key"))] = Whole(x, "Value");
        foreach (var x in List(p, "DeliveryCostPerMap")) t.Delivery[int.Parse(Text(x, "Key"))] = Real(x, "Value");
        foreach (var x in List(p, "DoubleHitAwardMap")) t.Combo[int.Parse(Text(x, "Key"))] = Whole(x, "Value");
        (t.MaxMinutes, t.VaneLevel, t.RestockLevel) = (Whole(p, "StoreBrandRunTimeMax"), Whole(p, "WeathervaneManagerLevelUnlock"), Whole(p, "ManagerLevelUnlockAutoReplenishment"));
        (t.Cakes, t.Hammer, t.Stamina, t.Special) = (Whole(p, "CakeCount"), Whole(p, "DriveVisionScore"), Text(p, "OnlineStamina"), Names(p, "SpecialOnlineItems"));
        return t;
    }
}
