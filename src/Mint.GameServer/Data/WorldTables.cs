using Mint.GameServer.Systems;
using System.Text.Json;

namespace Mint.GameServer.Data;

/// <summary>A chest or oracle stone placed in the map. <paramref name="Index"/> is its bit in the Static*DataRec tables of 0x671.</summary>
/// <param name="Kind">OracleStone, Common (DT_TreasureboxConfig) or Envir (DT_EnvirTreasureBoxConfig).</param>
public sealed record Collectible(string Kind, string Id, string AreaId, int Index, string DropId, bool NeedUnlock)
{
    /// <summary>Spawner of the enemies that guard it, as the network writes it, and how many they are (F-288).</summary>
    public string Guards { get; init; } = "";
    public int GuardCount { get; init; }
    /// <summary>Actor in the level and the cell of the map that holds it.</summary>
    public string Actor { get; init; } = "";
    public string Cell { get; init; } = "";
}

/// <summary>Row of a YaHaHa table: <paramref name="Index"/> is its bit in the record <paramref name="Table"/>.</summary>
public sealed record MapFlag(string Id, string Table, int Index, int CooldownMinutes, string DropId);
public sealed record RandomPoint(string Id, string Type, double X, double Y, double ProtectDistance);
/// <param name="Hour">Hour of the weekly (Monday) or daily renewal.</param>
public sealed record RandomType(string Id, double Range, bool Dynamic, IReadOnlyList<string> Items, int Hour = 5, bool Daily = false);
/// <param name="Count">How many of them a fixed type places in each period.</param>
/// <param name="Shop">Shop that it is taken from, for the goods of a shelf.</param>
public sealed record RandomDrop(string DropId, int WeeklyLimit, int Count = 1, string Shop = "");

/// <param name="Type">Name in EObjectiveType without its prefix: TALK, KILL, CONVOY...</param>
/// <param name="Seconds">CONVOY: how long it lasts. The server finishes it.</param>
/// <param name="Map">ARRIVE: map to enter, if the objective is a whole map.</param>
public sealed record QuestObjective(string Id, int Amount, bool Optional, string Type = "", double Seconds = 0, string Map = "", string TeleportId = "")
{
    /// <summary>What has to be bought, opened or won. Empty: anything.</summary>
    public IReadOnlyList<string> Targets { get; init; } = [];
    /// <summary>ITEM_BAG: counts what is won from now on, or what is <paramref name="Used"/>, instead of what the player has.</summary>
    public (bool Added, bool Used) OnlyNew { get; init; }
    /// <summary>CompleteTeleport: where the player goes when the step ends, written in the quest itself. Its level is empty if the quest does not say it.</summary>
    public (TransferPoint Point, int LoadingType)? Arrival { get; init; }
    public bool Accepts(IReadOnlyList<string> what) => Targets.Count == 0 || what.Any(w => Targets.Contains(w, StringComparer.OrdinalIgnoreCase));
}
/// <summary>Destination of DT_TransferDataTable.</summary>
/// <param name="Camera">Where the camera looks on arrival (pitch, yaw, roll), only in the travels from the map.</param>
public sealed record TransferPoint(string Level, string Transform, (double Pitch, double Yaw, double Roll)? Camera = null);
/// <summary>Package of a map. Partitioned worlds have a WorldDataLayers actor.</summary>
public sealed record LevelInfo(string Package, bool Partitioned)
{
    public string Folder => Package[..(Package.LastIndexOf('/') + 1)];
}
/// <summary>Where the player appears when entering the world with a quest in progress.</summary>
public sealed record QuestLocation(string Map, string Transform);
/// <summary>A character lent by a quest (DT_TrialCharacterDataTable).</summary>
/// <param name="Fork">Rows of DT_Trial* with its weapon, board and cartridge.</param>
public sealed record TrialCharacter(string TrialId, string CharacterId, int Level, int Breakthrough, int Awaken, string Fork = "", string Board = "", string Core = "",
    Dictionary<string, int>? Skills = null);

/// <summary>Team lent by a quest. Every one of the story takes the player's own team out (TrialCharacterTeam_ClearAll, F-218).</summary>
public sealed record TrialTeam(string TrialId, IReadOnlyList<TrialCharacter> Characters, bool KeepsOwnTeam)
{
    public TrialCharacter? Of(string characterId) => Characters.FirstOrDefault(c => c.CharacterId == characterId);

    /// <summary>Who is in the world while the team is lent.</summary>
    public IReadOnlyList<string> Party(IReadOnlyList<string> own)
    {
        var lent = Characters.Select(c => c.CharacterId);
        return [.. (KeepsOwnTeam ? lent.Concat(own) : lent).Distinct().Take(4)];
    }
}
/// <summary>Map layer that exists between two quests (LocalPlayerDataLayerTable).</summary>
public sealed record QuestLayer(string Name, string Begin, string End, bool OnlyLoad, string Map);
public sealed record QuestInfo(string Id, bool Enabled, bool AnyObjective, IReadOnlyList<QuestObjective> Objectives, IReadOnlyList<string> PreQuests,
    bool AnyPreQuest, int NeedLevel, IReadOnlyList<string> Next, bool AutoNext, bool NeedSubmit, bool Loop, string AwardDropId, bool ShowAward,
    string UnlockTeleportId, bool Main = false, string TrialId = "", QuestLocation? Location = null)
{
    /// <summary>One objective after another (EQPT_SEQUENCE); in the other quests all of them count from the start.</summary>
    public bool Ordered { get; init; }
    /// <summary>Effects that the server puts on the player while the quest is in progress (BuffInfo, F-281).</summary>
    public IReadOnlyList<string> Effects { get; init; } = [];
    /// <summary>Hour at which the quest holds the clock, in units of 2400 a day, and how much the clock moves towards it each frame (QuestTimeLock).</summary>
    public (float Hour, float Speed)? Lock { get; init; }
    /// <summary>The mission of the journal this step belongs to, its place in it and its kind (ChapterID, ChapterProgress, QuestType).</summary>
    public string Mission { get; init; } = "";
    public double Order { get; init; }
    public string Kind { get; init; } = "";
}

