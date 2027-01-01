using System.Globalization;
using System.Text.Json;

namespace Mint.GameServer.Data;

/// <param name="Guests">How many characters can move in.</param>
/// <param name="Arrive">Points where a character appears when it is invited.</param>
/// <param name="Stay">Points where it is found afterwards.</param>
public sealed record HouseInfo(string Id, string Currency, long Price, string Plan, string Right, string Teleport, bool CanBuy, int Guests, IReadOnlyList<string> Arrive, IReadOnlyList<string> Stay);
/// <summary>A character that can move into a house.</summary>
/// <param name="Affinity">Id of its affinity, and the level it needs.</param>
/// <param name="Gender">ECharGenderType: everybody in a house has the same one.</param>
/// <param name="Body">Blueprint of the character in its home clothes.</param>
public sealed record GuestInfo(string Id, string Affinity, int Level, int Gender, string Body);
public sealed record RoomPlan(string Id, string Room, string Currency, long Price, IReadOnlyList<string> Gifts);
/// <param name="Type">Number of its EItemType, as the record of placed furniture keeps it.</param>
/// <param name="Figure">Goes on a shelf, not on the floor.</param>
public sealed record FurnitureInfo(string Id, int Type, bool Room, string Kind, bool Figure);
/// <summary>FTransform: rotation, place and scale.</summary>
public readonly record struct Place(double Qx, double Qy, double Qz, double Qw, double X, double Y, double Z, double Sx = 1, double Sy = 1, double Sz = 1);
public sealed record FurnitureSpot(string Item, Place At, string Used);
public sealed record SpecialCost(string Item, int Count, bool Progress);
/// <param name="Drop">What it gives, <paramref name="Times"/> times every day or, if <paramref name="Weekly"/>, every week.</param>
/// <param name="Shown">Numbers of the text of the level: odds or amounts of the drops that the tables of the client do not have.</param>
public sealed record SpecialLevel(int Level, IReadOnlyList<SpecialCost> Cost, string Drop, int Times, bool Weekly, int UnitTime, int UnitValue, int MaxValue, string Attribute, double Fixed, float Saving, IReadOnlyList<int> Shown);
/// <param name="Activate">None, CostItem, Interact, Quest, Photo or AddItem.</param>
/// <param name="FreeLevels">Levels that do not need <paramref name="House"/>.</param>
public sealed record SpecialFurniture(string Id, string Type, string Activate, IReadOnlyList<ItemCost> Conditions, string House, int FreeLevels,
    IReadOnlyList<string> Houses, IReadOnlyList<SpecialLevel> Levels);
public sealed record RoomMotion(string Id, string Character, int LikeabilityLevel, string Item, int Times, int Points);

/// <summary>Temperature of a room by weather. It starts in one of the ranges and moves a little every hour.</summary>
public sealed record RoomWeather(string Id, double Min, double Max, IReadOnlyList<(double Min, double Max, int Weight)> Ranges, double StepMin, double StepMax);

/// <summary>Tables of houses and furniture (F-247).</summary>
public sealed class HomeTables
{
    static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    // EItemType, in its order.
    static readonly string[] Types = ("NONE EQUIPMENT CONSUMABLE CHARACTER CAPITAL FORK QUEST IMPORTANT FORK_MATERIAL COOK_BOOK COOK_MATERIAL COOK_FOOD CHARACTER_FRAGMENT EQUIPMENT_CORE " +
        "AUTO_USE SHOWCASE STOREM FURNITURE LIKEABILITY_GIFT EQUIPMENT_MATERIAL MUSIC LOTTERY VEHICLE_KEY LANDSPACE FLOWERPOT RENTAL_VEHICLE FIGURES FLOWER " +
        "BIG_FLOWER LANDSPACE_CIRCLE GACHA_BOX VEHICLE_ASSISTANT DISCOUNT_CARD EXCHANGE_TICKET SHOP_POINT EMOJI LOCKER_KEY WORLD_CHANGE FASHION MOVABLEPLAYER " +
        "SMART_VEHICLE_KEY FISH FISH_BAIT FISH_ROD DIVINATION_CRYSTAL ROB_BANK VEHICLE_SKIN GLIDE LIKEABILITY_RELATION CHARACTER_CARD FIGURES_FIRST " +
        "ROB_BANK_IMPORTANT LIMITED_COUNT_VEHICLE_KEY FINAL_TOWER_CONSUMABLE FINAL_TOWER_COOK_FOOD FINAL_TOWER_WEAPON FINAL_TOWER_CHEST FINAL_TOWER_LEGS " +
        "FINAL_TOWER_SHOULDER FINAL_TOWER_SHOES FINAL_TOWER_ACCESSORY1 FINAL_TOWER_ACCESSORY2 FINAL_TOWER_CHARACTER FINAL_TOWER_AUTO_USE FISH_KEEP " +
        "LANDSPACE_BIG LANDSPACE_CIRCLE_BIG SEED FRUIT DECORATION DEFENDATHENA_CONSUMABLE MUSEUM_DETECTIVE TANKBATTLE_BULLET TANKBATTLE_CONSUMABLE WORLD_LAYOUT " +
        "GUN_SKIN").Split(' ');

