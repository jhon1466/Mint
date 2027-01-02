using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mint.GameServer.Data;

public sealed record TeleportPointConfig(
    string Id,
    string BelongsLevel,
    string AreaId,
    double ReliveX,
    double ReliveY,
    double ReliveZ,
    double CameraYaw,
    bool DefaultActive,
    string UnlockFogId = "",
    string RewardId = "",
    TransferPoint? Arrival = null)
{
    public string ToSpawnTransform()
    {
        double yaw = CameraYaw - 180.0;
        if (yaw < -180.0) yaw += 360.0;
        return string.Format(CultureInfo.InvariantCulture,
            "{0:F6},{1:F6},{2:F6}|0.000000,{3:F6},0.000000|1.000000,1.000000,1.000000",
            ReliveX, ReliveY, ReliveZ, yaw);
    }
}

public sealed record CharacterConfig(
    string CharacterId,
    string Description,
    string BlueprintPath);

/// <summary>Where a character's gameplay abilities live under /Game/Blueprints/Abilities/Player (asset names of the installed game).</summary>
/// <param name="Granted">All the abilities of its sheet in its order, as "package|key" (255: no key).</param>
public sealed record CharacterAbilityAssets(string Folder, string Prefix, IReadOnlyList<string> Abilities, IReadOnlyList<string>? Granted = null);

public sealed record CharacterSkillConfig(
    string SkillId,
    string SkillTag);

public sealed record RoleLevelConfig(
    int Level,
    int UpgradeExp,
    int UpgradeLevelLimit,
    int UpgradeWorldLevel,
    string AwardDropId,
    string TrialQuest = "");

/// <summary>Base attributes shown by the client: pack base + level row + breakthrough row (F-153).</summary>
/// <param name="Hp">Final value; without weapon and modules it is also the base.</param>
public sealed record CharacterStats(float Hp, float Atk, float Def, float ChargeMax)
{
    public float BaseHp { get; init; } = Hp;
    public float BaseAtk { get; init; } = Atk;
    public float BaseDef { get; init; } = Def;
    /// <summary>What weapon and modules add, by attribute (see <see cref="Systems.AttributeSystem"/>).</summary>
    public IReadOnlyDictionary<string, float> Added { get; init; } = new Dictionary<string, float>();
}

public sealed record UnlockRequirement(string Type, int Value, string Id);

/// <summary>FunctionUnlockDataTable row: all requirements, or any of them.</summary>
public sealed record FunctionUnlockRule(string Id, bool Any, IReadOnlyList<UnlockRequirement> Requires);

public sealed record DropGroupRow(string SequenceId, int MinLevel, int MaxLevel, bool ByWorldLevel, double Weight, int Multiplier);

public sealed record DropSequenceRow(string ItemId, int MinNum, int MaxNum, int Weight);

public sealed record ActivityDataLayerConfig(
    string Id,
    string AssetPath,
    bool AutoActive,
    bool OnlyInHybridMode);

public sealed record LocalDataLayerConfig(
    string Id,
    string BeginQuest,
    string EndQuest,
    string AssetPath,
    bool OnlyLoad);

