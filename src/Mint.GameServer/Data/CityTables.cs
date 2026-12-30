using System.Text.Json;

namespace Mint.GameServer.Data;

/// <param name="Interval">Seconds for one point; 0 when it is refilled every week.</param>
/// <param name="BackRate">Part of what is left at the end of the week that goes to the reserve.</param>
/// <param name="Exchange">What each point spent gives.</param>
public sealed record StaminaRule(string Name, int Max, int Interval, int BackMax, int BackInterval, double BackRate, bool Weekly, int CapitalPoints, int MaxCapital,
    string CapitalItem, string Potion, IReadOnlyList<(int Times, int Price)> Prices, IReadOnlyList<(string Item, long Amount)> Exchange);
/// <param name="ResetSeconds">Time until it can appear again.</param>
public sealed record CityEvent(string Id, string Area, string DropId, int ResetSeconds);

/// <summary>City stamina and street events (F-238).</summary>
public sealed class CityTables
{
    public Dictionary<string, StaminaRule> Stamina { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CityEvent> Events { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static CityTables Load(string directory)
    {
        var t = new CityTables();
        static JsonElement Get(JsonElement v, string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var o) ? o : default;
        static int Number(JsonElement v, string name) => (int)ProgressionTables.Number(v, name);
        static IEnumerable<JsonElement> Items(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];
        static string Text(JsonElement v, string name) => ProgressionTables.Text(v, name);
        ProgressionTables.Rows(directory, "StaminaSystem/DT_CommonStaminaData", (id, v) =>
        {
            var main = Get(v, "RecoveryData");
            var back = Get(v, "BakRecoveryData");
            t.Stamina[id] = new StaminaRule(id, Number(main, "MaxValue"), Number(main, "RecoveryInterval"), Number(back, "MaxValue"), Number(back, "RecoveryInterval"),
                Get(v, "WeeklyBakStaminaTransferRate") is { ValueKind: JsonValueKind.Number } rate ? rate.GetDouble() : 0, Get(v, "bIsWeeklyRecovery").ValueKind == JsonValueKind.True,
                Number(v, "CapitalRecoveryValue"), Number(v, "MaxCaptitalRecoveryTimes"), Text(v, "CaptitalItemID"), Text(v, "PotionItemID"),
                [.. Items(v, "CapitalPriceDatas").Select(p => (Number(p, "Times"), Number(p, "Price")))],
                [.. Items(v, "ExchangeItems").Select(p => (Text(p, "ItemID"), (long)Number(p, "Amount")))]);
        });
        ProgressionTables.Rows(directory, "CityEvent/DT_CityEventLibrary", (id, v) =>
        {
            var info = Get(v, "EventData");
            string reset = Text(Get(info, "ResetConditionEntrie"), "ObjectName");
            t.Events[id] = new CityEvent(id, Text(v, "EventBelongsAreaID"), Text(info, "FinishReward"),
                int.TryParse(string.Concat(reset.Where(char.IsAsciiDigit)), out int seconds) ? seconds : 500);
        });
        return t;
    }
}
