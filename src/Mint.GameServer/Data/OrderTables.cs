using System.Text.Json;

namespace Mint.GameServer.Data;

/// <param name="Points">Points of city stamina by grade S, A, B, C.</param>
public sealed record OrderPay(int[] Points, string[] Drops);
/// <param name="Pay">By journey: 0 short, 1 long.</param>
public sealed record DeliveryOrder(string Id, string Goods, string Quest, double X, double Y, bool Special, IReadOnlyDictionary<int, OrderPay> Pay);
public sealed record DeliveryPoint(string Id, double X, double Y, int Weight, bool Special, IReadOnlyList<(string Order, int Weight, int Journey)> Orders);
/// <param name="Bands">Lowest value of each band and what it adds to the satisfaction, from the highest.</param>
public sealed record GoodsRule(double Full, IReadOnlyList<(double From, int Add)> Bands)
{
    public int Of(double value) => Bands.Count == 0 ? 0 : Bands.FirstOrDefault(b => value >= b.From, Bands[^1]).Add;
}

/// <summary>Deliveries (F-241).</summary>
public sealed class OrderTables
{
    public Dictionary<string, DeliveryOrder> Orders { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DeliveryPoint> Points { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<(string Goods, int Journey), GoodsRule> Durability { get; } = [];
    public Dictionary<(string Goods, int Journey), GoodsRule> Time { get; } = [];
    public List<string> Vehicles { get; } = [];
    public List<string> Fixed { get; } = [];
    /// <summary>Lowest satisfaction of the grades S, A, B, C.</summary>
    public int[] Grades { get; private set; } = [90, 80, 60, 0];
    public int PointCount { get; private set; } = 6;
    public int SpecialDays { get; private set; } = 5;

    public int GradeOf(int satisfaction) => Array.FindIndex(Grades, g => satisfaction >= g) is var i and >= 0 ? i : Grades.Length - 1;

    public static OrderTables Load(string directory)
    {
        var t = new OrderTables();
        static JsonElement Get(JsonElement v, string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var o) ? o : default;
        static double Real(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : 0;
        static bool True(JsonElement v, string name) => Get(v, name).ValueKind == JsonValueKind.True;
        static IReadOnlyList<JsonElement> Items(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Array } a ? [.. a.EnumerateArray()] : [];
        static int Journey(JsonElement v) => ProgressionTables.Text(v, "JourneyType").Split("::")[^1] switch { "LongJourney" => 1, "ExtraLongJourney" => 2, _ => 0 };
        void Rows(string file, Action<string, JsonElement> row) => ProgressionTables.Rows(directory, "TakeOrders/" + file, row);
        Rows("DT_TakeOrdersDataTable", (id, v) =>
        {
            var at = Get(v, "DispatchLocation");
            string quest = ProgressionTables.Text(v, "QuestId");
            if (quest is "" or "None") return;
            t.Orders[id] = new DeliveryOrder(id, ProgressionTables.Text(v, "GoodsType"), quest, Real(at, "X"), Real(at, "Y"), True(v, "bIsSpecialFurniture"),
                Items(v, "SettleGradeAwardArray").ToDictionary(Journey, j =>
                {
                    var rows = Items(j, "OrdersAwardDataArray").OrderBy(a => "SABC".IndexOf(ProgressionTables.Text(a, "SettleGrade")[^1])).ToList();
                    return new OrderPay([.. rows.Select(a => (int)Real(a, "CanConsumeStamina"))], [.. rows.Select(a => ProgressionTables.Text(a, "DropID"))]);
                }));
        });
        Rows("DT_TakeOrdersPointDataTable", (id, v) =>
        {
            if (ProgressionTables.Text(v, "BelongMapID") != TaxiTables.BigWorld) return;
            var at = Get(v, "StartLocation");
            t.Points[id] = new DeliveryPoint(id, Real(at, "X"), Real(at, "Y"), (int)Real(v, "Prop"), True(v, "bIsSpecialFurniture"),
                [.. Items(v, "OrdersArray").Select(o => (ProgressionTables.Text(o, "OrderId"), (int)Real(o, "Prop"), Journey(o))).Where(o => t.Orders.ContainsKey(o.Item1))]);
        });
        Rows("DT_TakeOrdersGoodsTypeDataTable", (id, v) =>
        {
            foreach (var (list, full, into) in new[] { ("DurabilityDataArray", "DurabilityValue", t.Durability), ("DispatchTimeDataArray", "DispatchTime", t.Time) })
                foreach (var j in Items(v, list))
                    into[(id, Journey(j))] = new GoodsRule(Real(j, full), [.. Items(j, list)
                        .Select(b => (Real(Get(Get(b, "Range"), "LowerBound"), "Value"), (int)Real(b, "SatisfactionCnt"))).OrderByDescending(b => b.Item1)]);
        });
        string asset = Path.Combine(directory, "TakeOrders", "DA_TakeOrdersDataAsset.json");
        if (!File.Exists(asset)) return t;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(asset));
        var root = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement[0] : doc.RootElement;
        var p = Get(root, "Properties") is { ValueKind: JsonValueKind.Object } o ? o : root;
        t.Vehicles.AddRange(Items(p, "ValidVehicleArray").Select(x => ProgressionTables.Text(x, "VehicleName")));
        t.Fixed.AddRange(Items(p, "FixedPointIDArray").Select(x => x.GetString() ?? ""));
        t.PointCount = Items(p, "MapPointArray").Where(x => ProgressionTables.Text(x, "MapName") == TaxiTables.BigWorld).Select(x => (int)Real(x, "RefreshPointCnt")).FirstOrDefault(6);
        t.SpecialDays = Math.Max(1, (int)Real(p, "SpecialFurnitureRefreshDay"));
        t.Grades = [.. Items(p, "Satisfaction2GradeArray").Select(g => (int)Real(Get(Get(g, "Range"), "LowerBound"), "Value")).OrderDescending()];
        return t;
    }
}
