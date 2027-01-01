using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.Gate;

namespace Mint.GameServer.Gate;

/// <summary>
/// Builds the two records streams of 0x671 from Mint's player state (format: <see cref="RecordStream"/>).
/// Like the official server, every known table is always present; rows come from Mint's own systems
/// (empty until each system is implemented).
/// </summary>
public static class PlayerRecords
{
    /// <summary>First 0x671: player properties + main tables.</summary>
    public static byte[] BuildMain(PlayerProfile player, QuestProgress.Diagnostic? variant = null,
        IReadOnlyList<string>? unlockedFogBlocks = null, GameDataManager? data = null)
    {
        // Everything marked as done is for the sandbox account only: a real one saw every quest and world flag completed (F-162).
        var diag = variant ?? (player.Sandbox ? QuestProgress.Diagnostic.AllQuestsAndWorld : QuestProgress.Diagnostic.None);
        var s = new RecordStream();
        foreach (var (name, value) in Properties(player, data)) s.Property(name, value);
        foreach (var t in RecordSchemas.Main) s.Table(new RecordTable(t.Name, t.MaxRows, t.Columns,
            t.Name == RecordSync.MarksTable ? [] : RowsFor(t.Name, player, diag, unlockedFogBlocks, data)));
        return s.ToArray();
    }

    /// <summary>Properties of the player, in the order of the official login; 0x661 changes them while playing.</summary>
    public static IReadOnlyList<(string Name, RecordValue Value)> Properties(PlayerProfile player, GameDataManager? data) =>
    [
        ("WorldLevel", data is null ? player.Sandbox ? 5 : 0 : AppraisalSystem.Current(data, player)),
        ("StoreManagerLevelExp", StoreSystem.Of(player).Exp),
        ("StoreWeathervaneID", RecordValue.Wide(StoreSystem.Of(player).Vane)),
        ("DrumPlayTotalNoteNum", 0),
        ("DrumPlayPlayerLevel", 0),
    ];

    /// <summary>Map regions without fog: those of the unlocked towers (DT_TeleportPoint.UnlockFogID).</summary>
    public static IReadOnlyList<string> UnlockedFog(PlayerProfile player, GameDataManager? data) =>
        data is null ? [] : player.Sandbox ? data.MiniMapFogBlocks
        : (player.Teleports ?? []).Where(t => t.Unlocked != 0)
            .Select(t => data.TeleportPoints.GetValueOrDefault(t.PointId)?.UnlockFogId ?? "")
            .Where(id => id.Length > 0).Distinct().ToList();

    /// <summary>Tables that change while playing. The official server updates them at once (F-161).</summary>
    public static readonly IReadOnlyList<string> LiveTables = RecordSchemas.Main.Select(t => t.Name)
        .Where(n => n is "BigWorld" or "quest" or "YahahaNeedResetRecord" or "RandomItemFixedRecord" or "PointTreasureBoxRecord" or "RandomItemDynamicRecord" or "RandomItemPickUpRecord" or "TeleportRecord" or "MiniMapFogRecord" or "MapExploreRec" or "MapExploreNumRec" or "SimpleQuestRecord" or "AchievementRecord" or "MailRecord" or "RedPointServerRec1" or "ClawMachineHistoryRecord" || HomeSystem.Tables.Contains(n) || StoreSystem.Tables.Contains(n) || RacingSystem.Tables.Contains(n) || MapMarkSystem.Tables.Contains(n) ||
            n is "MonsterDropBoxRecord" or "MapExploreBossRec" or "VisionDataRec" or "VisionCategoryDataRec" or "VisionDifficultyAwardRec" or "AdvVisionDataRec" or "AdvVisionWaitUnlockRec" ||
            n.StartsWith("StaticOracleStoneDataRec_", StringComparison.Ordinal) || n.StartsWith("StaticTreasureBoxDataRec_", StringComparison.Ordinal)).ToList();

    /// <summary>Live tables that also lose rows.</summary>
    public static readonly IReadOnlySet<string> ShrinkingTables = new HashSet<string> { "YahahaNeedResetRecord", "RandomItemFixedRecord", "PointTreasureBoxRecord", "RandomItemDynamicRecord", "RandomItemPickUpRecord", "RedPointServerRec1", "MailRecord", "FurnitureLayoutDataRec", CampSystem.Table, StoreSystem.BrandsTable, StoreSystem.StockTable, StoreSystem.EventsTable, StoreSystem.FitmentsTable, MapMarkSystem.MarksTable, MapMarkSystem.FiltersTable, MapMarkSystem.SearchTable };

    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public static List<RecordValue[]> LiveRows(string table, PlayerProfile player, GameDataManager? data) =>
        RowsFor(table, player, QuestProgress.Diagnostic.None, UnlockedFog(player, data), data);

