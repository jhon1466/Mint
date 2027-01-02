using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.Gate;

namespace Mint.GameServer.Systems;

/// <summary>
/// Anomalies ("visions") of the big world: the 48 normal ones, the 13 advanced ones, their rewards, comments, radar,
/// souls and the counts for completed anomalies (F-273). The rules of the client are copied from its own functions:
/// state 1 locked, 2 waits, 3 active, 4 completed; the advanced ones 1 locked, 2 can be tried, 3 not cleared, 4 cleared.
/// </summary>
internal static class VisionSystem
{
    // Client to server, channel 4.
    public const int CommentFn = 607, EntryGameplayFn = 634, EntryRadarFn = 637, ExitGameplayFn = 659, ExitRadarFn = 661,
        SoulFn = 685, ReceiveAwardFn = 743;
    // Server to client, channel 4.
    public const int ActiveGameplayFn = 205, ActiveVisionFn = 206, AddSoulFn = 220, CompleteFn = 262, EntryRadarReplyFn = 285,
        ExitRadarReplyFn = 294, SoulReplyFn = 315;
    // Server to client, controller channel 3.
    public const int GetPockmonFn = 132;
    const int RewardReason = 86;

    /// <summary>The gameplay that the player entered with 634; 659 closes it.</summary>
    public sealed record GameplayState(string Id, Guid Session);

    static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    /// <summary>Anomalies that the client opens through a Pockmon actor. The names come from the level itself (F-273).</summary>
    static readonly (string Prefix, string Vision)[] Pockmons =
    [
        // Instances of BP_CommonPockmonActor_C before its class prefix: they differ only by their actor name.
        ("BP_CommonPockmonActor_C_UAID_CC28AA799B2A40F202_UAID_CC28AA799B2A7F0003_1173633953", "Vision_PillowDreams"),
        ("BP_CommonPockmonActor_C_071dcec3d4fc1ded_1", "Vision_BuildingDrawing_01"),
        ("BP_CommonPockmonActor_C_UAID_CC28AA799B2A3EAB02_1808572456", "Vision_ColorsMerge"),
        ("BP_CommonPockmonActor_C_UAID_CC28AA799B2A40F202_UAID_CC28AA799B2A51F202_1177902310", "Vision_ShadowChase"),
        ("BP_AnomalyDoor_PKMInteract_C", "Vision_TheDoor"),
        ("BP_Anomaly_Bus_PockmonActor_C", "Vision_BusStop"),
        ("Anomaly_ParallaxPuzzle_PockmonActor_C", "Vision_NiKanDao"),
        // The level kept an old name for its two mirrors: their class is BP_Mirror_HTPockmonActor_C, not their name (E-50).
        ("BP_HTPockmonActor_C_UAID_B082E23FEE726CF902_1377869477", "Vision_Mirror"),
        ("BP_HTPockmonActor_C_UAID_B082E23FEE722DF502_1720379163", "Vision_Mirror"),
        ("BP_Mirror_HTPockmonActor_C", "Vision_Mirror"),
        ("BP_HTPockmonActor_LiyuuqiBase_C", "Vision_LiyuuQi_01"),
        ("HT_PockmonActor_LiyuuQi_C", "Vision_LiyuuQi_01"),
        ("BP_PaperCastle_Pockmon_C", "Vision_PaperCastle01"),
        ("BP_RainLiyuuQi_Pockmon_C", "Vision_RainLiyuuQi01"),
        ("BP_SadBear_WithSoldier_Pockmon_C", "Vision_Sadbear_02"),
        ("Vision_Lamp_01_C", "Vision_Lamp_01"),
        ("Vision_RainMan_01_C", "Vision_RainMan_01"),
        ("Bp_Anomaly_RedFlowers_PockmonActor_C", "Vision_RedFlower"),
        ("Bp_ElevatorAnomaly_PockmonActor_C", "Vision_Elevator_01"),
        ("BP_ChasingDeer_Pockmon_C", "Vision_ChasingDeer"),
        ("BP_Projector_Time_Anomaly_C", "Vision_Projector_Time_01"),
        ("BP_Projector_Anomaly_C", "Vision_Projector_01"),
        ("BP_CWO_Pokemon_C", "Vision_ColorsWearOff"),
        ("BP_Peekaboo_Pokemon_C", "Vision_Peekaboo"),
        ("BP_School_Pokemon_C", "Vision_SchoolDoll"),
        ("BP_Hospital_Pokemon_C", "Vision_Hospital"),
        ("BP_Scaled_Pokemon_C", "Vision_Scaled"),
        ("BP_LSpookyPokemon_C", "Vision_SpookyHouse"),
        // The two Magic Box anomalies share their manager class: only the placed actor tells them apart (F-273).
        ("BP_MagicBox_Manager_Rise_C", "Vision_MagicBox_Cube_01"),
        ("BP_MagicBox_Manager_C_UAID_C87F540C37559A3C02_1215958971", "Vision_MagicBox_Cube_01"),
        ("BP_MagicBox_Manager_C_UAID_C87F540C37558F3C02_1789898404", "Vision_MagicBox_Tower_01"),
    ];