/// <summary>
/// Loads real UE5 DataTable JSON exports from <c>Data/Configs</c> (matching the game client's cooked tables).
/// </summary>
public sealed class GameDataManager
{
    public string ConfigDirectory { get; }
    public int TotalJsonTables { get; }
    public IReadOnlyDictionary<string, TeleportPointConfig> TeleportPoints { get; }
    public IReadOnlyDictionary<string, CharacterConfig> Characters { get; }
    public IReadOnlyDictionary<int, RoleLevelConfig> RoleLevels { get; }
    public IReadOnlyDictionary<string, ActivityDataLayerConfig> ActivityDataLayers { get; }
    public IReadOnlyDictionary<string, LocalDataLayerConfig> LocalDataLayers { get; }
    public IReadOnlyList<string> MiniMapFogBlocks { get; }
    public IReadOnlyList<string> FunctionUnlockIds { get; }
    public IReadOnlyList<string> PrologueSubmittedQuests { get; }
    public IReadOnlyList<string> GuideIds { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<CharacterSkillConfig>> CharacterAbilities { get; }
    public IReadOnlyDictionary<string, CharacterAbilityAssets> AbilityAssets { get; }
    public IReadOnlyList<CharacterConfig> PlayableCharacters { get; }
    /// <summary>Protagonist of each ERoleSex value: [0] Female, [1] Male (DT_RoleSex).</summary>
    public IReadOnlyList<string> Protagonists { get; private init; } = [];
    /// <summary>What changes its name when the protagonist stops being [0] female or [1] male: character, outfits and abilities; and the portraits.</summary>
    public IReadOnlyList<(IReadOnlyDictionary<string, string> Names, IReadOnlyDictionary<string, string> Portraits)> SexSwaps { get; private init; } = [];
    /// <summary>Female -> male name of the protagonist's abilities (DT_RoleSexChangeDataTable).</summary>
    public IReadOnlyDictionary<string, string> MaleAbilities { get; private init; } = new Dictionary<string, string>();
    public EventTables Events { get; private init; } = new();
    public TycoonTables Tycoon { get; private init; } = new();
    public CityTables City { get; private init; } = new();
    public TaxiTables Taxi { get; private init; } = new();
    public OrderTables Orders { get; private init; } = new();
    public FishTables Fishing { get; private init; } = new();
    public ClawTables Claw { get; private init; } = new();
    public PukalandTables Pukaland { get; private init; } = new();
    public NetFishingTables NetFishing { get; private init; } = new();
    public StoreTables Store { get; private init; } = new();
    public RacingTables Racing { get; private init; } = new();
    public CloneTables Clones { get; private init; } = new();
    public VisionTables Vision { get; private init; } = new();
    public TeachTables Teach { get; private init; } = new();
    public CharacterKits Kits { get; private init; } = new();
    public StealTables Steals { get; private init; } = new();
    public GaugeTables Gauges { get; private init; } = new();
    public AbyssTables Abyss { get; private init; } = new();
    /// <summary>Playable characters whose CharGenderType is male.</summary>
    public IReadOnlySet<string> MaleCharacters { get; private init; } = new HashSet<string>();
    public EquipmentTables Equipment { get; private init; } = new();
    public CultivationTables Cultivation { get; private init; } = new();
    public CraftTables Crafts { get; private init; } = new();
    public HomeTables Homes { get; private init; } = new();
    public MapIconTables MapIcons { get; private init; } = MapIconTables.Empty;
    public IReadOnlyList<FunctionUnlockRule> FunctionUnlockRules { get; private init; } = [];
    /// <summary>Drop id -> rows, and sequence id -> rows (table row names without the trailing _index).</summary>
    public IReadOnlyDictionary<string, List<DropGroupRow>> DropGroups { get; private init; } = new Dictionary<string, List<DropGroupRow>>();
    public IReadOnlyDictionary<string, List<DropSequenceRow>> DropSequences { get; private init; } = new Dictionary<string, List<DropSequenceRow>>();
    IReadOnlyDictionary<string, CharacterStats> StatRows { get; init; } = new Dictionary<string, CharacterStats>();

    /// <summary>Base attributes of a character, or null if the game data has no row for it.</summary>
    public CharacterStats? GetCharacterStats(string characterId, int level, int breakthrough)
    {
        if (!AbilityAssets.TryGetValue(characterId, out var assets)) return null;
        // Ability_019_Mint -> Mint. The male protagonist has no rows of his own: he uses the female ones (F-153).
        string name = assets.Folder.Split('_')[2];
        if (name == "Male") name = "Female";
        if (!StatRows.TryGetValue($"{name}_base", out var b) || !StatRows.TryGetValue($"{name}_lv_{level}", out var l)) return null;
        var s = breakthrough > 0 ? StatRows.GetValueOrDefault($"{name}_stage_{breakthrough}") : null;
        return new CharacterStats(b.Hp + l.Hp + (s?.Hp ?? 0), b.Atk + l.Atk + (s?.Atk ?? 0), b.Def + l.Def + (s?.Def ?? 0), b.ChargeMax);
    }
    public IReadOnlyList<TeleportPointConfig> BigWorldTeleports { get; }
    public ProgressionTables Progression { get; private init; } = new();
    public WorldTables World { get; private init; } = new();
    public LotteryTables Lottery { get; private init; } = new();
    public LikeabilityTables Likeability { get; private init; } = new();
    /// <summary>Start points and void of each map.</summary>
    public Dictionary<string, MapStarts> StartPoints { get; private init; } = [];
    public Systems.AbilityTables Abilities { get; private init; } = new();
    public Systems.BalanceTables Balance { get; private init; } = new();
    public EnemySpawners Spawners { get; private init; } = new();
    /// <summary>Whether the enemy that fell can be one of those.</summary>
    public string? LootOf(FallenEnemy enemy) => Spawners.LootOf(enemy, Balance.HealthsOf);
    public bool CanBe(FallenEnemy enemy, IReadOnlyList<string> wanted) => Spawners.CanBe(enemy, wanted, Balance.HealthsOf);
    /// <summary>Weapon blueprint of each character (/Game/Blueprints/Weapon/Player). 1020 has none in the game files.</summary>
    public IReadOnlyDictionary<string, string> Weapons { get; private init; } = new Dictionary<string, string>();
    /// <summary>World level that belongs to an account level (DT_RoleLevel), without trials nor changes: AppraisalSystem has that of an account.</summary>
    public int WorldLevel(int roleLevel) => RoleLevels.GetValueOrDefault(roleLevel)?.UpgradeWorldLevel ?? 0;

    GameDataManager(
        string configDirectory,
        int totalJsonTables,
        Dictionary<string, TeleportPointConfig> teleportPoints,
        Dictionary<string, CharacterConfig> characters,
        Dictionary<int, RoleLevelConfig> roleLevels,
        Dictionary<string, ActivityDataLayerConfig> activityDataLayers,
        Dictionary<string, LocalDataLayerConfig> localDataLayers,
        List<string> miniMapFogBlocks,
        List<string> functionUnlockIds,
        List<string> prologueSubmittedQuests,
        List<string> guideIds,
        Dictionary<string, IReadOnlyList<CharacterSkillConfig>> characterAbilities,
        Dictionary<string, CharacterAbilityAssets> abilityAssets)
    {
        ConfigDirectory = configDirectory;
        TotalJsonTables = totalJsonTables;
        TeleportPoints = teleportPoints;
        Characters = characters;
        RoleLevels = roleLevels;
        ActivityDataLayers = activityDataLayers;
        LocalDataLayers = localDataLayers;
        MiniMapFogBlocks = miniMapFogBlocks;
        FunctionUnlockIds = functionUnlockIds;
        PrologueSubmittedQuests = prologueSubmittedQuests;
        GuideIds = guideIds;
        CharacterAbilities = characterAbilities;
        AbilityAssets = abilityAssets;
        PlayableCharacters = characters.Values
            .Where(c => c.CharacterId.All(char.IsDigit) &&
                c.BlueprintPath.StartsWith("/Game/Blueprints/Character/Player/", StringComparison.OrdinalIgnoreCase) &&
                // 1091 is an unfinished placeholder (empty abilities, no ability config) whose icon and name collide with other rows.
                characterAbilities.TryGetValue(c.CharacterId, out var skills) && skills.Count > 0 &&
                abilityAssets.TryGetValue(c.CharacterId, out var assets) && assets.Abilities.Count > 0)
            .OrderBy(c => c.CharacterId == "1075" ? 0 : c.CharacterId == "1019" ? 1 : c.CharacterId == "1004" ? 2 : c.CharacterId == "1010" ? 3 : 4)
            .ThenBy(c => int.Parse(c.CharacterId, CultureInfo.InvariantCulture))
            .ToList();
        BigWorldTeleports = teleportPoints.Values
            .Where(t => string.Equals(t.BelongsLevel, "XL_map_bigworld_test", StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Id, StringComparer.Ordinal)
            .ToList();
    }

    public static GameDataManager Load(Action<string>? log = null, string? explicitConfigDirectory = null)
    {
        string configDir = ResolveConfigDirectory(explicitConfigDirectory);
        int totalTables = Directory.Exists(configDir)
            ? Directory.EnumerateFiles(configDir, "*.json", SearchOption.AllDirectories).Count()
            : 0;

        var teleports = LoadTeleportPoints(Path.Combine(configDir, "DT_TeleportPoint.json"));
        var characters = LoadCharacters(Path.Combine(configDir, "Monster", "DT_SupportCharacterDataTable.json"));
        var protagonists = LoadProtagonists(Path.Combine(configDir, "DT_RoleSex.json"));
        var abilityAssets = JsonSerializer.Deserialize<Dictionary<string, CharacterAbilityAssets>>(
            File.ReadAllText(Path.Combine(configDir, "Mint", "CharacterAbilityAssets.json"))) ?? [];
        // The support table has no row for the male protagonist: his class is in DT_Character.
        foreach (string id in protagonists.Where(id => !characters.ContainsKey(id)))
            if (LoadActorClass(Path.Combine(configDir, "Character", "DT_Character.json"), id) is { Length: > 0 } blueprint)
                characters[id] = new CharacterConfig(id, "", blueprint);
        var roleLevels = LoadRoleLevels(Path.Combine(configDir, "DT_RoleLevel.json"));
        var activityLayers = LoadActivityDataLayers(Path.Combine(configDir, "ActivityLocalDataLayerDataTable.json"));
        var localLayers = LoadLocalDataLayers(Path.Combine(configDir, "LocalPlayerDataLayerTable.json"));
        var fogBlocks = LoadRowKeys(Path.Combine(configDir, "MiniMap", "DT_MiniMapFogBlock.json"));
        var (functionIds, requiredQuests) = LoadFunctionUnlockTable(Path.Combine(configDir, "FunctionUnlockDataTable.json"));
        var prologueQuests = requiredQuests.Count > 0 ? requiredQuests : LoadPrologueQuests(configDir);
        var guideIds = LoadForceGuideIds(Path.Combine(configDir, "Guide", "DT_GuideDataTable.json"));
        var characterAbilities = LoadCharacterAbilities(Path.Combine(configDir, "Character", "DT_CharacterAbilityConfig.json"));
        // SupportCharacterDataTable is not the whole roster: several playable characters only have a DT_Character row.
        // Add only those with a player blueprint, ability configuration and installed ability assets.
        string characterTable = Path.Combine(configDir, "Character", "DT_Character.json");
        foreach (string id in characterAbilities.Keys.Where(id => id.All(char.IsDigit) && abilityAssets.ContainsKey(id)))
            if (!characters.ContainsKey(id) && LoadActorClass(characterTable, id) is { Length: > 0 } blueprint &&
                blueprint.StartsWith("/Game/Blueprints/Character/Player/", StringComparison.OrdinalIgnoreCase))
                characters[id] = new CharacterConfig(id, "", blueprint);

        var manager = new GameDataManager(configDir, totalTables, teleports, characters, roleLevels, activityLayers, localLayers, fogBlocks, functionIds, prologueQuests, guideIds, characterAbilities, abilityAssets)
        {
            FunctionUnlockRules = LoadFunctionUnlockRules(Path.Combine(configDir, "FunctionUnlockDataTable.json")),
            Progression = ProgressionTables.Load(configDir),
            World = WorldTables.Load(configDir),
            Events = EventTables.Load(configDir),
            Tycoon = TycoonTables.Load(configDir),
            City = CityTables.Load(configDir),
            Taxi = TaxiTables.Load(configDir),
            Orders = OrderTables.Load(configDir),
            Fishing = FishTables.Load(configDir),
            Claw = ClawTables.Load(configDir),
            Pukaland = PukalandTables.Load(configDir),
            NetFishing = NetFishingTables.Load(configDir),
            Store = StoreTables.Load(configDir),
            Racing = RacingTables.Load(configDir),
            Clones = CloneTables.Load(configDir),
            Vision = VisionTables.Load(configDir),
            Teach = TeachTables.Load(configDir),
            Kits = CharacterKits.Load(configDir),
            Steals = StealTables.Load(configDir),
            Gauges = GaugeTables.Load(configDir),
            Abyss = AbyssTables.Load(configDir),
            MaleCharacters = LoadMaleCharacters(configDir),
            Equipment = EquipmentTables.Load(configDir),
            Cultivation = CultivationTables.Load(configDir),
            Crafts = CraftTables.Load(configDir),
            Homes = HomeTables.Load(configDir),
            MapIcons = MapIconTables.Load(configDir),
            Lottery = LotteryTables.Load(configDir),
            Likeability = LikeabilityTables.Load(configDir),
            StartPoints = MapStarts.Load(configDir),
            Abilities = Systems.AbilityTables.Load(configDir),
            Balance = Systems.BalanceTables.Load(configDir),
            Spawners = EnemySpawners.Load(configDir),
            Weapons = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(configDir, "Mint", "CharacterWeapons.json"))) ?? [],
            Protagonists = protagonists,
            SexSwaps = LoadSexSwaps(Path.Combine(configDir, "DT_RoleSexChangeDataTable.json"), protagonists),
            MaleAbilities = LoadMaleAbilities(Path.Combine(configDir, "DT_RoleSexChangeDataTable.json")),
            StatRows = LoadStatRows(Path.Combine(configDir, "PackData")),
            DropGroups = LoadDropGroups(Path.Combine(configDir, "Drop", "Client")),
            DropSequences = LoadDropSequences(Path.Combine(configDir, "Drop", "DropSequenceDataTable.json")),
        };
        manager.Vision.RegisterClones(manager.Clones);
        log?.Invoke($"game configs loaded from {configDir} ({totalTables} JSON tables: {teleports.Count} teleports, {manager.PlayableCharacters.Count} playable chars, {roleLevels.Count} role levels, {fogBlocks.Count} fog blocks, {functionIds.Count} functions, {prologueQuests.Count} unlock quests, {guideIds.Count} guides, {activityLayers.Count + localLayers.Count} data layers)");
        return manager;
    }

