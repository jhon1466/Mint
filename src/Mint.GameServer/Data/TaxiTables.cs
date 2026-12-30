using System.Text.Json;

namespace Mint.GameServer.Data;

public sealed record TaxiPlace(string Id, double X, double Y);
/// <param name="To">Infinity when the range is open.</param>
public sealed record TaxiRange(double From, double To, int Weight);

/// <summary>Taxi (F-239): places, distances and what each part of a fare is worth in points of city stamina.</summary>
public sealed class TaxiTables
{
    public const string BigWorld = "XL_map_bigworld_test";
    public List<TaxiPlace> Places { get; } = [];
    public List<TaxiRange> GuestRanges { get; } = [];
    public List<TaxiRange> TargetRanges { get; } = [];
    /// <summary>Weight here is the stamina.</summary>
    public List<TaxiRange> Fares { get; } = [];
    public List<TaxiRange> Ratings { get; } = [];
    public List<(double From, int Stamina, int Tips)> Drivers { get; } = [];
    public Dictionary<string, int> Vehicles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> Orders { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(double Satisfaction, double Rating)> Curve { get; } = [];
    public double FirstRating { get; private set; } = 4;
    public int FirstCount { get; private set; } = 10;
    public double Share { get; private set; } = 0.04;
    public double Wait { get; private set; } = 3;

    public double RatingOf(double satisfaction)
    {
        for (int i = 1; i < Curve.Count; i++)
            if (satisfaction < Curve[i].Satisfaction)
            {
                var (a, b) = (Curve[i - 1], Curve[i]);
                return a.Rating + (b.Rating - a.Rating) * Math.Max(0, satisfaction - a.Satisfaction) / (b.Satisfaction - a.Satisfaction);
            }
        return Curve.Count > 0 ? Curve[^1].Rating : 0;
    }

    public static TaxiTables Load(string directory)
    {
        var t = new TaxiTables();
        static JsonElement Get(JsonElement v, string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var o) ? o : default;
        static double Real(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : 0;
        static TaxiRange Range(JsonElement range, int weight)
        {
            JsonElement low = Get(range, "LowerBound"), high = Get(range, "UpperBound");
            static bool Open(JsonElement b) => ProgressionTables.Text(b, "Type").EndsWith("::Open", StringComparison.Ordinal);
            return new TaxiRange(Open(low) ? double.NegativeInfinity : Real(low, "Value"), Open(high) ? double.PositiveInfinity : Real(high, "Value"), weight);
        }
        void Rows(string file, Action<string, JsonElement> row) => ProgressionTables.Rows(directory, "Taxi/" + file, row);
        Rows("DT_TaxiGameplayTargetLocationDataTable", (id, v) =>
        {
            var info = Get(v, "TrackInfo");
            var at = Get(info, "TrackLocation");
            if (ProgressionTables.Text(info, "TrackMapName") == BigWorld) t.Places.Add(new TaxiPlace(id, Real(at, "X"), Real(at, "Y")));
        });
        Rows("DT_TaxiGameplayGuestPointRandomRange", (_, v) => t.GuestRanges.Add(Range(Get(v, "RadiusRange"), (int)Real(v, "Prop"))));
        Rows("DT_TaxiGameplayGuestTargetPointRandomRange", (_, v) => t.TargetRanges.Add(Range(Get(v, "RadiusRange"), (int)Real(v, "Prop"))));
        Rows("DT_TaxiGameplayBaseFareDataTable", (_, v) => t.Fares.Add(Range(Get(v, "Range"), (int)Real(v, "ConsumeStamina"))));
        Rows("DT_TaxiGameplayRatingDataTable", (_, v) => t.Ratings.Add(Range(Get(v, "RatingRange"), (int)Real(v, "ConsumeStamina"))));
        Rows("DT_TaxiGameplayDriverDataTable", (_, v) => t.Drivers.Add((Range(Get(v, "DriverRatingRange"), 0).From, (int)Real(v, "FixedStaminaValue"), (int)Real(v, "ExtendTips"))));
        Rows("DT_TaxiGameplayVehicleDataTable", (id, v) => t.Vehicles[id] = (int)Real(v, "ExConsumeStamina"));
        Rows("DT_TaxiGameplayDataTable", (id, v) => t.Orders[id] = (int)Real(v, "ConsumeStamina"));
        Rows("CV_TaxiOrderRating", (_, v) =>
        {
            if (Get(v, "Keys") is { ValueKind: JsonValueKind.Array } keys) t.Curve.AddRange(keys.EnumerateArray().Select(k => (Real(k, "Time"), Real(k, "Value"))));
        });
        string asset = Path.Combine(directory, "Taxi", "DA_TaxiGameplayDataAsset.json");
        if (File.Exists(asset))
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(asset));
            var root = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement[0] : doc.RootElement;
            var p = Get(root, "Properties") is { ValueKind: JsonValueKind.Object } o ? o : root;
            t.FirstRating = Real(p, "InitRating");
            t.FirstCount = (int)Real(p, "InitFinishedCnt");
            t.Share = Real(p, "CalcArg");
            t.Wait = Real(p, "TaxiTakeOrderProtectedTime");
        }
        return t;
    }
}