    public static string? PockmonOf(GameDataManager data, string actor)
    {
        foreach (var (prefix, vision) in Pockmons)
            if (actor.Equals(prefix, StringComparison.OrdinalIgnoreCase) || actor.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase))
                return data.Vision.Visions.Values.FirstOrDefault(v => Ids.Equals(v.PockmonId, vision))?.Id
                    ?? (data.Vision.Visions.ContainsKey(vision) ? vision : null);
        return null;
    }

    // --- state

    static long Ticks(DateTimeOffset now) => now.UtcTicks;

    static PlayerProfile With(PlayerProfile player, PlayerVisions visions) =>
        player with { Events = (player.Events ?? PlayerEvents.Empty) with { Visions = visions } };

    /// <summary>
    /// The anomalies of an account: the saved rows plus the ones that the game tables define and were never saved. An old
    /// account, without any row, gets the 48 rows the official login shows: active except those waiting for a quest (F-273).
    /// </summary>
    public static PlayerVisions Effective(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        var stored = player.Events?.Visions;
        var saved = (stored?.Rows ?? []).ToDictionary(r => r.Id, Ids);
        var rows = new List<PlayerVision>();
        foreach (var v in data.Vision.Visions.Values)
        {
            if (!saved.TryGetValue(v.Id, out var row))
            {
                int state = Closed(player, v) ? 1 : 3;
                row = new PlayerVision(v.Id, state, 0); // stable: an account without saved rows must not change its records by itself
            }
            else if (row.State == 1 && !Closed(player, v)) row = row with { State = 3 }; // saved while its quest was still to come
            else if (row.State == 2 && v.CompleteDays > 0 && row.Ticks > 0 && Ticks(now) - row.Ticks >= TimeSpan.FromDays(v.CompleteDays).Ticks)
                row = row with { State = 3, Ticks = Ticks(now) };
            rows.Add(row);
        }
        int completed = rows.Count(r => r.State == 4);
        var awards = new List<PlayerVisionAward>();
        foreach (var a in data.Vision.Awards)
        {
            var have = stored?.Awards?.FirstOrDefault(x => Ids.Equals(x.Id, a.Id));
            int state = have?.State == 2 ? 2 : completed >= a.Amount ? 1 : 0;
            awards.Add(new PlayerVisionAward(a.Id, state));
        }
        var advanced = EffectiveAdvanced(data, player, stored, rows, now);
        return new PlayerVisions(rows, stored?.Categories ?? [], awards, advanced, stored?.Souls ?? []);
    }

    /// <summary>
    /// Waiting for its quest. The only one is Vision_TuyaGuai_01 with B110011, and that quest is to defeat it: it is open from the
    /// moment the quest is accepted (deduced, no capture shows it), or it would have to be defeated twice.
    /// </summary>
    static bool Closed(PlayerProfile player, VisionInfo v) => v.QuestId.Length > 0 && !QuestSystem.IsDone(player, v.QuestId) &&
        player.Quests?.Any(q => Ids.Equals(q.QuestId, v.QuestId)) != true;

    static List<PlayerAdvVision> EffectiveAdvanced(GameDataManager data, PlayerProfile player, PlayerVisions? stored,
        IReadOnlyList<PlayerVision> rows, DateTimeOffset now)
    {
        var result = new List<PlayerAdvVision>();
        var saved = (stored?.Advanced ?? []).ToDictionary(r => r.Id, Ids);
        foreach (var adv in data.Vision.Advanced.Values)
        {
            int previous = 1;
            for (int level = 1; level <= adv.Difficulties; level++)
            {
                string id = Key(adv.Id, level);
                saved.TryGetValue(id, out var row);
                int state = row is { State: > 0 } ? row.State : 1;
                bool first = FirstOpen(data, player, adv, rows, now);
                bool unlocked = first && (level == 1 || previous == 4);
                if (state == 1 && unlocked) state = 2;
                result.Add(new PlayerAdvVision(id, state, row?.First ?? 0, row?.Best ?? 0, row?.Text ?? ""));
                previous = state;
            }
        }
        return result;
    }

    public static string Key(string advId, int level) => $"{advId.ToLowerInvariant()}_{level}";

    static bool FirstOpen(GameDataManager data, PlayerProfile player, AdvVisionInfo adv, IReadOnlyList<PlayerVision> rows, DateTimeOffset now)
    {
        foreach (var u in adv.Unlocks)
        {
            if (u.VisionId.Length > 0 && rows.FirstOrDefault(r => Ids.Equals(r.Id, u.VisionId)) is not { State: 4 } done) return false;
            if (u.VisionId.Length > 0 && u.CompleteDays > 0)
            {
                var row = rows.First(r => Ids.Equals(r.Id, u.VisionId));
                if (now.UtcTicks - row.Ticks < TimeSpan.FromDays(u.CompleteDays).Ticks) return false;
            }
            if (u.QuestId.Length > 0 && !QuestSystem.IsDone(player, u.QuestId)) return false;
            if (u.HunterLevel > 0 && player.RoleLevel < u.HunterLevel) return false;
        }
        return true;
    }

    static int CharacterLevel(PlayerProfile player) => (player.Characters ?? []).Count == 0 ? player.RoleLevel : player.Characters!.Max(c => c.Level);

    /// <summary>Null when the advanced anomaly can be tried; otherwise why not.</summary>
    public static string? AdvClosed(GameDataManager data, PlayerProfile player, string advId, int level, DateTimeOffset now)
    {
        if (!data.Vision.Advanced.TryGetValue(advId, out var adv)) return $"{advId} is not an advanced anomaly";
        if (level < 1 || level > adv.Difficulties) return $"{advId} has no difficulty {level}";
        var state = Effective(data, player, now);
        var row = state.Advanced.FirstOrDefault(r => Ids.Equals(r.Id, Key(advId, level)));
        if (row is null) return $"{advId} {level} has no row";
        if (row.State == 1) return $"{advId} {level} is locked";
        int least = adv.MinLevels.ElementAtOrDefault(level - 1);
        if (least > 0 && CharacterLevel(player) < least) return $"{advId} {level} needs character level {least}";
        if (level > 1 && state.Advanced.First(r => Ids.Equals(r.Id, Key(advId, level - 1))).State != 4) return $"{advId} {level} needs difficulty {level - 1} cleared";
        return null;
    }

    /// <summary>Cleared or not of an advanced anomaly, by its table id.</summary>
    public static bool IsCompleted(GameDataManager data, PlayerProfile player, string visionId, DateTimeOffset now) =>
        Effective(data, player, now).Rows.Any(r => Ids.Equals(r.Id, visionId) && r.State == 4);

    public static int CompletedCount(GameDataManager data, PlayerProfile player, DateTimeOffset now) =>
        Effective(data, player, now).Rows.Count(r => r.State == 4);

    /// <summary>Advanced clears for the tasks: one row per difficulty, with the ID of DT_AdvVision.</summary>
    public static int AdvancedWon(GameDataManager data, PlayerProfile player, IReadOnlyList<string> ids, int level, DateTimeOffset now)
    {
        var state = Effective(data, player, now);
        var wanted = ids.Count == 0 ? data.Vision.Advanced.Keys.ToList() : ids;
        return wanted.Count(id => data.Vision.Advanced.ContainsKey(id) &&
            state.Advanced.Any(r => Ids.Equals(r.Id, Key(id, level)) && r.State == 4));
    }

    // --- completing a normal anomaly

    /// <summary>A death of an enemy completes the anomalies whose spawner has that network GUID (F-273).</summary>
    public static Outcome? Defeated(GameDataManager data, PlayerProfile player, IReadOnlyList<FallenEnemy> fallen, DateTimeOffset now, Random random)
    {
        if (fallen.Count == 0) return null;
        var state = Effective(data, player, now);
        var matches = new List<string>();
        foreach (var v in data.Vision.Visions.Values)
        {
            if (v.Spawner.Length == 0 || v.Spawner.StartsWith("00000000-00000000-00000000-00000000", StringComparison.Ordinal)) continue;
            if (state.Rows.First(r => Ids.Equals(r.Id, v.Id)).State != 3) continue;
            string spawner = SpawnerHex(v.Spawner);
            if (fallen.Any(f => Ids.Equals(f.Spawner, spawner) && data.CanBe(f, v.MonsterTag.Length > 0 ? [v.MonsterTag] : []))) matches.Add(v.Id);
        }
        if (matches.Count == 0) return null;
        var messages = new List<Outgoing>();
        var current = player;
        var descriptions = new List<string>();
        foreach (string id in matches)
        {
            var step = Complete(data, current, id, "defeat", now, random);
            if (step.Player is null) { descriptions.Add(step.Description); continue; }
            current = step.Player;
            messages.AddRange(step.Messages);
            descriptions.Add(step.Description);
        }
        if (messages.Count == 0 && ReferenceEquals(current, player)) return Outcome.Refuse(string.Join("; ", descriptions));
        return new Outcome(current, string.Join("; ", descriptions), messages);
    }

    /// <summary>The network sends the four 32-bit parts of the GUID in little endian; the table writes them in order.</summary>
    internal static string SpawnerHex(string spawner)
    {
        string hex = spawner.Replace("-", "");
        if (hex.Length != 32) return hex.ToUpperInvariant();
        var word = new System.Text.StringBuilder(32);
        for (int g = 0; g < 4; g++)
            for (int b = 3; b >= 0; b--) word.Append(hex.Substring(g * 8 + b * 2, 2));
        return word.ToString().ToUpperInvariant();
    }

    /// <summary>An interaction with a Pockmon actor completes its anomaly. The answers never leave the client waiting.</summary>
    public static Outcome Interact(GameDataManager data, PlayerProfile player, string visionId, ActorRef? actor, int option,
        IReadOnlyList<Outgoing> confirmAndFinished, DateTimeOffset now, Random random)
    {
        var messages = new List<Outgoing>();
        if (actor is not null) messages.Add(new ActorReply(3, GetPockmonFn, actor, (w, guid) => w.Object(guid)));
        messages.AddRange(confirmAndFinished);
        if (option != 0) return new Outcome(player, $"{visionId}: interaction option {option} is not known, nothing paid", messages);
        var step = Complete(data, player, visionId, "interaction", now, random);
        if (step.Player is null) return new Outcome(player, step.Description, messages);
        messages.AddRange(step.Messages);
        return step with { Messages = messages };
    }

    /// <summary>A normal anomaly is completed once, only when it is active, and pays the drop of DT_Vision.</summary>
    public static Outcome Complete(GameDataManager data, PlayerProfile player, string visionId, string via, DateTimeOffset now, Random random)
    {
        if (!data.Vision.Visions.TryGetValue(visionId, out var vision)) return Outcome.Refuse($"{visionId} is not an anomaly");
        var state = Effective(data, player, now);
        var index = state.Rows.ToList().FindIndex(r => Ids.Equals(r.Id, visionId));
        if (index < 0) return Outcome.Refuse($"{visionId} has no record");
        var row = state.Rows[index];
        if (row.State == 4) return Outcome.Refuse($"{visionId} was already completed");
        if (row.State != 3) return Outcome.Refuse($"{visionId} is not active (state {row.State})");
        if (vision.DropId.Length == 0 || vision.DropId == "None") return Outcome.Refuse($"{visionId}: its reward {vision.DropId} is not in the game tables");
        if (RewardSystem.Resolve(data, vision.DropId, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { } rewards)
            return Outcome.Refuse($"{visionId}: reward {vision.DropId} is not in the game tables");
        var rows = state.Rows.ToList();
        rows[index] = row with { State = 4, Ticks = Ticks(now) };
        var saved = state with { Rows = rows };
        var before = player;
        var after = RewardSystem.Apply(data, player, rewards);
        var messages = new List<Outgoing> { new StateRpc(CompleteFn, w => w.Name(visionId)) };
        if (vision.SoulId.Length > 0 && data.Vision.Souls.TryGetValue(vision.SoulId, out var soul))
        {
            if (!saved.Souls!.Any(s => Ids.Equals(s.Id, soul.Id)))
                saved = saved with { Souls = [.. saved.Souls ?? [], new PlayerVisionSoul(soul.Id, false, Ticks(now))] };
            messages.Add(SoulDrop(soul));
        }
        after = With(after, saved);
        ExplorationSystem.AddRoleExp(data, messages, before, after);
        ProgressionSystem.AddStacks(messages, before, after, RewardReason);
        messages.Add(ProgressionSystem.Popup(rewards)); // E-145: without it nothing tells the player
        return new Outcome(after, $"{visionId} completed by {via}: {string.Join(", ", rewards.Select(r => $"{r.ItemId} x{r.Amount}"))}", messages);
    }

    static StateRpc SoulDrop(VisionSoulInfo soul) => new(AddSoulFn, w =>
    {
        w.Name(soul.Id);
        w.Raw.WriteBit(true); // FVector3d: presence and three doubles (as other vectors in the protocol)
        w.Raw.WriteUInt64(BitConverter.DoubleToUInt64Bits(soul.X));
        w.Raw.WriteUInt64(BitConverter.DoubleToUInt64Bits(soul.Y));
        w.Raw.WriteUInt64(BitConverter.DoubleToUInt64Bits(soul.Z));
    });

    // --- comments, rewards, radar, souls and gameplay

    /// <summary>Null: not a message of the anomalies.</summary>
    public static (Outcome Outcome, GameplayState? State)? Handle(GameDataManager data, PlayerProfile player, int channel, int function,
        RpcReader args, GameplayState? gameplay, DateTimeOffset now, Random random)
    {
        if (channel != 4) return null;
        switch (function)
        {
            case EntryRadarFn:
                return (new Outcome(player, "radar of anomalies on", [new StateRpc(EntryRadarReplyFn, _ => { })]), gameplay);
            case ExitRadarFn:
                return (new Outcome(player, "radar of anomalies off", [new StateRpc(ExitRadarReplyFn, _ => { })]), gameplay);
            case EntryGameplayFn:
            {
                string id = args.Name();
                if (!data.Vision.Entrances.ContainsKey(id)) return (Outcome.Refuse($"gameplay {id} is not in the tables"), gameplay);
                var next = new GameplayState(id, Guid.NewGuid());
                return (new Outcome(player, $"gameplay {id} entered", [ActiveGameplay(id, next.Session, fromEntranceOverlap: false)]), next);
            }
            case ExitGameplayFn:
            {
                int generation = args.Int32();
                string id = args.Name();
                if (gameplay is null || !Ids.Equals(gameplay.Id, id)) return (Outcome.Refuse($"gameplay {id} is not active"), gameplay);
                _ = generation;
                return (new Outcome(player, $"gameplay {id} left", [ActiveGameplay("None", gameplay.Session, fromEntranceOverlap: false)]), null);
            }
            case CommentFn:
                return (Comment(data, player, args, now), gameplay);
            case ReceiveAwardFn:
                return (ReceiveAward(data, player, args, now, random), gameplay);
            case SoulFn:
                return (TakeSoul(data, player, args, now), gameplay);
            default:
                return null;
        }
    }

    static StateRpc ActiveGameplay(string id, Guid session, bool fromEntranceOverlap) => new(ActiveGameplayFn, w =>
    {
        w.Name(id);
        w.Raw.WriteBit(true); // FGuid: presence and its sixteen bytes
        w.Raw.WriteBytes(session.ToByteArray());
        w.Bool(fromEntranceOverlap);
    });

    /// <summary>607: one comment for the archive of a category, only after one of its anomalies is completed.</summary>
    static Outcome Comment(GameDataManager data, PlayerProfile player, RpcReader args, DateTimeOffset now)
    {
        string id = args.Name();
        int wanted = args.Int32();
        var state = Effective(data, player, now);
        string category;
        if (data.Vision.Visions.TryGetValue(id, out var vision))
        {
            if (state.Rows.FirstOrDefault(r => Ids.Equals(r.Id, id))?.State != 4) return Outcome.Refuse($"{id} is not completed: no comment");
            category = vision.Category;
        }
        else if (data.Vision.Comments.ContainsKey(id))
        {
            category = id;
            if (!state.Rows.Any(r => r.State == 4 && data.Vision.Visions.TryGetValue(r.Id, out var v) && Ids.Equals(v.Category, category)))
                return Outcome.Refuse($"{category} has no completed anomaly: no comment");
        }
        else return Outcome.Refuse($"{id} is not an anomaly or a category");
        int count = data.Vision.Comments.GetValueOrDefault(category);
        if (wanted < 0 || wanted >= count) return Outcome.Refuse($"{category} has no comment {wanted}");
        var categories = state.Categories.ToList();
        int index = categories.FindIndex(c => Ids.Equals(c.Id, category));
        if (index >= 0 && categories[index].State == 2) return Outcome.Refuse($"{category} already has comment {categories[index].Comment}");
        var row = new PlayerVisionCategory(category, 2, wanted, Ticks(now));
        if (index >= 0) categories[index] = row; else categories.Add(row);
        var after = With(player, state with { Categories = categories });
        return new Outcome(after, $"{category}: comment {wanted} chosen", []);
    }

    /// <summary>743: a reward for a number of completed anomalies, once and only when the number is reached.</summary>
    static Outcome ReceiveAward(GameDataManager data, PlayerProfile player, RpcReader args, DateTimeOffset now, Random random)
    {
        string id = args.Name();
        var info = data.Vision.Awards.FirstOrDefault(a => Ids.Equals(a.Id, id));
        if (info is null) return Outcome.Refuse($"{id} is not a reward for anomalies");
        var state = Effective(data, player, now);
        var row = state.Awards.FirstOrDefault(a => Ids.Equals(a.Id, id));
        if (row is null) return Outcome.Refuse($"{id} has no record");
        if (row.State == 2) return Outcome.Refuse($"{id} was already taken");
        int completed = state.Rows.Count(r => r.State == 4);
        if (completed < info.Amount) return Outcome.Refuse($"{id} needs {info.Amount} completed anomalies; there are {completed}");
        if (info.DropId.Length == 0 || info.DropId == "None") return Outcome.Refuse($"{id}: its reward {info.DropId} is not in the game tables");
        if (RewardSystem.Resolve(data, info.DropId, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { } rewards)
            return Outcome.Refuse($"{id}: reward {info.DropId} is not in the game tables");
        var awards = state.Awards.Select(a => Ids.Equals(a.Id, id) ? a with { State = 2 } : a).ToList();
        var before = player;
        var after = With(RewardSystem.Apply(data, player, rewards), state with { Awards = awards });
        var messages = new List<Outgoing>();
        ExplorationSystem.AddRoleExp(data, messages, before, after);
        ProgressionSystem.AddStacks(messages, before, after, RewardReason);
        messages.Add(ProgressionSystem.Popup(rewards)); // E-145: without it nothing tells the player
        return new Outcome(after, $"{id}: reward for {completed} anomalies taken", messages);
    }

    /// <summary>685: takes the soul that an anomaly left, once.</summary>
    static Outcome TakeSoul(GameDataManager data, PlayerProfile player, RpcReader args, DateTimeOffset now)
    {
        string id = args.Name();
        if (!data.Vision.Souls.TryGetValue(id, out var soul)) return Outcome.Refuse($"{id} is not a soul of an anomaly");
        var state = Effective(data, player, now);
        var souls = state.Souls ?? [];
        int index = souls.ToList().FindIndex(s => Ids.Equals(s.Id, id));
        if (index < 0) return Outcome.Refuse($"{id} has not dropped");
        var row = souls[index];
        if (row.Claimed) return Outcome.Refuse($"{id} was already taken");
        var rewards = new List<RewardSystem.Reward>();
        if (soul.ItemId.Length > 0) rewards.Add(new(soul.ItemId, 1));
        if (soul.DropId.Length > 0 && RewardSystem.Resolve(data, soul.DropId, player.RoleLevel, AppraisalSystem.Current(data, player), Random.Shared) is { } drop)
            rewards.AddRange(drop);
        if (rewards.Count == 0) return Outcome.Refuse($"{id}: the tables give it no item");
        var left = souls.ToList();
        left[index] = row with { Claimed = true };
        var before = player;
        var after = With(RewardSystem.Apply(data, player, rewards), state with { Souls = left });
        var messages = new List<Outgoing> { new StateRpc(SoulReplyFn, w => w.Name(id)) };
        ExplorationSystem.AddRoleExp(data, messages, before, after);
        ProgressionSystem.AddStacks(messages, before, after, RewardReason);
        messages.Add(ProgressionSystem.Popup(rewards)); // E-145: without it nothing tells the player
        return new Outcome(after, $"{id} taken: {string.Join(", ", rewards.Select(r => $"{r.ItemId} x{r.Amount}"))}", messages);
    }

    // --- advanced anomalies

    /// <summary>Result of an advanced anomaly: win or loss, with the time in milliseconds.</summary>
    public static Outcome Advance(GameDataManager data, PlayerProfile player, string advId, int level, bool won, long elapsedMs, DateTimeOffset now)
    {
        var state = Effective(data, player, now);
        var list = state.Advanced.ToList();
        int index = list.FindIndex(r => Ids.Equals(r.Id, Key(advId, level)));
        if (index < 0) return Outcome.Refuse($"{advId} {level} has no advanced record");
        var row = list[index];
        if (won)
        {
            long best = row.Best <= 0 ? elapsedMs : Math.Min(row.Best, elapsedMs);
            bool first = row.State != 4;
            list[index] = row with { State = 4, Best = Math.Max(0, best), First = row.First };
            var after = With(player, state with { Advanced = list });
            return new Outcome(after, $"{advId} difficulty {level} {(first ? "cleared" : "cleared again")} in {elapsedMs} ms", []);
        }
        int next = row.State == 2 ? 3 : row.State;
        list[index] = row with { State = next };
        return new Outcome(With(player, state with { Advanced = list }), $"{advId} difficulty {level} not cleared (state {next})", []);
    }

    /// <summary>The player left, ran out of time or lost the connection: the attempt stays not cleared.</summary>
    public static PlayerProfile Abandon(GameDataManager data, PlayerProfile player, string advId, int level, DateTimeOffset now)
    {
        var state = Effective(data, player, now);
        var list = state.Advanced.ToList();
        int index = list.FindIndex(r => Ids.Equals(r.Id, Key(advId, level)));
        if (index < 0 || list[index].State is not (2 or 3)) return player;
        list[index] = list[index] with { State = 3 };
        return With(player, state with { Advanced = list });
    }

    /// <summary>The first-clear reward of DT_AdvVision, paid once when the client asks for it.</summary>
    public static Outcome AdvReward(GameDataManager data, PlayerProfile player, string advId, int level, DateTimeOffset now, Random random)
    {
        if (!data.Vision.Advanced.TryGetValue(advId, out var adv)) return Outcome.Refuse($"{advId} is not an advanced anomaly");
        if (level < 1 || level > adv.Difficulties) return Outcome.Refuse($"{advId} has no difficulty {level}");
        var state = Effective(data, player, now);
        var list = state.Advanced.ToList();
        int index = list.FindIndex(r => Ids.Equals(r.Id, Key(advId, level)));
        if (index < 0) return Outcome.Refuse($"{advId} {level} has no advanced record");
        var row = list[index];
        if (row.State != 4) return Outcome.Refuse($"{advId} {level} is not cleared");
        if (row.First != 0) return new Outcome(player, $"{advId} {level}: its first-clear reward was already taken", []);
        string drop = adv.ClearDrops.ElementAtOrDefault(level - 1) ?? "";
        if (drop.Length == 0 || drop == "None") return Outcome.Refuse($"{advId} {level}: no first-clear reward in the tables");
        if (RewardSystem.Resolve(data, drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { } rewards)
            return Outcome.Refuse($"{advId} {level}: reward {drop} is not in the game tables");
        list[index] = row with { First = 1 };
        var before = player;
        var after = With(RewardSystem.Apply(data, player, rewards), state with { Advanced = list });
        var messages = new List<Outgoing>();
        ExplorationSystem.AddRoleExp(data, messages, before, after);
        ProgressionSystem.AddStacks(messages, before, after, RewardReason);
        messages.Add(ProgressionSystem.Popup(rewards)); // E-145: without it nothing tells the player
        return new Outcome(after, $"{advId} {level}: first-clear reward {drop}: {string.Join(", ", rewards.Select(r => $"{r.ItemId} x{r.Amount}"))}", messages);
    }

    // --- records

    /// <summary>Rows of the five record tables of the anomalies, or null when the table is not one of them.</summary>
    public static List<RecordValue[]>? RecordRows(string table, GameDataManager? data, PlayerProfile player)
    {
        if (data is null) return null;
        PlayerVisions state() => Effective(data, player, DateTimeOffset.UtcNow);
        return table switch
        {
            "VisionDataRec" => state().Rows.Select(r => new[] { RecordValue.Wide(r.Id), r.State, RecordValue.Long(ServerTime.Local(r.Ticks)) }).ToList(),
            "VisionCategoryDataRec" => state().Categories.Select(c => new[] { RecordValue.Wide(c.Id), c.State, c.Comment, RecordValue.Long(ServerTime.Local(c.Ticks)) }).ToList(),
            "VisionDifficultyAwardRec" => state().Awards.Select(a => new[] { RecordValue.Wide(a.Id), a.State }).ToList(),
            "AdvVisionDataRec" => state().Advanced.Select(a => new[] { RecordValue.Wide(a.Id), a.State, a.First, RecordValue.Long(a.Best), RecordValue.Wide(a.Text) }).ToList(),
            "AdvVisionWaitUnlockRec" => [],
            _ => null,
        };
    }
}