    /// <summary>Rows Mint currently knows how to produce for a table.</summary>
    static List<RecordValue[]> RowsFor(string table, PlayerProfile player, QuestProgress.Diagnostic diag,
        IReadOnlyList<string>? unlockedFogBlocks, GameDataManager? data) => table switch
    {
        // MiniMapFogRecord: unveil unlocked map regions from DT_MiniMapFogBlock.json.
        "MiniMapFogRecord" => (unlockedFogBlocks ?? [])
            .Select(fogId => new RecordValue[] { RecordValue.Wide(fogId) })
            .ToList(),
        // LockerRecord: system/feature unlock bitset (chunks 0..31 -> bits 0..2047 unlocked for phone apps, BigMap, Bag, etc.).
        "LockerRecord" when player.Sandbox => RecordBitset.ToRows(Enumerable.Range(0, 32 * 64)),
        // TeleportRecord: [point id, unlocked, three Mint-owned extension strings].
        "TeleportRecord" => (player.Teleports ?? []).Select(teleport => new[]
        {
            RecordValue.Wide(teleport.PointId), teleport.Unlocked,
            RecordValue.Wide(""), RecordValue.Wide(""), RecordValue.Wide("")
        }).ToList(),
        // Bitsets: completed quests and world flags (see QuestProgress).
        "quest" => RecordBitset.ToRows(QuestProgress.CompletedQuestBits(player, diag).Union(data is null ? [] : WorldFlagSystem.Bits(player, data, "Quest", Now))),
        "BigWorld" => RecordBitset.ToRows(QuestProgress.WorldFlagBits(player, diag).Union(data is null ? [] : WorldFlagSystem.Bits(player, data, "BigWorld", Now))),
        "YahahaNeedResetRecord" when data is not null => WorldFlagSystem.Resets(player, data, Now).Select(r => new[] { RecordValue.Ansi(r.Id), RecordValue.Long(r.ServerTime) }).ToList(),
        "RandomItemDynamicRecord" => WorldFlagSystem.Spawned(player).Select(s => new[] { RecordValue.Wide(s.Point), RecordValue.Wide(s.Item), 0 }).ToList(),
        "RandomItemFixedRecord" when data is not null => WorldFlagSystem.Fixed(data, player, DateTimeOffset.UtcNow).Select(s => new[] { RecordValue.Wide(s.Point), RecordValue.Wide(s.Item), 0 }).ToList(),
        "PointTreasureBoxRecord" => WorldFlagSystem.OpenSafes(player, Now).Select(p => new[] { RecordValue.Wide(p) }).ToList(),
        "RandomItemPickUpRecord" => WorldFlagSystem.PickedUp(player, Now).Select(p => new[] { RecordValue.Wide(p) }).ToList(),
        "MapExploreRec" when data is not null => ExplorationProgress.Areas(player, data)
            .Select(a => new[] { RecordValue.Wide(a.Area), ExplorationSystem.RewardsTaken(player, a.Area), 0, a.Value }).ToList(),
        "MonsterDropBoxRecord" when data is not null => WorldBossSystem.Boxes(data, player).Select(b => new RecordValue[] { RecordValue.Ansi(WorldBossSystem.RecordId(b.Box)), b.Times }).ToList(),
        "MapExploreBossRec" when data is not null => WorldBossSystem.Boxes(data, player).Select(b => new RecordValue[] { RecordValue.Wide(b.Box.Point) }).ToList(),
        "MapExploreNumRec" when data is not null => ExplorationProgress.Counts(player, data)
            .Select(c => new[] { RecordValue.Wide(c.Key), c.Count }).ToList(),
        // Guide tasks: [id, progress, amount, state 1 open / 2 done, type 1 = guide, refresh 0 = never].
        "SimpleQuestRecord" when data is not null => GuideTasks.Progress(player, data)
            .Select(t => new RecordValue[] { RecordValue.Wide(t.Task.Id), t.Done, t.Task.Amount, EventSystem.IsSubmitted(player, t.Task.Id) ? 3 : t.Done >= t.Task.Amount ? 2 : 1, 1, 0 })
            .Concat(DailySystem.Rows(player, data, DateTimeOffset.UtcNow).Select(t => new RecordValue[] { RecordValue.Wide(t.Id), t.Done, t.Amount, t.State, t.Type, t.Refresh }))
            .Concat(player.Sandbox ? [] : PassSystem.Rows(data, player, DateTimeOffset.UtcNow).Concat(EventSystem.Rows(data, player)).Concat(TycoonSystem.Rows(data, player)).Concat(AbyssSystem.Rows(data, player)).Concat(PukalandSystem.Rows(data, player))
                .Select(t => new RecordValue[] { RecordValue.Wide(t.Id), (int)t.Done, (int)t.Amount, t.State, t.Type, t.Refresh })).ToList(),
        MapMarkSystem.MarksTable or MapMarkSystem.FiltersTable or MapMarkSystem.SearchTable => MapMarkSystem.Rows(table, player),
        "RedPointServerRec1" when data is not null => RedPointSystem.Rows(data, player, DateTimeOffset.UtcNow),
        "ClawMachineHistoryRecord" => (EventSystem.Of(player).Claw ?? []).Select(d => new RecordValue[] { RecordValue.Wide(d.ItemId), new RecordValue(RecordType.Int64, ServerTime.Local(d.Ticks)) }).ToList(),
        "AchievementRecord" => AchievementSystem.Rows(player),
        "MailRecord" when data is not null => MailSystem.Rows(player, data),
        // Collected stones and opened chests, one table per area: the bit is the Index of the game table. Chests have a
        // second bitset, equal to the first for the guarded ones and empty for the rest (official records, F-159).
        _ when HomeSystem.Rows(table, player, data) is { } home => home,
        _ when RacingSystem.Rows(table, player, data) is { } racing => racing,
        _ when StoreSystem.Rows(table, player, data) is { } store => store,
        _ when table.StartsWith("StaticOracleStoneDataRec_", StringComparison.Ordinal) => RecordBitset.ToRows(CollectedBits("OracleStone", table, player, data)),
        _ when table.StartsWith("StaticTreasureBoxDataRec_Envir_", StringComparison.Ordinal) => ChestRows(CollectedBits("Envir", table, player, data), []),
        _ when table.StartsWith("StaticTreasureBoxDataRec_", StringComparison.Ordinal) => ChestRows(CollectedBits("Common", table, player, data), UnlockedBits(table, player, data)),
        _ => VisionSystem.RecordRows(table, data, player) ?? [],
    };

