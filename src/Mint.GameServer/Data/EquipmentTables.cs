using System.Text.Json;
using Mint.Database;

namespace Mint.GameServer.Data;

/// <param name="Cells">Cells it takes on the board; 10 for a cartridge, which has a slot of its own.</param>
public sealed record ModuleInfo(string Id, string Quality, bool Core, string Shape, string StrengthPack, string Suit, int MaxLevel,
    int RandomCount, int Exp, IReadOnlyList<ItemCost> ExpCost, string BasePool, string RandomPool, IReadOnlyList<(int Row, int Column)> Cells);
public sealed record ModuleBoard(int[][] Cells, int OwnCells, string Effect);
public sealed record ModuleSuitStep(int Pieces, string Modify);
/// <summary>Weapon and modules of a lent character (DT_Trial*).</summary>
public sealed record TrialGear(PlayerFork? Fork, IReadOnlyList<PlayerModule> Modules)
{
    public static readonly TrialGear Empty = new(null, []);
}

/// <summary>Modules: drives, cartridges and the board of each character (F-244).</summary>
public sealed class EquipmentTables
{
    public Dictionary<string, ModuleInfo> Modules { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ModuleBoard> Boards { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Board of each character.</summary>
    public Dictionary<string, string> BoardOf { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> NeedExp { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, (IReadOnlyList<ModuleSuitStep> Steps, IReadOnlyList<string> Shapes)> Suits { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>What a suit or a board adds: attribute and value.</summary>
    public Dictionary<string, IReadOnlyList<(string Name, float Value)>> Modifies { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(string Shape, int Weight)> Lottery { get; } = [];
    /// <summary>What each level and each stage of a weapon adds, by "pack_level" and "pack_stage".</summary>
    public Dictionary<string, string> ForkPacks { get; } = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, PlayerFork> _trialForks = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, PlayerModule> _trialModules = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<(string Id, int Row, int Column)>> _trialBoards = new(StringComparer.OrdinalIgnoreCase);

    // CharacterDataAsset of the game (F-245).
    /// <summary>One more random attribute opens every these levels.</summary>
    public const int LevelsPerAttribute = 5;
    /// <summary>Part of the experience spent on a module that comes back when it feeds another one.</summary>
    public const float FedExperience = 0.8f;
    /// <summary>EquipExpToGoldRate: gold for the experience spent on a dismantled module, before <see cref="FedExperience"/>.</summary>
    public const float ExperienceToGold = 0.02f;
    /// <summary>EquipCoreDecomposeItem and EquipCubeDecomposeItem: 12 tickets for a cartridge and 8 for a piece, of its quality.</summary>
    public static ItemCost? Dismantled(ModuleInfo info) => info.Quality switch
    {
        "ITEM_QUALITY_BLUE" => new("Equipment_BlueTicket", info.Core ? 12 : 8),
        "ITEM_QUALITY_PURPLE" => new("Equipment_PurpleTicket", info.Core ? 12 : 8),
        "ITEM_QUALITY_ORANGE" => new("Equipment_OrangeTicket", info.Core ? 12 : 8),
        _ => null,
    };
    public const int LotteryShapes = 8, PurpleRoleLevel = 20, OrangeRoleLevel = 30, RecastLevel = 20;
    /// <summary>Custom lottery: tickets of the first piece of a shape, and more for each one repeated.</summary>
    public const int CustomCost = 10, CustomRepeated = 5;
    public const string RecastItem = "flashcard";
    /// <summary>Price of drawing again this many random attributes.</summary>
    public static int RecastCost(int attributes) => attributes switch { 1 => 3, 2 => 2, 3 or 4 => 1, _ => 0 };
    /// <summary>Ticket of a quality, and how many one random module costs.</summary>
    public static (string Ticket, int Amount)? Ticket(int quality) => quality switch
    {
        2 => ("Equipment_BlueTicket", 80), 3 => ("Equipment_PurpleTicket", 60), 4 => ("Equipment_OrangeTicket", 60), _ => null,
    };
    /// <summary>Cards that give back the experience over the last level, from the smallest.</summary>
    public static readonly IReadOnlyList<string> ExpCards = ["EquipmentUpMaterial_lv1", "EquipmentUpMaterial_lv2", "EquipmentUpMaterial_lv3"];

    /// <summary>Experience needed to go from one level of a module to another.</summary>
    public int Experience(ModuleInfo module, int from, int to)
    {
        int sum = 0;
        for (int level = from + 1; level <= to; level++) sum += NeedExp.GetValueOrDefault($"{module.StrengthPack}_{level}");
        return sum;
    }

    public ModuleBoard? Board(string characterId) => BoardOf.TryGetValue(characterId, out var id) ? Boards.GetValueOrDefault(id) : null;

    public TrialGear Trial(string characterId, string fork, string board, string core)
    {
        var modules = new List<PlayerModule>();
        foreach (var (id, row, column) in _trialBoards.GetValueOrDefault(board) ?? [])
            if (_trialModules.TryGetValue(id, out var piece)) modules.Add(piece with { CharacterId = characterId, Row = row, Column = column });
        if (_trialModules.TryGetValue(core, out var cartridge)) modules.Add(cartridge with { CharacterId = characterId });
        return new TrialGear(_trialForks.TryGetValue(fork, out var weapon) ? weapon with { CharacterId = characterId } : null, modules);
    }
    readonly Dictionary<string, List<(double Level, double Value)>> _curves = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Value of a base attribute at a level, or null if the game has no curve for it.</summary>
    public float? BaseValue(string attribute, ModuleInfo module, int level)
    {
        if (!_curves.TryGetValue($"{attribute}_{(module.Core ? "Core" : module.Cells.Count.ToString())}_{module.Quality}", out var keys)) return null;
        if (level <= keys[0].Level) return (float)keys[0].Value;
        for (int i = 1; i < keys.Count; i++)
            if (level <= keys[i].Level)
            {
                var (a, b) = (keys[i - 1], keys[i]);
                return (float)(a.Value + (b.Value - a.Value) * (level - a.Level) / (b.Level - a.Level));
            }
        return (float)keys[^1].Value;
    }

    /// <summary>Attributes that a cartridge can have as its main one.</summary>
    public IReadOnlyList<string> CoreAttributes(string quality) =>
        [.. _curves.Keys.Where(k => k.EndsWith("_Core_" + quality, StringComparison.OrdinalIgnoreCase)).Select(k => k[..k.IndexOf("_Core_", StringComparison.OrdinalIgnoreCase)])];

    public static EquipmentTables Load(string directory)
    {
        var t = new EquipmentTables();
        static JsonElement Get(JsonElement v, string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var o) ? o : default;
        static double Real(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : 0;
        static IReadOnlyList<JsonElement> Items(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Array } a ? [.. a.EnumerateArray()] : [];
        static string Text(JsonElement v, string name) => ProgressionTables.Text(v, name);
        static string Enum(string value) => value.Split("::")[^1];
        void Rows(string file, Action<string, JsonElement> row) => ProgressionTables.Rows(directory, file, row);

        var shapes = new Dictionary<string, List<(int, int)>>(StringComparer.OrdinalIgnoreCase);
        Rows("Equipment/DT_EquipmentShapeFeatureData", (id, v) => shapes[id] = [.. Items(v, "Shape").Select(c => ((int)Real(c, "X"), (int)Real(c, "Y")))]);
        Rows("Equipment/DT_Equipment", (id, v) =>
        {
            var e = Get(v, "ElementData");
            string shape = Enum(Text(e, "EquipmentGeometryType"));
            string[] cost = Text(e, "CostGold").Split(':');
            t.Modules[id] = new ModuleInfo(id, Enum(Text(v, "ItemQuality")), Get(e, "IsCore").ValueKind == JsonValueKind.True, shape, Text(e, "StrengthPackId"),
                Text(e, "SuitPackID"), (int)Real(e, "MaxStrengthenLevel"), (int)Real(e, "RandomAttributeMaxCount"), (int)Real(e, "EXP"),
                cost.Length == 2 && long.TryParse(cost[1], out long gold) ? [new ItemCost(cost[0].ToLowerInvariant(), gold)] : [],
                Text(e, "RandomBaseAttributeId"), Text(e, "RandomAttributeId"), shapes.TryGetValue(shape, out var cells) ? cells : []);
        });
        Rows("Equipment/DT_CharacterEquipmentSlotsData", (id, v) => t.Boards[id] = new ModuleBoard(
            [.. Items(v, "EquipmentSlots").Select(row => row.GetString()!.Split(',').Select(int.Parse).ToArray())], (int)Real(v, "OwnerGridCount"), Text(v, "ModifyPropID")));
        Rows("Character/DT_Character", (id, v) =>
        {
            string raw = v.GetRawText();
            int at = raw.IndexOf("\"EquipmentSlots_", StringComparison.Ordinal);
            if (at >= 0) t.BoardOf[id] = raw[(at + 1)..raw.IndexOf('"', at + 1)];
        });
        Rows("Equipment/DT_EquipmentStrengthData", (id, v) => t.NeedExp[id] = (int)Real(v, "NeedExp"));
        Rows("Equipment/DT_EquipmentSuitData", (id, v) => t.Suits[id] = (
            [.. Items(v, "SuitStructList").Select(s => new ModuleSuitStep((int)Real(s, "SuitCondition"), Text(s, "SuitModifyPackID")))],
            [.. Items(v, "SuitGeometryCondition").Select(s => Enum(s.GetString() ?? ""))]));
        foreach (string file in new[] { "DT_EquipmentModifyData", "DT_EquipmentModifySlotsEffect", "DT_ForkModifyData", "DT_SpecialFurnitureModifyData", "DT_PukalandTrainingModifyData" })
            Rows("PackData/ModifyData/" + file, (id, v) => t.Modifies[id] = [.. Items(v, "ModifyData").Select(m => (Text(m, "PropName"), (float)Real(m, "PropValue")))]);
        Rows("Equipment/DT_LotteryBlueData", (_, v) => t.Lottery.Add((Enum(Text(v, "GeometryType")), (int)Real(v, "Weight"))));
        Rows("Equipment/CT_EquipmentBaseAttribute", (id, v) => t._curves[id] = [.. Items(v, "Keys").Select(k => (Real(k, "Time"), Real(k, "Value")))]);
        Rows("Fork/DT_ForkUpgradeData", (id, v) => t.ForkPacks[id] = Text(v, "ModifyPack"));
        Rows("Fork/DT_ForkBreakthroughData", (id, v) => t.ForkPacks[id] = Text(v, "ModifyPackID"));
        Rows("Character/Trial/DT_TrialForkDataTable", (id, v) => t._trialForks[id] = new PlayerFork(Text(v, "ItemID"), 0,
            Level: (int)Real(v, "StrengthenLevel"), Breakthrough: (int)Real(v, "BreakthroughLevel"), Star: (int)Real(v, "StarLevel")));
        Rows("Character/Trial/DT_TrialEquipmentDataTable", (id, v) => t._trialModules[id] = new PlayerModule(Text(v, "ItemID"), 0,
            [.. Items(v, "BaseModifyData").Select(n => n.GetString() ?? "")],
            [.. Items(v, "RandomModifyData").Select(m => new ModuleAttribute(Text(m, "PropName"), (float)Real(m, "PropValue")))], (int)Real(v, "StrengthenLevel")));
        Rows("Character/Trial/DT_TrialEquipmentSlotsDataTable", (id, v) => t._trialBoards[id] = [.. Items(v, "EquipmentSlots")
            .SelectMany((row, r) => (row.GetString() ?? "").Split(',').Select((cell, c) => (Id: cell.Trim(), Row: r, Column: c)))
            .Where(c => c.Id is not ("" or "0" or "-1"))]);
        return t;
    }
}