/// <param name="Line">Chapters with the same base share one progress; the others have their own.</param>
/// <param name="Value">Place of the chapter in its line.</param>
public sealed record QuestChapter(string Id, int Index, string Line, double Value);

/// <summary>Phone chats of a quest: the one that offers it, the one it brings when accepted, and those it brings when finished.</summary>
public sealed record QuestChats(string? Offer, string? OnAccept, IReadOnlyList<string> OnFinish);

/// <param name="Target">Map icon or notification type that the objective counts.</param>
public sealed record GuideTask(string Id, string Objective, string Target, int Amount, int Level, int AbilityCount, IReadOnlyList<string> Quests, string DropId = "")
{
    /// <summary>Counts the core pieces of the modules instead of the common ones.</summary>
    public bool Core { get; init; }
    /// <summary>Chapter of the guide: the number in its reward (drop_adventure_quest3_reward).</summary>
    public int Chapter { get; } = int.TryParse(string.Concat(DropId.Where(char.IsAsciiDigit)), out int n) ? n : 0;
    /// <summary>Anomalies asked by a VisionCompleted task; empty means any of them (F-273).</summary>
    public IReadOnlyList<string> VisionIds { get; init; } = [];
    /// <summary>Difficulty asked by an advanced anomaly task (0: any).</summary>
    public int CloneLevel { get; init; }
    /// <summary>Only the bosses of the world count.</summary>
    public bool WorldBoss { get; init; }
}

/// <param name="Condition">Single condition of the table (tag, item type or value); null if there are several.</param>
public sealed record AchievementInfo(string Id, string Category, string Type, string? Condition, long Amount, IReadOnlyList<(string ItemId, int Amount)> Awards);
public sealed record DailyTask(string Id, string Objective, string Target, int Amount, int Activation);
public sealed record ActivityTier(int Index, int Activation, IReadOnlyList<(string ItemId, int Amount)> Awards);
public sealed record MailInfo(string Id, string Title, string Content, string Sender, string DropId, int MinLevel, string QuestId, string VehicleId = "");

/// <summary>Placed collectibles (tools/Mint.LevelActors) and quest tables of the 1.6.0 client (F-159, F-160).</summary>
public sealed class WorldTables
{
    static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    /// <summary>By level actor name, which is how the client names the target of an interaction.</summary>
    public Dictionary<string, Collectible> ByActor { get; } = new(Ids);
    /// <summary>Safes of the map that fill up again every week: point -> reward (F-329).</summary>
    public Dictionary<string, string> WeeklySafes { get; } = new(Ids);
    public Dictionary<string, MapFlag> Flags { get; } = new(Ids);
    public Dictionary<string, RandomPoint> RandomPoints { get; } = new(Ids);
    public Dictionary<string, RandomType> RandomTypes { get; } = new(Ids);
    public Dictionary<string, QuestChats> QuestChats { get; } = new(Ids);
    public Dictionary<string, RandomDrop> RandomDrops { get; } = new(Ids);
    public Dictionary<string, Collectible> Collectibles { get; } = new(Ids);
    /// <summary>Chests by the spawner of their guards: one each.</summary>
    public Dictionary<string, Collectible> GuardedBy { get; } = new(Ids);
    public Dictionary<string, QuestInfo> Quests { get; } = new(Ids);
    /// <summary>Titles of the missions of the journal, from the client's own translation.</summary>
    public Dictionary<string, string> MissionNames { get; } = new(Ids);
    /// <summary>Chapters of the quests (DT_QuestChapter), in the order of the table.</summary>
    public List<QuestChapter> Chapters { get; } = [];
    public Dictionary<string, TrialTeam> Trials { get; } = new(Ids);
    public Dictionary<string, TransferPoint> Transfers { get; } = new(Ids);
    public Dictionary<string, LevelInfo> Levels { get; } = new(Ids);
    /// <summary>Loading screens shown when leaving a map.</summary>
    public List<string> ExitLoadings { get; } = [];
    /// <summary>Layer instances by the name of their asset.</summary>
    public Dictionary<string, string> LayerNames { get; private set; } = new(Ids);