    static IEnumerable<int> CollectedBits(string kind, string table, PlayerProfile player, GameDataManager? data) =>
        (player.Collected ?? []).Select(id => data?.World.Collectibles.GetValueOrDefault(id))
            .Where(c => c is not null && c.Kind == kind && table.EndsWith("_" + c.AreaId, StringComparison.Ordinal)).Select(c => c!.Index);

    /// <summary>Guarded chests without guards, open or not.</summary>
    static IEnumerable<int> UnlockedBits(string table, PlayerProfile player, GameDataManager? data) =>
        CollectedBits("Common", table, player, data).Concat(data is null ? [] : data.World.GuardedBy.Values
            .Where(c => table.EndsWith("_" + c.AreaId, StringComparison.Ordinal) && Systems.ExplorationSystem.IsUnlocked(player, c)).Select(c => c.Index));

    /// <summary>Column 1 says that a chest is open and column 2 that it is unlocked (client, RVA 0xA02E550).</summary>
    static List<RecordValue[]> ChestRows(IEnumerable<int> opened, IEnumerable<int> unlocked)
    {
        var none = new RecordValue(RecordType.Raw8, 0);
        var open = RecordBitset.ToRows(opened);
        var free = RecordBitset.ToRows(unlocked);
        return open.Concat(free).Select(r => r[0]).Distinct().Select(chunk => new[] { chunk, Of(open, chunk), Of(free, chunk) }).ToList();
        RecordValue Of(List<RecordValue[]> rows, RecordValue chunk) => rows.FirstOrDefault(r => r[0].Equals(chunk))?[1] ?? none;
    }

    /// <summary>Second 0x671: private spawn tables.</summary>
    public static byte[] BuildExtra(PlayerProfile player)
    {
        var s = new RecordStream();
        foreach (var t in RecordSchemas.Extra) s.Table(new RecordTable(t.Name, t.MaxRows, t.Columns, []));
        return s.ToArray();
    }
}