    public Dictionary<string, HouseInfo> Houses { get; } = new(Ids);
    public Dictionary<string, GuestInfo> Guests { get; } = new(Ids);
    /// <summary>Places of the guests inside the houses (RoomNpc_xxx).</summary>
    public Dictionary<string, Place> Points { get; } = new(Ids);
    public Dictionary<string, RoomPlan> Plans { get; } = new(Ids);
    public Dictionary<string, FurnitureInfo> Furniture { get; } = new(Ids);
    public Dictionary<string, (int Comfort, int Collect)> Attributes { get; } = new(Ids);
    /// <summary>Collection points of each level, and its reward.</summary>
    public SortedDictionary<int, (int Points, string Drop)> Collection { get; } = [];
    public Dictionary<string, int> MaxCount { get; } = new(Ids);
    public Dictionary<string, List<FurnitureSpot>> Spots { get; } = new(Ids);
    public Dictionary<string, List<FurnitureSpot>> SpecialSpots { get; } = new(Ids);
    public Dictionary<string, SpecialFurniture> Special { get; } = new(Ids);
    public Dictionary<string, RoomMotion> Motions { get; } = new(Ids);
    /// <summary>What each food and each water of the aquarium does.</summary>
    public Dictionary<string, double> Feeds { get; } = new(Ids);
    public Dictionary<string, double> Waters { get; } = new(Ids);
    /// <summary>Controller of the aquarium: how long it lasts, what it loses every hour and how much the acidity counts.</summary>
    public float ControllerLife { get; private set; }
    public (double Min, double Max) ControllerWear { get; private set; }
    public double ControllerPh { get; private set; }
    public Dictionary<string, RoomWeather> Weather { get; } = new(Ids);
    /// <summary>DA_RealEstate.CollectTotalMax.</summary>
    public const int MaxCollect = 23680;

    public SpecialFurniture? Of(string type) => Special.Values.FirstOrDefault(s => s.Type == type);