    /// <summary>Layers of another map mean nothing to the client: each map has its own, and some assets are in two maps with different names.</summary>
    public bool IsOn(QuestLayer layer, string map)
    {
        return layer.Map.Equals(map, StringComparison.OrdinalIgnoreCase);
    }
    const string QuestSystemMap = "XL_map_bigworld_test";
    public List<QuestLayer> Layers { get; } = [];
    public List<SceneLayer> Scenes { get; } = [];
    /// <summary>Quests that another one leads to.</summary>
    public HashSet<string> Reachable { get; } = new(Ids);
    public ILookup<string, QuestLayer> LayersByBegin { get; private set; } = Array.Empty<QuestLayer>().ToLookup(l => l.Begin);
    public ILookup<string, QuestLayer> LayersByEnd { get; private set; } = Array.Empty<QuestLayer>().ToLookup(l => l.End);

    /// <summary>Exploration points by kind and the areas that have them (MapExplore/).</summary>
    public Dictionary<string, int> ExploreValues { get; } = new(StringComparer.Ordinal);
    /// <summary>Places that open when the player comes near their door (DT_GameplayEntrance).</summary>
    public Dictionary<string, GameplayEntrance> Gameplays { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Boxes of the bosses of the world, by the point where the boss comes out as the fight names it.</summary>
    public Dictionary<string, BossBox> BossBoxes { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Sightseeing spots: WP id -> area. They are completed by a photo at the spot (ServerFinishViewPoint).</summary>
    public Dictionary<string, string> ViewAreas { get; } = new(StringComparer.Ordinal);
    public List<string> ExploreAreas { get; } = [];
    /// <summary>Rewards of each area by the points that they ask for, the smallest first (MapRewardData).</summary>
    public Dictionary<string, List<(int Points, string Drop)>> ExploreRewards { get; } = new(StringComparer.Ordinal);
    public sealed record OfferResult(List<ItemCost> Items, int Effect, bool Taken);
    /// <summary>What each offering accepts (OfferPropDataTable) and the deliveries that pay an item (DT_SubmitItemDataTable).</summary>
    public Dictionary<string, List<OfferResult>> Offers { get; } = new(Ids);
    public Dictionary<string, (List<ItemCost> Cost, string Award)> Submits { get; } = new(Ids);
    public List<GuideTask> GuideTasks { get; } = [];
    public Dictionary<string, AchievementInfo> Achievements { get; } = new(Ids);
    public List<DailyTask> DailyTasks { get; } = [];
    public List<ActivityTier> ActivityTiers { get; } = [];
    public List<MailInfo> Mails { get; } = [];

    public static WorldTables Load(string directory)
    {
        var t = new WorldTables();
        Rows(Path.Combine(directory, "MapExplore", "DT_MapExploreValueConfig.json"), (id, v) => t.ExploreValues[id] = Number(v, "ExploreValue"));
        Rows(Path.Combine(directory, "MapExplore", "DT_MapExploreViewPointConfig.json"), (id, v) =>
        {
            if (Text(v, "BelongsAreaID") is var area && Named(area)) t.ViewAreas[id] = area;
        });
        Rows(Path.Combine(directory, "MapExplore", "DT_MapExploreConfig.json"), (id, v) =>
        {
            t.ExploreAreas.Add(id);
            t.ExploreRewards[id] = [.. Items(v, "MapRewardData").Select(r => (int.Parse(Text(r, "Key"), System.Globalization.CultureInfo.InvariantCulture), Text(r, "Value"))).OrderBy(r => r.Item1)];
        });
        Rows(Path.Combine(directory, "Inventory", "OfferPropDataTable.json"), (id, v) => t.Offers[id] = [.. Items(v, "ResultMaps").Select(r =>
            new OfferResult([.. Items(r, "InfoSets").Select(i => new ItemCost(Text(i, "PropId"), Number(i, "Num")))], Number(r, "Effect"), r.GetProperty("bIsDeduct").GetBoolean()))]);
        Rows(Path.Combine(directory, "Inventory", "DT_SubmitItemDataTable.json"), (id, v) =>
            t.Submits[id] = ([.. Items(v, "PieceItems").Select(i => new ItemCost(Text(i, "PieceItemID"), Number(i, "PieceAmount")))], Text(v, "AwardItemID")));
        Rows(Path.Combine(directory, "SimpleQuest", "DT_AdventureManualSimpleQuest.json"), (id, v) =>
        {
            if (ReadGuideTask(id, v) is { } task) t.GuideTasks.Add(task);
        });
        static string Condition(JsonElement c) => Text(c, "Type").Split("::")[^1] switch
        {
            "TAG" => Text(c, "Tag"),
            "ITEM_TYPE" => Text(c, "ItemType").Split("::")[^1],
            "VALUE" when Text(c, "Compare").EndsWith("::Equal", StringComparison.Ordinal) => "=" + Number(c, "Value"),
            "QUALITY" when Text(c, "Compare").EndsWith("::Equal", StringComparison.Ordinal) => Text(c, "ItemQuality").Split("QUALITY_")[^1],
            _ => "?",
        };
        Rows(Path.Combine(directory, "DT_AchievementConfigInfo.json"), (id, v) =>
        {
            var conditions = Items(v, "ConditionData").Select(Condition).ToList();
            t.Achievements[id] = new AchievementInfo(id, Text(v, "AchievementMainType").Split("::")[^1], Text(v, "Type").Split("::")[^1],
                conditions.Count > 1 && Text(v, "Type") == "EAchievementTask::EquipmentFixed" && !conditions.Contains("?") ? string.Join("|", conditions) : conditions.Count > 1 || Items(v, "ConditionGroups").Any() ? null : conditions.FirstOrDefault() ?? "", Math.Max(1, Number(v, "Amout")),
                Items(v, "AwardInfo").Select(a => (Text(a, "ItemID"), Number(a, "Amount"))).Where(a => a.Item2 > 0).ToList());
        });
        Rows(Path.Combine(directory, "SimpleQuest", "DT_AdventureManualDailyQuest.json"), (id, v) =>
        {
            if (!v.TryGetProperty("ObjectiveInfo", out var o)) return;
            string target = Text(o, "NotifyItemType").Split("::")[^1];
            if (Items(o, "ItemIDArray").Select(i => i.GetString() ?? "").FirstOrDefault() is { } item) target = item;
            if (Text(o, "StaminaName") is { Length: > 0 } energy) target = energy;
            if (Items(o, "GameplayTags").Select(i => Text(i, "TagName")).FirstOrDefault(n => n.Length > 0) is { } tag) target = tag;
            int activation = v.TryGetProperty("QuestAwardData", out var award)
                ? Items(award, "SimpleAwards").Where(a => Text(a, "ItemID") == "Activation").Sum(a => Number(a, "Amount")) : 0;
            t.DailyTasks.Add(new DailyTask(id, Text(o, "ObjectiveType").Split("::")[^1], target, Math.Max(1, Number(o, "Amount")), activation));
        });
        Rows(Path.Combine(directory, "SimpleQuest", "DT_AdventureManualDailyRewards.json"), (_, v) =>
            t.ActivityTiers.Add(new ActivityTier(Number(v, "OrderId"), Number(v, "Activation"),
                Items(v, "RewardItems").Select(a => (Text(a, "ID"), Number(a, "Number"))).ToList())));
        // Only mails whose condition Mint can check: account level and finished quest.
        var conditionsOfMail = new Dictionary<string, (int Level, string Quest, string Vehicle)>(Ids);
        Rows(Path.Combine(directory, "Mail", "DT_MailConditionConfig.json"), (id, v) =>
        {
            if (Text(v, "CreateRoleTimeStart").Length > 0 || Number(v, "DayCount") > 0 || Number(v, "RechargeMin") > 0 || Number(v, "RechargeMax") > 0 ||
                Number(v, "RoleLevelMax") > 0 || Number(v, "WorldLevelMin") > 0 || Number(v, "WorldLevelMax") > 0 || Items(v, "RoleIds").Any() ||
                Items(v, "CountryCode").Any() || Named(Text(v, "UnLockID"))) return;
            conditionsOfMail[id] = (Number(v, "RoleLevelMin"), Text(v, "QuestId"), Text(v, "VehicleID"));
        });
        Rows(Path.Combine(directory, "Mail", "DT_NewGameSystemMailOverSea.json"), (id, v) =>
        {
            if (!conditionsOfMail.TryGetValue(Text(v, "MailConditions"), out var c)) return;
            string Words(string name) => v.TryGetProperty(name, out var x) ? Text(x, "SourceString") : "";
            t.Mails.Add(new MailInfo(id, Words("MailTitle"), Words("MailContent"), Words("MailSender"), Text(v, "DropID"), c.Level, Named(c.Quest) ? c.Quest : "", Named(c.Vehicle) ? c.Vehicle : ""));
        });
        foreach (string table in (string[])["BigWorld", "Quest", "Clone"])
            Rows(Path.Combine(directory, "YaHaHa", $"DT_{table}YaHaHaConfig.json"), (id, v) =>
                t.Flags[id] = new MapFlag(id, Text(v, "TableName"), Number(v, "Index"), Bool(v, "CanReset") ? Number(v, "CD") : 0, Text(v, "DropID")));
        Rows(Path.Combine(directory, "RandomItem", "DT_RandomItem.json"), (id, v) =>
        {
            if (Text(v, "LevelName") != "XL_map_bigworld_test" || !v.TryGetProperty("Transform", out var at) || !at.TryGetProperty("Translation", out var p)) return;
            t.RandomPoints[id] = new RandomPoint(id, Text(v, "RandomTypeName"), Real(p, "X"), Real(p, "Y"), Real(v, "ProtectDistance"));
        });
        Rows(Path.Combine(directory, "RandomItem", "DT_RandomItemType.json"), (id, v) => t.RandomTypes[id] = new RandomType(id, Real(v, "Range"),
            Text(v, "GenerateType").EndsWith("::DynamicType", StringComparison.Ordinal), Items(v, "DropItemArray").Select(i => i.GetString() ?? "").ToList(),
            Number(v, "RefreshTime"), Text(v, "RefreshTimerClock") == "DailyReset"));
        Rows(Path.Combine(directory, "RandomItem", "DT_RandomItemDrop.json"), (id, v) =>
            t.RandomDrops[id] = new RandomDrop(Text(v, "AwardDropID"), Number(v, "PickUpMaxCount"), Math.Max(1, Number(v, "Count")), Text(v, "ShopID") is "None" ? "" : Text(v, "ShopID")));
        Rows(Path.Combine(directory, "Treasurebox_LevelActors.json"), (actor, v) =>
        {
            if (Text(v, "Kind") == "WeeklySafe") { t.WeeklySafes[Text(v, "Id")] = Text(v, "DropID"); return; }
            var c = new Collectible(Text(v, "Kind"), Text(v, "Id"), Text(v, "AreaId"), Number(v, "Index"), Text(v, "DropID"), Bool(v, "NeedUnlock"))
            {
                Guards = Text(v, "Guards") is { Length: > 0 } guards ? Systems.VisionSystem.SpawnerHex(guards) : "", GuardCount = Number(v, "GuardCount"),
                Actor = actor, Cell = Text(v, "Cell"),
            };
            if (c.Guards.Length > 0) t.GuardedBy[c.Guards] = c;
            t.ByActor[actor] = c;
            t.Collectibles[c.Id] = c;
        });
        if (!Directory.Exists(directory)) return t;
        foreach (string file in Directory.EnumerateFiles(directory, "*uest*.json").Order(StringComparer.Ordinal))
            Rows(file, (id, v) =>
            {
                if (!v.TryGetProperty("ObjectivesInfo", out _)) return;
                if (v.TryGetProperty("LikeabilityData", out var phone) && phone.ValueKind == JsonValueKind.Object)
                {
                    var chats = new QuestChats(Named(Text(phone, "ActiveChatItemID")) ? Text(phone, "ActiveChatItemID") : null,
                        Named(Text(phone, "AcceptChatItemID")) ? Text(phone, "AcceptChatItemID") : null,
                        Items(phone, "PushChatItemIDs").Select(c => c.GetString() ?? "").Where(Named).ToList());
                    if (chats.Offer is not null || chats.OnAccept is not null || chats.OnFinish.Count > 0) t.QuestChats.TryAdd(id, chats);
                }
                var award = v.TryGetProperty("QuestAward", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
                t.Quests.TryAdd(id, new QuestInfo(id, Bool(v, "bEnabled"), Text(v, "ObjectiveType").EndsWith("_CHOICE", StringComparison.Ordinal),
                    Items(v, "ObjectivesInfo").Select(o => new QuestObjective(Text(o, "ObjectiveID"), Math.Max(1, Number(o, "Amount")), Bool(o, "Optional"),
                        Text(o, "ObjectiveType").Split("EOT_")[^1], Real(o, "ConvoyProtectTime"), Named(Text(o, "NeedArriveMapName")) ? Text(o, "NeedArriveMapName") : "",
                        Named(Text(o, "CompleteTeleportID")) ? Text(o, "CompleteTeleportID") : "") { Targets = Targets(o), OnlyNew = (Bool(o, "bNeedNewAdd"), Bool(o, "bUseItem")), Arrival = Arrival(o) }).ToList(),
                    Items(v, "PreQuests").Select(p => Text(p, "PreQuestName")).Where(Named).ToList(),
                    Text(v, "PreQuestConditionType").EndsWith("::Or", StringComparison.Ordinal), Number(v, "NeedLevel"),
                    Items(v, "NextQuests").Select(n => n.GetString() ?? "").Where(Named).ToList(), Bool(v, "bAutoNext"), Bool(v, "NeedSubmit"),
                    Bool(v, "bLoop"), Named(Text(award, "AwardGroupID")) ? Text(award, "AwardGroupID") : "", Bool(award, "bShowAwardWindow"),
                    Named(Text(v, "UnlockTeleportID")) ? Text(v, "UnlockTeleportID") : "",
                    // Main story: chapters MP (prologue) and MU, whatever the quest type.
                    Text(v, "ChapterID") is var chapter && (chapter.StartsWith("MU", StringComparison.Ordinal) || chapter.StartsWith("MP", StringComparison.Ordinal)),
                    Named(Text(v, "TrialCharacterID")) ? Text(v, "TrialCharacterID") : "", Location(v))
                {
                    Ordered = Text(v, "ObjectiveType").EndsWith("_SEQUENCE", StringComparison.Ordinal),
                    Mission = Named(Text(v, "ChapterID")) ? Text(v, "ChapterID") : "", Order = Real(v, "ChapterProgress"), Kind = Text(v, "QuestType").Split("EQT_")[^1],
                    Lock = v.TryGetProperty("QuestTimeLock", out var held) && held.ValueKind == JsonValueKind.Object && Real(held, "LockTime") is >= 0 and var at
                        ? ((float)at, (float)Real(held, "TransitionSpeed")) : null,
                    Effects = v.TryGetProperty("BuffInfo", out var buffs) && buffs.ValueKind == JsonValueKind.Object
                        ? [.. Items(buffs, "AddBuffList").Select(b => Text(b, "AssetPathName")).Where(Named).Select(p => p[(p.LastIndexOf('/') + 1)..].Split('.')[0])] : [],
                });
            });
        var skills = new Dictionary<string, Dictionary<string, int>>(Ids);
        Rows(Path.Combine(directory, "Character", "Trial", "DT_TrialSkillDataTable.json"), (id, v) => skills[id] = Items(v, "TrialAbilityConfig")
            .GroupBy(a => Text(a, "AbilityId"), Ids).ToDictionary(g => g.Key, g => Number(g.Last(), "DefaultLevel"), Ids));
        Rows(Path.Combine(directory, "Character", "Trial", "DT_TrialCharacterDataTable.json"), (id, v) =>
        {
            var lent = Items(v, "TrialCharacterList").Where(c => Named(Text(c, "CharacterID")))
                .Select(c => new TrialCharacter(id, Text(c, "CharacterID"), Math.Max(1, Number(c, "CharacterLevel")), Number(c, "BreakthroughLevel"), Number(c, "AwakenLevel"),
                    Text(c, "TrialForkID"), Text(c, "TrialEquipmentSlotsID"), Text(c, "TrialEquipmentCoreID"), skills.GetValueOrDefault(Text(c, "TrialSkillID"))))
                .DistinctBy(c => c.CharacterId).ToList();
            if (lent.Count > 0) t.Trials[id] = new TrialTeam(id, lent, Text(v, "TrialCharacterTeamType").EndsWith("_Inherit", StringComparison.Ordinal));
        });
        Rows(Path.Combine(directory, "DT_TransferDataTable.json"), (id, v) =>
        {
            if (v.TryGetProperty("Transform", out var at) && at.TryGetProperty("Translation", out var p) && at.TryGetProperty("Rotation", out var q))
                t.Transfers[id] = new TransferPoint(Text(v, "BelongLevelName"), FormattableString.Invariant(
                    $"{Real(p, "X"):F6},{Real(p, "Y"):F6},{Real(p, "Z"):F6}|{Rotator(Real(q, "X"), Real(q, "Y"), Real(q, "Z"), Real(q, "W"))}|1.000000,1.000000,1.000000"));
        });
        // Door of the haunted house, for an account that did not keep where it came from: its icon on the map (DT_MiniMapFixedIcons).
        t.Transfers.TryAdd(CloneTables.HouseDoor, new TransferPoint(QuestSystemMap, "92178.020000,150032.500000,3098.638000|0.000000,0.000000,0.000000|1.000000,1.000000,1.000000"));
        Rows(Path.Combine(directory, "DT_QuestChapter.json"), (id, v) =>
            t.Chapters.Add(new QuestChapter(id, (int)Real(v, "ChapterIndex"), Named(Text(v, "ChapterBaseID")) ? Text(v, "ChapterBaseID") : id, Math.Max(0, Real(v, "ChapterValue")))));
        string titlesFile = Path.Combine(directory, "Mint", "MissionNames.es.json");
        if (File.Exists(titlesFile))
            foreach (var (id, title) in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(titlesFile))!) t.MissionNames[id] = title;
        string levelsFile = Path.Combine(directory, "Mint", "LevelPaths.json");
        if (File.Exists(levelsFile))
            foreach (var (level, info) in JsonSerializer.Deserialize<Dictionary<string, LevelInfo>>(File.ReadAllText(levelsFile))!) t.Levels[level] = info;
        Rows(Path.Combine(directory, "DT_LoadingConfig.json"), (id, _) => { if (id.EndsWith("_Exit", StringComparison.OrdinalIgnoreCase)) t.ExitLoadings.Add(id); });
        // The table names the layer asset; the WorldDataLayers of each map say which layer instance it is there
        // (Mint.LevelActors --layers, F-333). Without its name the server cannot turn a layer on, and nothing in it appears.
        string namesFile = Path.Combine(directory, "Mint", "DataLayerNames.json");
        var names = File.Exists(namesFile)
            ? JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(namesFile))!.ToDictionary(m => m.Key, m => new Dictionary<string, string>(m.Value, Ids), Ids)
            : new Dictionary<string, Dictionary<string, string>>(Ids);
        foreach (var map in names.OrderBy(m => m.Key == QuestSystemMap)) // the city last: its name is the one that stays
            foreach (var (asset, layer) in map.Value) t.LayerNames[asset] = layer;
        Rows(Path.Combine(directory, "LocalPlayerDataLayerTable.json"), (_, v) =>
        {
            if (Bool(v, "bOnlyInVisibleActors")) return;
            foreach (var asset in Items(v, "DataLayerAssets"))
                foreach (var (map, layers) in names)
                    if (layers.TryGetValue(Text(asset, "AssetPathName").Split('.')[^1], out string? layer))
                        t.Layers.Add(new QuestLayer(layer, Text(v, "BeginQuest"), Text(v, "EndQuest"), Bool(v, "bOnlyLoad"), map));
        });
        Rows(Path.Combine(directory, "ActivityLocalDataLayerDataTable.json"), (id, v) =>
        {
            SceneCondition? Condition(string name) => !v.TryGetProperty(name, out var c) || c.ValueKind != JsonValueKind.Object ? null
                : Named(Text(c, "YaHahaID")) ? new(Text(c, "YaHahaID"), false, Bool(c, "bNeedComplete"))
                : Named(Text(c, "VisionID")) ? new(Text(c, "VisionID"), true, Bool(c, "bNeedComplete")) : null;
            t.Scenes.Add(new SceneLayer(id, [.. Items(v, "DataLayerAssets").Select(a => Text(a, "AssetPathName").Split('.')[^1])
                .SelectMany(a => names.Where(m => m.Value.ContainsKey(a)).Select(m => (m.Key, m.Value[a])))], Condition("ActiveCondition"), Condition("UnLoadCondition"), Bool(v, "bOnlyLoadNotActive")));
        });
        Rows(Path.Combine(directory, "DT_GameplayEntrance.json"), (id, v) => t.Gameplays[id] = new GameplayEntrance(id,
            [.. Items(v, "DataLayerAssets").Select(a => Text(a, "AssetPathName").Split('.')[^1]).SelectMany(a => names.Where(m => m.Value.ContainsKey(a)).Select(m => (m.Key, m.Value[a])))],
            [.. Items(v, "ActiveCondition").Where(c => c.ValueKind == JsonValueKind.Object && (Named(Text(c, "YaHahaID")) || Named(Text(c, "VisionID"))))
                .Select(c => Named(Text(c, "YaHahaID")) ? new SceneCondition(Text(c, "YaHahaID"), false, Bool(c, "bNeedComplete")) : new SceneCondition(Text(c, "VisionID"), true, Bool(c, "bNeedComplete")))],
            Named(Text(v, "EntryTeleportID")) ? Text(v, "EntryTeleportID") : ""));
        Rows(Path.Combine(directory, "Monster", "DT_MonsterDropBox.json"), (id, v) =>
        {
            if (!v.TryGetProperty("BoxStartTransform", out var at) || !at.TryGetProperty("Translation", out var p) || !at.TryGetProperty("Rotation", out var q) || !v.TryGetProperty("DropBoxTemplate", out var body)) return;
            string point = Text(v, "AISpawnManagerGuid"), spawner = Systems.VisionSystem.SpawnerHex(point);
            t.BossBoxes[spawner] = new BossBox(id, spawner, point, Text(body, "AssetPathName"), new TransferPoint(Text(v, "BelongLevelName"), FormattableString.Invariant(
                $"{Real(p, "X"):F6},{Real(p, "Y"):F6},{Real(p, "Z"):F6}|{Rotator(Real(q, "X"), Real(q, "Y"), Real(q, "Z"), Real(q, "W"))}|1.000000,1.000000,1.000000")),
                Text(v, "MonsterDropID"), Text(v, "StaminaName"), Number(v, "ConsumeStaminaCount"), Bool(v, "IsReceiveLimit") ? Number(v, "ReceiveCount") : 0,
                (int)(Real(v, "MonsterRefreshTime") - Real(v, "ResetMonsterRefreshTime")), Text(v, "AreaId"), Text(v, "ExitTransferId"));
        });
        foreach (var quest in t.Quests.Values) t.Reachable.UnionWith(quest.Next);
        t.LayersByBegin = t.Layers.ToLookup(l => l.Begin, Ids);
        t.LayersByEnd = t.Layers.ToLookup(l => l.End, Ids);
        return t;
    }

    static QuestLocation? Location(JsonElement quest)
    {
        if (!quest.TryGetProperty("ReloadLocation", out var at) || at.ValueKind != JsonValueKind.Object || !Named(Text(at, "LevelName")) ||
            !at.TryGetProperty("Location", out var p) || !at.TryGetProperty("Rotator", out var r)) return null;
        return new QuestLocation(Text(at, "LevelName"), FormattableString.Invariant(
            $"{Real(p, "X"):F6},{Real(p, "Y"):F6},{Real(p, "Z"):F6}|{Real(r, "Pitch"):F6},{Real(r, "Yaw"):F6},{Real(r, "Roll"):F6}|1.000000,1.000000,1.000000"));
    }

    /// <summary>Pitch, yaw and roll of a rotation (FQuat::Rotator).</summary>
    static readonly string[] LoadingTypes = ["AutoWaitLoading", "AutoWaitLoading_FadeOut", "AutoWaitLoading_NoUI", "ForceTransfer_FadeOut", "ForceTransfer", "ForceTransfer_NoLimitMoving"];

    /// <summary>FObjCompletedTeleport. bKeepPlayerRotation: the camera follows the character, so the order does not carry one.</summary>
    static (TransferPoint, int)? Arrival(JsonElement step)
    {
        if (step.ValueKind != JsonValueKind.Object || !step.TryGetProperty("CompleteTeleport", out var t) || t.ValueKind != JsonValueKind.Object || !t.TryGetProperty("CompletedTeleportPosition", out var p)) return null;
        var at = (Real(p, "X"), Real(p, "Y"), Real(p, "Z"));
        if (at is (0, 0, 0)) return null;
        (double, double, double) Turn(string name) => t.TryGetProperty(name, out var r) && r.ValueKind == JsonValueKind.Object
            ? (Math.IEEERemainder(Real(r, "Pitch"), 360), Math.IEEERemainder(Real(r, "Yaw"), 360), Math.IEEERemainder(Real(r, "Roll"), 360)) : default;
        var (pitch, yaw, roll) = Turn("CompletedRotation");
        string map = step.TryGetProperty("TrackInfo", out var track) && track.ValueKind == JsonValueKind.Object && Named(Text(track, "TrackMapName")) ? Text(track, "TrackMapName") : "";
        return (new TransferPoint(map, FormattableString.Invariant($"{at.Item1:F6},{at.Item2:F6},{at.Item3:F6}|{pitch:F6},{yaw:F6},{roll:F6}|1.000000,1.000000,1.000000"),
            Bool(t, "bKeepPlayerRotation") ? null : Turn("CameraRotation")), Math.Max(0, Array.IndexOf(LoadingTypes, Text(t, "LoadingUIType").Split(':')[^1])));
    }

    internal static string Rotator(double x, double y, double z, double w)
    {
        const double degrees = 180 / Math.PI;
        double pitch = Math.Asin(Math.Clamp(2 * (z * x - w * y), -1, 1));
        double yaw = Math.Atan2(2 * (w * z + x * y), 1 - 2 * (y * y + z * z));
        double roll = Math.Atan2(-2 * (w * x + y * z), 1 - 2 * (x * x + y * y));
        return FormattableString.Invariant($"{pitch * degrees:F6},{yaw * degrees:F6},{roll * degrees:F6}");
    }

    static double Real(JsonElement v, string name) =>
        v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0;

    static bool Named(string id) => id is not ("" or "None");

    /// <summary>Added to a rival who has to be beaten and not only raced.</summary>
    public const string Won = "#won";

    internal static GuideTask? ReadGuideTask(string id, JsonElement v)
    {
        if (!v.TryGetProperty("ObjectiveInfo", out var o)) return null;
        string kind = Text(o, "ObjectiveType").Split("::")[^1];
        string target = kind == "ActiveTeleport" ? Text(o, "MapIconID") : kind == "AbyssCompleted" ? Text(o, "AbyssID") : kind == "CloneCompleted" ? Text(o, "CloneType").Split("::")[^1]
            : (Items(o, "NotifyItemTypeArray").Select(n => n.GetString() ?? "").FirstOrDefault() ?? Text(o, "NotifyItemType")).Split("::")[^1];
        return new GuideTask(id, kind, target, Math.Max(1, Number(o, "Amount")), Math.Max(Math.Max(Number(o, "Level"), Number(o, "AbyssLevel")), Number(o, "AbilityLevel")),
            Number(o, "AbilityAmount"), Items(o, kind == "CloneCompleted" ? "CloneIDArray" : "SubQuests").Select(q => q.GetString() ?? "").ToList(),
            v.TryGetProperty("QuestAwardData", out var prize) ? Text(prize, "AwardGroupID") : "")
        {
            Core = Text(o, "ItemType").EndsWith("_CORE", StringComparison.Ordinal),
            VisionIds = [.. Items(o, "VisionIDArray").Select(q => q.GetString() ?? "").Where(Named)],
            CloneLevel = kind == "CloneCompleted" ? (int)Number(o, "CloneDifficultyLevel") : 0,
            WorldBoss = Bool(o, "bWorldBoss"),
        };
    }

    /// <summary>What an objective of buying, opening, racing or finishing a domain names. A good with its own name does not look at the shop.</summary>
    static IReadOnlyList<string> Targets(JsonElement o)
    {
        List<string> Names(string field) => [.. Items(o, field).Select(i => (i.GetString() ?? "").Split("EKUT_")[^1]).Where(Named)];
        return Text(o, "ObjectiveType").Split("EOT_")[^1] switch
        {
            "SHOP_BUY" => Named(Text(o, "ItemID")) ? [Text(o, "ItemID")] : Names("Shops"),
            "VEHICLE_BUY" => Bool(o, "bByMultiCarType") ? Names("MultiVehicleType") : Bool(o, "bByCarType") ? [Text(o, "VehicleType").Split("EKUT_")[^1]] : Names("VehicleArray"),
            "REALESTATE_BUY" => Names("RealEstateArray"),
            "RACE_PVE" => Bool(o, "bNeedWin") ? [.. Names("RaceIDArray").Select(id => id + Won)] : Names("RaceIDArray"),
            "STORE_OPEN" => Names("StoreBrandArray"),
            "CLONE_COMPLETED" => Names("CloneIDArray"),
            "ABYSS_COMPLETED" => [$"{Text(o, "AbyssID")}/{Number(o, "AbyssLevel")}"],
            "SELFIE_CAPTURED" => Names("SelfieCapturedIDArray"),
            "ITEM_BAG" => Names("ItemIDArray"),
            "CHAT_END" => Names("ChatItemIDArray"),
            "KILL" => [.. Names("MonsterTagList").Append(o.TryGetProperty("TargetType", out var enemy) && enemy.ValueKind == JsonValueKind.Object ? EnemySpawners.ClassOf(Text(enemy, "AssetPathName")) : "").Where(Named).Distinct(StringComparer.OrdinalIgnoreCase)],
            "PUKALAND_MINIGAME" => [Text(o, "PukalandGameId")],
            "INTERACT" => o.TryGetProperty("TargetType", out var type) && type.ValueKind == JsonValueKind.Object && Named(Text(type, "AssetPathName"))
                ? [Text(type, "AssetPathName").Split('.')[^1]] : [],
            _ => [],
        };
    }

    static void Rows(string path, Action<string, JsonElement> row)
    {
        if (!File.Exists(path)) return;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0) root = root[0];
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Rows", out var rows) || rows.ValueKind != JsonValueKind.Object) return;
        foreach (var p in rows.EnumerateObject()) if (p.Value.ValueKind == JsonValueKind.Object) row(p.Name, p.Value);
    }

    static string Text(JsonElement v, string name) =>
        v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString()! : "";
    static int Number(JsonElement v, string name) =>
        v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Number ? (int)x.GetDouble() : 0;
    static bool Bool(JsonElement v, string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.True;
    static IEnumerable<JsonElement> Items(JsonElement v, string name) =>
        v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.Array ? x.EnumerateArray() : [];
}