    public static string ResolveConfigDirectory(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && Directory.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "Data", "Configs"),
            Path.Combine(Environment.CurrentDirectory, "Data", "Configs"),
            Path.Combine(Environment.CurrentDirectory, "src", "Mint.GameServer", "Data", "Configs"),
        ];
        foreach (string c in candidates)
            if (Directory.Exists(c)) return Path.GetFullPath(c);

        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string repoCandidate = Path.Combine(dir.FullName, "src", "Mint.GameServer", "Data", "Configs");
            if (Directory.Exists(repoCandidate)) return repoCandidate;
        }
        return Path.Combine(AppContext.BaseDirectory, "Data", "Configs");
    }

    static bool TryReadRows(string path, out JsonDocument? doc, out JsonElement rows)
    {
        doc = null;
        rows = default;
        if (!File.Exists(path)) return false;
        doc = JsonDocument.Parse(File.ReadAllBytes(path));
        JsonElement root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            root = root[0];
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Rows", out rows) && rows.ValueKind == JsonValueKind.Object)
            return true;
        doc.Dispose();
        doc = null;
        return false;
    }

    static Dictionary<string, TeleportPointConfig> LoadTeleportPoints(string path)
    {
        var result = new Dictionary<string, TeleportPointConfig>(StringComparer.OrdinalIgnoreCase);
        if (!TryReadRows(path, out var doc, out var rows)) return result;
        using (doc)
        {
            foreach (var prop in rows.EnumerateObject())
            {
                var v = prop.Value;
                string level = GetString(v, "BelongsLevel");
                string area = GetString(v, "AreaId");
                bool defaultActive = GetBool(v, "bDefaultActived");
                double yaw = v.TryGetProperty("CameraRotation", out var cam) ? GetDouble(cam, "Yaw") : 135.0;
                if (v.TryGetProperty("ReliveLocation", out var loc) && loc.ValueKind == JsonValueKind.Object)
                {
                    result[prop.Name] = new TeleportPointConfig(
                        prop.Name, level, area,
                        GetDouble(loc, "X"), GetDouble(loc, "Y"), GetDouble(loc, "Z"),
                        yaw, defaultActive, NoneToEmpty(GetString(v, "UnlockFogID")), NoneToEmpty(GetString(v, "RewardId")), Arrival(v, level));
                }
            }
        }
        return result;
    }

    /// <summary>Where the travel from the map ends: the place of its own if it has one, or the point itself. Null if nobody can travel there.</summary>
    static TransferPoint? Arrival(JsonElement v, string level)
    {
        if (!GetBool(v, "bCanTeleport") || !v.TryGetProperty(GetBool(v, "bOverrideTeleportTransform") ? "TeleportTransformOverride" : "Transform", out var at) ||
            !at.TryGetProperty("Translation", out var p) || !at.TryGetProperty("Rotation", out var q)) return null;
        var camera = v.TryGetProperty("CameraRotation", out var c) ? (GetDouble(c, "Pitch"), GetDouble(c, "Yaw"), GetDouble(c, "Roll")) : (0d, 0d, 0d);
        return new TransferPoint(level, FormattableString.Invariant(
            $"{GetDouble(p, "X"):F6},{GetDouble(p, "Y"):F6},{GetDouble(p, "Z"):F6}|{WorldTables.Rotator(GetDouble(q, "X"), GetDouble(q, "Y"), GetDouble(q, "Z"), GetDouble(q, "W"))}|1.000000,1.000000,1.000000"), camera);
    }

    static Dictionary<string, CharacterConfig> LoadCharacters(string path)
    {
        var result = new Dictionary<string, CharacterConfig>(StringComparer.OrdinalIgnoreCase);
        if (!TryReadRows(path, out var doc, out var rows)) return result;
        using (doc)
        {
            foreach (var prop in rows.EnumerateObject())
            {
                var v = prop.Value;
                string desc = GetString(v, "Desc");
                string bp = v.TryGetProperty("CharacterClass", out var cls) ? GetString(cls, "AssetPathName") : "";
                if (!string.IsNullOrWhiteSpace(bp))
                    result[prop.Name] = new CharacterConfig(prop.Name, desc, bp);
            }
        }
        return result;
    }

    static HashSet<string> LoadMaleCharacters(string configDir)
    {
        var male = new HashSet<string>();
        ProgressionTables.Rows(configDir, "Character/DT_Character", (id, v) =>
        {
            if (v.TryGetProperty("ElementData", out var e) && ProgressionTables.Text(e, "CharGenderType").EndsWith("::male", StringComparison.Ordinal)) male.Add(id);
        });
        return male;
    }

    static List<string> LoadProtagonists(string path)
    {
        if (!TryReadRows(path, out var doc, out var rows)) return [];
        using (doc) return [GetString(rows.GetProperty("Female"), "CharacterID"), GetString(rows.GetProperty("Male"), "CharacterID")];
    }

    static string? LoadActorClass(string path, string characterId)
    {
        if (!TryReadRows(path, out var doc, out var rows)) return null;
        using (doc)
            return rows.TryGetProperty(characterId, out var row) && row.TryGetProperty("ElementData", out var data) &&
                data.TryGetProperty("CharacterActorClass", out var actor) ? GetString(actor, "AssetPathName") : null;
    }

    static List<(IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>)> LoadSexSwaps(string path, IReadOnlyList<string> protagonists)
    {
        if (protagonists.Count != 2 || !TryReadRows(path, out var doc, out var rows)) return [];
        using (doc)
            return [.. new[] { "Female", "Male" }.Select((row, i) =>
            {
                Dictionary<string, string> Read(params string[] maps)
                {
                    var found = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (string map in maps)
                        if (rows.GetProperty(row).TryGetProperty(map, out var pairs))
                            foreach (var pair in pairs.EnumerateArray()) found[GetString(pair, "Key")] = GetString(pair, "Value");
                    return found;
                }
                var names = Read("AppearanceMap", "AbilityMap", "PassiveAbilityMap");
                names[protagonists[i]] = protagonists[1 - i];
                return ((IReadOnlyDictionary<string, string>)names, (IReadOnlyDictionary<string, string>)Read("AvatarMap"));
            })];
    }

    static Dictionary<string, string> LoadMaleAbilities(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!TryReadRows(path, out var doc, out var rows)) return result;
        using (doc)
            foreach (string map in new[] { "AbilityMap", "PassiveAbilityMap" })
                if (rows.GetProperty("Female").TryGetProperty(map, out var pairs))
                    foreach (var pair in pairs.EnumerateArray()) result[GetString(pair, "Key")] = GetString(pair, "Value");
        return result;
    }

    static Dictionary<int, RoleLevelConfig> LoadRoleLevels(string path)
    {
        var result = new Dictionary<int, RoleLevelConfig>();
        if (!TryReadRows(path, out var doc, out var rows)) return result;
        using (doc)
        {
            foreach (var prop in rows.EnumerateObject())
            {
                if (!int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lvl))
                    continue;
                var v = prop.Value;
                result[lvl] = new RoleLevelConfig(
                    lvl,
                    GetInt(v, "UpgradeExp"),
                    GetInt(v, "UpgradeLevelLimit"),
                    GetInt(v, "UpgradeWorldLevel"),
                    GetString(v, "AwardDropID"),
                    GetString(v, "BrokenQuestID") is var trial && trial != "None" ? trial : "");
            }
        }
        return result;
    }

    static Dictionary<string, ActivityDataLayerConfig> LoadActivityDataLayers(string path)
    {
        var result = new Dictionary<string, ActivityDataLayerConfig>(StringComparer.OrdinalIgnoreCase);
        if (!TryReadRows(path, out var doc, out var rows)) return result;
        using (doc)
        {
            foreach (var prop in rows.EnumerateObject())
            {
                var v = prop.Value;
                string asset = "";
                if (v.TryGetProperty("DataLayerAssets", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                    asset = GetString(arr[0], "AssetPathName");
                result[prop.Name] = new ActivityDataLayerConfig(
                    prop.Name, asset, GetBool(v, "AutoActive"), GetBool(v, "OnlyInHybridMode"));
            }
        }
        return result;
    }

    static Dictionary<string, LocalDataLayerConfig> LoadLocalDataLayers(string path)
    {
        var result = new Dictionary<string, LocalDataLayerConfig>(StringComparer.OrdinalIgnoreCase);
        if (!TryReadRows(path, out var doc, out var rows)) return result;
        using (doc)
        {
            foreach (var prop in rows.EnumerateObject())
            {
                var v = prop.Value;
                string asset = "";
                if (v.TryGetProperty("DataLayerAssets", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                    asset = GetString(arr[0], "AssetPathName");
                result[prop.Name] = new LocalDataLayerConfig(
                    prop.Name, GetString(v, "BeginQuest"), GetString(v, "EndQuest"), asset, GetBool(v, "bOnlyLoad"));
            }
        }
        return result;
    }

    /// <summary>Menus of systems that Mint does not have yet (J-28): open, they would be empty pages.</summary>
    static readonly IReadOnlySet<string> Closed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Bagel", "DarkRacing", "FinalTower", "FinalTowerAdventure", "JailFight", "DiyBoss", "YunNTE", "BidKing", "BidKing_Unlock", "ShinkuPromotion",
        "Volleyball", "VolleyballWeek", "actwork", "PropHunt", "EndlessTrial", "LogisticsCenter", "TycoonIncentivePayment",
    };

    static (List<string> FunctionIds, List<string> RequiredQuests) LoadFunctionUnlockTable(string path)
    {
        var functionIds = new List<string>();
        var requiredQuests = new HashSet<string>(StringComparer.Ordinal);
        if (!TryReadRows(path, out var doc, out var rows))
            return (functionIds, []);
        using (doc)
        {
            foreach (var prop in rows.EnumerateObject())
            {
                if (Closed.Contains(prop.Name)) continue;
                functionIds.Add(prop.Name);
                if (prop.Value.TryGetProperty("Requires", out var reqs) && reqs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var req in reqs.EnumerateArray())
                    {
                        string activeType = GetString(req, "ActiveType");
                        string id = GetString(req, "ID");
                        if (activeType.Contains("SpecifiedQuest", StringComparison.Ordinal) &&
                            !string.IsNullOrWhiteSpace(id) && !string.Equals(id, "None", StringComparison.Ordinal))
                        {
                            requiredQuests.Add(id);
                        }
                    }
                }
            }
        }
        return (functionIds, requiredQuests.OrderBy(s => s, StringComparer.Ordinal).ToList());
    }

    static List<string> LoadPrologueQuests(string configDir)
    {
        string[] files =
        [
            "LocalPlayerDataLayerTable.json",
            "DT_TeleportPoint.json",
            "QuestSpawnPointOverrideTable.json",
            "DT_QuestChapter.json",
            "DT_QuestDisplayMapNameDetail.json",
        ];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (string fn in files)
        {
            string p = Path.Combine(configDir, fn);
            if (!File.Exists(p)) continue;
            string txt = File.ReadAllText(p);
            foreach (Match m in Regex.Matches(txt, @"\bq(?:1000|1001|1100|1101)\d{2,4}\b"))
                ids.Add(m.Value);
        }
        return ids.OrderBy(s => s, StringComparer.Ordinal).Take(48).ToList();
    }

    static List<string> LoadShieldFunctionIds(string path)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (!TryReadRows(path, out var doc, out var rows)) return [];
        using (doc)
        {
            foreach (var prop in rows.EnumerateObject())
            {
                if (!prop.Value.TryGetProperty("ShieldDatas", out var arr) || arr.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var item in arr.EnumerateArray())
                {
                    string sid = GetString(item, "ShieldID");
                    if (!string.IsNullOrWhiteSpace(sid) && !string.Equals(sid, "None", StringComparison.Ordinal))
                        ids.Add(sid);
                }
            }
        }
        return ids.OrderBy(s => s, StringComparer.Ordinal).ToList();
    }

    static List<string> LoadForceGuideIds(string path)
    {
        var result = new List<string>();
        if (!TryReadRows(path, out var doc, out var rows)) return result;
        using (doc)
        {
            foreach (var prop in rows.EnumerateObject())
            {
                if (prop.Name.StartsWith("//", StringComparison.Ordinal))
                    continue;
                if (GetBool(prop.Value, "bForceGuide"))
                    result.Add(prop.Name);
            }
        }
        return result;
    }

    static Dictionary<string, IReadOnlyList<CharacterSkillConfig>> LoadCharacterAbilities(string path)
    {
        var result = new Dictionary<string, IReadOnlyList<CharacterSkillConfig>>(StringComparer.OrdinalIgnoreCase);
        if (!TryReadRows(path, out var doc, out var rows)) return result;
        using (doc)
        {
            foreach (var prop in rows.EnumerateObject())
            {
                if (!prop.Value.TryGetProperty("CharacterAbilityList", out var arr) || arr.ValueKind != JsonValueKind.Array)
                    continue;
                var list = new List<CharacterSkillConfig>();
                foreach (var entry in arr.EnumerateArray())
                {
                    string key = GetString(entry, "Key");
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    int idx = entry.TryGetProperty("Value", out var val) ? GetInt(val, "AbilityIndex") : 0;
                    string tag = idx switch
                    {
                        1 => "Ability.Melee",
                        2 => "Ability.Skill",
                        3 => "Ability.UltraSkill",
                        4 => "Ability.QTE",
                        _ => key.Contains("Ultra", StringComparison.OrdinalIgnoreCase) ? "Ability.UltraSkill"
                            : key.Contains("QTE", StringComparison.OrdinalIgnoreCase) ? "Ability.QTE"
                            : key.Contains("Skill", StringComparison.OrdinalIgnoreCase) ? "Ability.Skill"
                            : "Ability.Melee",
                    };
                    list.Add(new CharacterSkillConfig(key, tag));
                }
                if (list.Count > 0)
                    result[prop.Name] = list;
            }
        }
        return result;
    }

    static List<FunctionUnlockRule> LoadFunctionUnlockRules(string path)
    {
        var result = new List<FunctionUnlockRule>();
        if (!TryReadRows(path, out var doc, out var rows)) return result;
        using (doc)
        {
            foreach (var prop in rows.EnumerateObject().Where(p => !Closed.Contains(p.Name)))
            {
                var requires = prop.Value.TryGetProperty("Requires", out var reqs) && reqs.ValueKind == JsonValueKind.Array
                    ? reqs.EnumerateArray().Select(r => new UnlockRequirement(
                        GetString(r, "ActiveType").Split("::")[^1], GetInt(r, "MaxValue"), GetString(r, "ID"))).ToList()
                    : [];
                result.Add(new FunctionUnlockRule(prop.Name, GetString(prop.Value, "ConditionType").EndsWith("::Or", StringComparison.Ordinal), requires));
            }
        }
        return result;
    }

    static Dictionary<string, CharacterStats> LoadStatRows(string packDirectory)
    {
        var result = new Dictionary<string, CharacterStats>(StringComparer.OrdinalIgnoreCase);
        if (TryReadRows(Path.Combine(packDirectory, "DT_PlayerPackData.json"), out var doc, out var rows))
            using (doc)
                foreach (var prop in rows.EnumerateObject())
                    result[prop.Name] = new CharacterStats((float)GetDouble(prop.Value, "HPMaxBase"), (float)GetDouble(prop.Value, "AtkBase"),
                        (float)GetDouble(prop.Value, "DefBase"), (float)GetDouble(prop.Value, "ChargeMax"));
        if (TryReadRows(Path.Combine(packDirectory, "ModifyData", "DT_PlayerModifyPackData.json"), out doc, out rows))
            using (doc)
                foreach (var prop in rows.EnumerateObject())
                {
                    double Value(string name) => prop.Value.GetProperty("ModifyData").EnumerateArray()
                        .Where(m => GetString(m, "PropName") == name).Sum(m => GetDouble(m, "PropValue"));
                    result[prop.Name] = new CharacterStats((float)Value("HPMaxBase"), (float)Value("AtkBase"), (float)Value("DefBase"), 0);
                }
        return result;
    }

    static Dictionary<string, List<DropGroupRow>> LoadDropGroups(string directory)
    {
        var result = new Dictionary<string, List<DropGroupRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in new[] { "ClientDropGroupDataTable.json", "ClientDropGroupDataTable_Quest.json", "ClientDropGroupDataTable_Monster.json" })
        {
            if (!TryReadRows(Path.Combine(directory, file), out var doc, out var rows)) continue;
            using (doc)
                foreach (var prop in rows.EnumerateObject())
                    AddRow(result, prop.Name, new DropGroupRow(GetString(prop.Value, "SequenceId"), GetInt(prop.Value, "MinLevel"),
                        GetInt(prop.Value, "MaxLevel"), GetString(prop.Value, "DropGroupLevelType").EndsWith("WORLDLEVEL", StringComparison.Ordinal),
                        GetDouble(prop.Value, "SequenceWeight"), GetInt(prop.Value, "ModifyNum")));
        }
        return result;
    }

    static Dictionary<string, List<DropSequenceRow>> LoadDropSequences(string path)
    {
        var result = new Dictionary<string, List<DropSequenceRow>>(StringComparer.OrdinalIgnoreCase);
        if (!TryReadRows(path, out var doc, out var rows)) return result;
        using (doc)
            foreach (var prop in rows.EnumerateObject())
            {
                bool range = GetString(prop.Value, "SequenceNumType").EndsWith("_RANGE", StringComparison.Ordinal);
                int num = GetInt(prop.Value, "Num");
                AddRow(result, prop.Name, new DropSequenceRow(GetString(prop.Value, "ItemID"),
                    range ? GetInt(prop.Value, "MinNum") : num, range ? GetInt(prop.Value, "MaxNum") : num, GetInt(prop.Value, "Weight")));
            }
        return result;
    }

    static void AddRow<T>(Dictionary<string, List<T>> groups, string rowName, T row)
    {
        string id = Regex.Replace(rowName, @"_\d+$", "");
        if (!groups.TryGetValue(id, out var list)) groups[id] = list = [];
        list.Add(row);
    }

    static string NoneToEmpty(string value) => value == "None" ? "" : value;

    static List<string> LoadRowKeys(string path)
    {
        var result = new List<string>();
        if (!TryReadRows(path, out var doc, out var rows)) return result;
        using (doc)
        {
            foreach (var prop in rows.EnumerateObject())
                result.Add(prop.Name);
        }
        return result;
    }

    static string GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

    static bool GetBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False && p.GetBoolean();

    static int GetInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v) ? v : 0;

    static double GetDouble(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out double v) ? v : 0.0;
}
