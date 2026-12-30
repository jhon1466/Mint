using System.Text.Json;

namespace Mint.GameServer.Data;

public sealed record LotteryGift(string Drop, int Rolls);
public sealed record LotteryChase(string Id, string Spawn, string Active, string Drop, int Rolls, int Dice);
/// <param name="Class">EMonopolyBoardCellType.</param>
public sealed record LotteryPrize(string Type, int Class, string Drop);
/// <summary>A dice board ("Lottery_Xun"). Summary of the client's DA_LotteryModule assets.</summary>
public sealed record LotteryModule(string Id, string Pool, bool Activity, string MainCost, string SuperCost, int Guarantee, int Upgrade,
    string GuaranteeDrop, string ExtraDrop, string Start, IReadOnlyList<string> Choice, IReadOnlyList<LotteryGift> Gifts,
    IReadOnlyList<LotteryChase> Chases, IReadOnlyList<LotteryPrize> Cells);
/// <param name="Prizes">Prize type of each board: with the normal map and with the one that comes after many rolls without an S.</param>
public sealed record LotteryCell(string Next, string? Skip, string Zone, IReadOnlyDictionary<string, (string Base, string? Super)> Prizes);
/// <summary>A Fork lottery. <paramref name="Extra"/> is what each Fork brings besides itself, by its quality.</summary>
public sealed record ForkPool(string Id, string LimitCurrency, string Currency, int Price, int Count, string Drop, IReadOnlyList<string> Up, int UpGuarantee,
    IReadOnlyDictionary<string, IReadOnlyList<ItemCost>> Extra);

/// <summary>Tables of the dice boards and of the Fork lotteries (F-207).</summary>
public sealed class LotteryTables
{
    /// <summary>The order is the one of DA_LotteryManager, which the client also uses.</summary>
    public List<LotteryModule> Modules { get; } = [];
    public Dictionary<string, LotteryCell> Cells { get; } = [];
    public Dictionary<string, ForkPool> Forks { get; } = new(StringComparer.OrdinalIgnoreCase);

    public LotteryModule? Module(string id) => Modules.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static LotteryTables Load(string directory)
    {
        var t = new LotteryTables();
        string modules = Path.Combine(directory, "Mint", "LotteryModules.json");
        if (File.Exists(modules)) t.Modules.AddRange(JsonSerializer.Deserialize<List<LotteryModule>>(File.ReadAllText(modules)) ?? []);
        ProgressionTables.Rows(directory, "Monopoly/DT_MonopolyCellDataTable", (id, v) =>
        {
            var prizes = new Dictionary<string, (string, string?)>(StringComparer.OrdinalIgnoreCase);
            foreach (var board in v.GetProperty("PoolDropDatas").EnumerateArray())
            {
                string? normal = null, super = null;
                foreach (var map in board.GetProperty("Value").GetProperty("MapDropDatas").EnumerateArray())
                    if (ProgressionTables.Text(map, "Key").EndsWith("_Super_Map", StringComparison.Ordinal)) super = ProgressionTables.Text(map, "Value");
                    else normal = ProgressionTables.Text(map, "Value");
                if (normal is not null) prizes[ProgressionTables.Text(board, "Key")] = (normal, super);
            }
            string skip = ProgressionTables.Text(v, "SkipCellId");
            t.Cells[id] = new LotteryCell(ProgressionTables.Text(v, "ChildCellId"), skip is "" or "None" ? null : skip, ProgressionTables.Text(v, "SideZone"), prizes);
        });
        ProgressionTables.Rows(directory, "Fork/DT_ForkLotteryPoolData", (id, v) =>
        {
            var extra = new Dictionary<string, IReadOnlyList<ItemCost>>();
            foreach (var quality in v.GetProperty("ExtraRewards").EnumerateArray())
                extra[ProgressionTables.Text(quality, "Key").Split("QUALITY_")[^1]] = [.. quality.GetProperty("Value").GetProperty("ItemList").EnumerateArray()
                    .Select(i => new ItemCost(ProgressionTables.Text(i, "ItemID"), ProgressionTables.Number(i, "Amount")))];
            t.Forks[id] = new ForkPool(id, ProgressionTables.Text(v, "LimitCurrencyID"), ProgressionTables.Text(v, "CurrencyID"),
                (int)ProgressionTables.Number(v, "CurrencyCnt"), (int)ProgressionTables.Number(v, "OnceLotteryCnt"), ProgressionTables.Text(v, "BaseDropID"),
                [.. v.GetProperty("UpList").EnumerateArray().Select(u => u.GetString()!)], (int)ProgressionTables.Number(v, "UpGuaranteeCnt"), extra);
        });
        return t;
    }
}