    static string Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } s && s != "None" ? s : "";
    static double Number(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
    static bool Flag(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    static JsonElement Child(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
    static List<JsonElement> Items(JsonElement e, string name) => Child(e, name) is { ValueKind: JsonValueKind.Array } v ? [.. v.EnumerateArray()] : [];
    static List<string> Names(JsonElement e, string name) => [.. Items(e, name).Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!)];
    static string Kind(string value) => value[(value.LastIndexOf(':') + 1)..];
    static Place At(JsonElement t)
    {
        JsonElement r = Child(t, "Rotation"), p = Child(t, "Translation"), s = Child(t, "Scale3D");
        return new(Number(r, "X"), Number(r, "Y"), Number(r, "Z"), Number(r, "W"), Number(p, "X"), Number(p, "Y"), Number(p, "Z"), Number(s, "X"), Number(s, "Y"), Number(s, "Z"));
    }

    public static HomeTables Load(string directory)
    {
        var t = new HomeTables();
        ProgressionTables.Rows(directory, "RealEstate/DT_RealEstate", (id, v) => t.Houses[id] = new(id, Text(v, "CostCapital"), (long)Number(v, "CostAmount"),
            Text(v, "DecorationId"), Text(v, "UnLockID"), Text(v, "TeleportID"), Flag(v, "CanBuy"), (int)Number(v, "InviteCount"),
            Names(v, "TransformPoints"), Names(v, "InviteTransformPoints")));
        ProgressionTables.Rows(directory, "Abyss/DT_SpawnMonsterTransform", (id, v) => { if (id.StartsWith("RoomNpc", StringComparison.OrdinalIgnoreCase)) t.Points[id] = At(Child(v, "Transform")); });
        ProgressionTables.Rows(directory, "Character/DT_Character", (id, v) =>
        {
            var e = Child(v, "ElementData");
            string home = Text(e, "DefaultFashionID");
            var body = Items(e, "FashionList").Where(f => Text(f, "FashionID") == home).Select(f => Text(Child(f, "CharacterClass"), "AssetPathName")).FirstOrDefault() ?? "";
            if (!Flag(v, "bIsInvite") || body.Length == 0) return;
            t.Guests[id] = new(id, Text(e, "LikeabilityID"), (int)Number(e, "UnlockLevel"), Kind(Text(e, "CharGenderType")) switch { "male" => 1, "female" => 2, _ => 0 }, body);
        });
        ProgressionTables.Rows(directory, "Room/DT_RoomDiyData", (id, v) => t.Plans[id] = new(id, Text(v, "RoomId"), Text(v, "CostCapital"), (long)Number(v, "BuyPrice"), Names(v, "AwardItemIds")));
        ProgressionTables.Rows(directory, "RealEstate/DT_FurnitureAttributeDataTable", (id, v) => t.Attributes[id] = ((int)Number(v, "Comfort"), (int)Number(v, "Collect")));
        ProgressionTables.Rows(directory, "RealEstate/DT_FurnitureCollectDataTable", (_, v) => t.Collection[(int)Number(v, "Level")] = ((int)Number(v, "Value"), Text(v, "DropGroupID")));
        ProgressionTables.Rows(directory, "Room/DT_RoomFurnitureLoad", (id, v) => t.MaxCount[id] = (int)Number(v, "MaxCount"));
        ProgressionTables.Rows(directory, "Inventory/DT_ItemConfig", (id, v) =>
        {
            if (Text(v, "ItemType").EndsWith("::ITEM_TYPE_FISH_KEEP", StringComparison.Ordinal))
            {
                var use = Child(v, "ElementData");
                if (Number(use, "CapacityValue") is > 0 and var food) t.Feeds[id] = food;
                else if (Number(use, "EffectValue") is not 0 and var effect) t.Waters[id] = effect;
                else if (Number(use, "MaxEndurance") is > 0 and var life)
                    (t.ControllerLife, t.ControllerWear, t.ControllerPh) = ((float)life, (Number(Child(use, "ReduceEnduranceRange"), "X"), Number(Child(use, "ReduceEnduranceRange"), "Y")), Number(use, "PHFactor"));
                return;
            }
            int type = Array.IndexOf(Types, Text(v, "ItemType").Replace("EItemType::ITEM_TYPE_", "").ToUpperInvariant());
            var element = Child(v, "ElementData");
            bool figure = Child(v, "ExtensionData") is { ValueKind: JsonValueKind.Object } more && more.TryGetProperty("HandmadeActorClass", out _);
            if (type >= 0 && (figure || Text(element, "FurnitureType").Length > 0)) t.Furniture[id] = new(id, type, Flag(element, "bAllowRoomLayout"), Kind(Text(element, "FurnitureType")), figure);
        });
        ProgressionTables.Rows(directory, "Room/DT_RoomFurnitureTransform", (id, v) =>
        {
            t.Spots[id] = [.. Items(v, "NormalTransforms").Select(s => new FurnitureSpot(Text(s, "FurnitureID"), At(Child(s, "Transform")), Text(s, "UsedItemID")))];
            t.SpecialSpots[id] = [.. Items(v, "SpecialTransformMap").Select(s => new FurnitureSpot(Text(s, "Key"), At(Child(s, "Value")), ""))];
        });
        ProgressionTables.Rows(directory, "Room/DT_SpecialFurniture", (id, v) =>
        {
            var activate = Child(v, "ActivateData");
            t.Special[id] = new(id, Kind(Text(v, "FurnitureType")), Kind(Text(activate, "ActivateType")),
                [.. Items(activate, "Conditions").Select(c => new ItemCost(Text(c, "TargetId"), (long)Number(c, "Count")))], Text(v, "UnlockHouseID"), (int)Number(v, "PreUnlockMaxLevel"), Names(v, "HosuesIDs"),
                [.. Items(v, "UpgradeLevels").Select(l =>
                {
                    var gives = Child(l, "FurnitureRewardData");
                    bool weekly = Number(gives, "BenefitRefreshWeekDay") > 0;
                    return new SpecialLevel((int)Number(l, "Level"),
                        [.. Items(l, "UpgradeMaterials").Select(m => new SpecialCost(Text(m, "MaterialID"), (int)Number(m, "Count"), Text(m, "MaterialType").EndsWith("::Progress", StringComparison.Ordinal)))],
                        Text(gives, "DropID"), (int)Number(gives, "BenefitCount"), weekly, (int)Number(gives, "UnitTime"), (int)(Number(gives, "UnitValue") + Number(gives, "EnergyValue")),
                        (int)(Number(gives, "MaxValue") + Number(gives, "EnergyMaxValue")), Text(gives, "AttributeID"), Number(gives, "FixValue"), (float)Number(gives, "ConsumeReduceValue"),
                        [.. System.Text.RegularExpressions.Regex.Matches(Text(Child(l, "NpcInteractUIDescription"), "SourceString"), @"\d+").Select(m => int.Parse(m.Value, CultureInfo.InvariantCulture))]);
                })]);
        });
        ProgressionTables.Rows(directory, "Room/DT_CharacterMotionData", (id, v) => t.Motions[id] = new(id, Text(v, "MainCharacterId"), (int)Number(v, "LikeabilityLevel"),
            Text(v, "ItemID"), (int)Number(v, "UseTimes"), (int)Number(v, "AddLikeabilityValue")));
        ProgressionTables.Rows(directory, "Room/DT_RoomTemperatureData", (id, v) => t.Weather[id] = new(id, Number(Child(v, "RoomTemperatureRange"), "X"), Number(Child(v, "RoomTemperatureRange"), "Y"),
            [.. Items(v, "RoomTemperatureList").Select(r => (Number(r, "MinTemperature"), Number(r, "MaxTemperature"), (int)Number(r, "Weight")))],
            Number(Child(v, "FloatRange"), "X"), Number(Child(v, "FloatRange"), "Y")));
        return t;
    }

    /// <summary>FTransform::ToString: place | pitch, yaw, roll | scale.</summary>
    public static string Write(Place p)
    {
        const double Degrees = 180 / Math.PI;
        static double Axis(double angle) { angle %= 360; if (angle < 0) angle += 360; return angle > 180 ? angle - 360 : angle; }
        double test = p.Qz * p.Qx - p.Qw * p.Qy;
        double yaw = Math.Atan2(2 * (p.Qw * p.Qz + p.Qx * p.Qy), 1 - 2 * (p.Qy * p.Qy + p.Qz * p.Qz)) * Degrees, pitch, roll;
        if (test < -0.4999995) { pitch = -90; roll = Axis(-yaw - 2 * Math.Atan2(p.Qx, p.Qw) * Degrees); }
        else if (test > 0.4999995) { pitch = 90; roll = Axis(yaw - 2 * Math.Atan2(p.Qx, p.Qw) * Degrees); }
        else
        {
            pitch = Math.Asin(2 * test) * Degrees;
            roll = Math.Atan2(-2 * (p.Qw * p.Qx + p.Qy * p.Qz), 1 - 2 * (p.Qx * p.Qx + p.Qy * p.Qy)) * Degrees;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{p.X:F6},{p.Y:F6},{p.Z:F6}|{pitch + 0.0:F6},{yaw + 0.0:F6},{roll + 0.0:F6}|{p.Sx:F6},{p.Sy:F6},{p.Sz:F6}");
    }

    /// <summary>FTransform::InitFromString: what <see cref="Write"/> gives. Null if it is not a place.</summary>
    public static Place? Read(string text)
    {
        var parts = text.Split('|').Select(p => p.Split(',').Select(n => double.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : double.NaN).ToArray()).ToArray();
        if (parts.Length != 3 || parts.Any(p => p.Length != 3 || p.Any(double.IsNaN))) return null;
        const double Half = Math.PI / 360;
        var (sp, cp) = Math.SinCos(parts[1][0] % 360 * Half);
        var (sy, cy) = Math.SinCos(parts[1][1] % 360 * Half);
        var (sr, cr) = Math.SinCos(parts[1][2] % 360 * Half);
        return new(cr * sp * sy - sr * cp * cy, -cr * sp * cy - sr * cp * sy, cr * cp * sy - sr * sp * cy, cr * cp * cy + sr * sp * sy,
            parts[0][0], parts[0][1], parts[0][2], parts[2][0], parts[2][1], parts[2][2]);
    }

    /// <summary>Id of a placed piece: StrCrc32 of its name and its place without decimals. The client looks for it with the same sum.</summary>
    public static uint Id(string item, double x, double y, double z)
    {
        static long Whole(double v) => (long)Math.Round(v + v - 0.5, MidpointRounding.ToEven) >> 1;
        uint crc = 0xFFFFFFFF;
        foreach (char letter in $"{item}_{(int)Whole(x)}_{(int)Whole(y)}_{(int)Whole(z)}")
            for (int i = 0, c = letter; i < 4; i++, c >>= 8)
            {
                crc ^= (byte)c;
                for (int bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        return ~crc;
    }
}
