using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Quests (F-160): the client reports objectives, the server checks them against the quest tables, completes the
/// quest, pays it and starts the next one. Messages follow the seven steps recorded on 27/12.
/// </summary>
internal static class QuestSystem
{
    public const int AcceptFn = 553, UpdateProgressFn = 740, SetTrackFn = 843, CancelTrackFn = 580, SubmitFn = 869, SaveTimeFn = 531, TakeItemFn = 623;
    const int ClientAcceptFn = 204, ClientCompletedFn = 261, ObjectCompletedFn = 381, ObjectLostFn = 382, ObjectUpdateFn = 383, ObjectBeginFn = 479, ClientSetTrackFn = 432, ClientSubmitFn = 455;
    const int OtherReason = 86;
    /// <summary>Quests that a chain can start in one go; a guard against loops in the tables.</summary>
    const int MaxChain = 32;

    /// <summary>The prologue that a new account skips (q1000xx and q1100xx, F-49).</summary>
    static bool IsPrologue(string id) => id.StartsWith("q1000", StringComparison.OrdinalIgnoreCase) || id.StartsWith("q1100", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDone(PlayerProfile player, string id) =>
        (player.TutorialSkipped && IsPrologue(id)) || (player.CompletedQuests ?? []).Contains(id, StringComparer.OrdinalIgnoreCase);

    public const string FirstQuest = "q100001";

    /// <summary>First login of an account that plays the prologue.</summary>
    public static PlayerProfile BeginStory(GameDataManager data, PlayerProfile player) =>
        player.TutorialSkipped || player.Sandbox || player.Quests is { Count: > 0 } || player.CompletedQuests is { Count: > 0 } ||
        !data.World.Quests.TryGetValue(FirstQuest, out var first) ? player
            : Start(player, first, []) with { TrackedQuest = first.Id };

    /// <summary>
    /// Where the story leaves the player: the location of the quest in progress, or of the last one finished that has it.
    /// Null for accounts without prologue. Only quests on the map where the player is count: the story moves between maps
    /// with its own transfers, and the quest that ends a map still names it (q1100841).
    /// </summary>
    public static string? Location(GameDataManager data, PlayerProfile player) =>
        player.TutorialSkipped || player.Sandbox ? null
            : (player.Quests ?? []).Select(q => q.QuestId).Concat((player.CompletedQuests ?? []).AsEnumerable().Reverse())
                .Select(id => data.World.Quests.GetValueOrDefault(id)).Where(q => q is { Main: true })
                .Select(q => q!.Location).FirstOrDefault(l => MapOf(player).Equals(l?.Map, StringComparison.OrdinalIgnoreCase))?.Transform;
    public const string BigWorld = "XL_map_bigworld_test";
    /// <summary>Map where the player is.</summary>
    public static string MapOf(PlayerProfile? player) => player?.Map ?? BigWorld;

    /// <summary>The player has entered a map: the server completes the objectives that only ask for that (q110071, q1100841).</summary>
    public static Outcome? Arrive(GameDataManager data, PlayerProfile player, Random random)
    {
        Outcome? all = null;
        foreach (var (quest, objective) in Pending(data, player, "ARRIVE").Where(p => p.Objective.Map.Equals(MapOf(player), StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var step = Progress(data, all?.Player ?? player, quest.Id, objective.Id, objective.Amount, add: false, random);
            if (step.Player is null) continue;
            all = all is null ? step : new Outcome(step.Player, $"{all.Description}; {step.Description}", [.. all.Messages, .. step.Messages]);
        }
        return all;
    }

    /// <summary>
    /// Where the player enters the world: the reload point of the quest in progress if it has one, or the last place where the
    /// player stood. An account without a saved place yet falls back to the last quest that has a location.
    /// </summary>
    public static string Entry(GameDataManager? data, PlayerProfile? player, string start)
    {
        if (player is null) return start;
        if (data is not null && Location(data, player with { CompletedQuests = [] }) is { } reload) return reload;
        return player.Transform != start ? player.Transform : (data is null ? null : Location(data, player)) ?? start;
    }

    /// <summary>Team lent by a quest in progress. The tables name the female protagonist; the male one takes the place of hers.</summary>
    public static TrialTeam? Trial(GameDataManager data, PlayerProfile player)
    {
        var team = data.World.Trials.GetValueOrDefault(CloneSystem.InHouse(player) ? CloneTables.HouseKind : TeachSystem.Of(player).Trial) ?? (player.Quests ?? []).Select(q => data.World.Quests.GetValueOrDefault(q.QuestId)?.TrialId ?? "")
            .Where(id => id.Length > 0).Select(id => data.World.Trials.GetValueOrDefault(id)).FirstOrDefault(t => t is not null);
        if (team is null || player.Sex is not 1 || data.Protagonists.Count < 2) return team;
        return team with { Characters = [.. team.Characters.Select(c => c.CharacterId == data.Protagonists[0] ? c with { CharacterId = data.Protagonists[1], Skills = Own(c.Skills) } : c)] };

        // Their abilities have the same names with the number of each one: GA_Female051_Skill, GA_Female046_Skill.
        Dictionary<string, int>? Own(Dictionary<string, int>? skills) => skills?.ToDictionary(s => s.Key.Replace("Female" + data.Protagonists[0][1..], "Female" + data.Protagonists[1][1..], StringComparison.OrdinalIgnoreCase), s => s.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Con_Wuchao of the game: the team cannot be changed only inside that level.</summary>
    static readonly Dictionary<string, string> EffectLevels = new(StringComparer.OrdinalIgnoreCase) { ["Buff_CantChangeplayer_WXY"] = "DLC_WuChao" };

    /// <summary>Effects of the quests in progress, with the quest that puts each one (F-281).</summary>
    public static IEnumerable<(string Quest, string Effect)> Effects(GameDataManager data, PlayerProfile player, string map) =>
        from active in player.Quests ?? []
        let quest = data.World.Quests.GetValueOrDefault(active.QuestId)
        where quest is not null
        from effect in quest.Effects
        where !EffectLevels.TryGetValue(effect, out string? level) || level.Equals(map, StringComparison.OrdinalIgnoreCase)
        select (quest.Id, effect);

    /// <summary>Objectives in progress of one type. An objective waits for those before it, unless any of them is enough.</summary>
    public static IEnumerable<(QuestInfo Quest, QuestObjective Objective)> Pending(GameDataManager data, PlayerProfile player, string type)
    {
        foreach (var active in player.Quests ?? [])
        {
            if (!data.World.Quests.TryGetValue(active.QuestId, out var quest)) continue;
            foreach (var objective in quest.Objectives)
            {
                if (active.Progress.GetValueOrDefault(objective.Id) >= objective.Amount) continue;
                if (objective.Type == type) yield return (quest, objective);
                if (quest.Ordered && !objective.Optional) break;
            }
        }
    }

    /// <summary>An objective that the server decides (KILL, CONVOY, SLEEP, ROLE_LEVEL) advances by <paramref name="amount"/>.</summary>
    public static Outcome? Report(GameDataManager data, PlayerProfile player, string type, int amount, Random random, string? questId = null, bool add = true, IReadOnlyList<string>? what = null)
    {
        var pending = Pending(data, player, type).Where(p => questId is null || p.Quest.Id.Equals(questId, StringComparison.OrdinalIgnoreCase))
            .Where(p => what is null || p.Objective.Accepts(what)).ToList();
        // Two groups of enemies at once (s120002): nothing here says which group each one was of, so they fill one step and then the other.
        if (add && what is null) pending = pending.DistinctBy(p => p.Quest.Id).ToList();
        if (pending.Count == 0) return null;
        var messages = new List<Outgoing>();
        var notes = new List<string>();
        bool steps = true;
        foreach (var (quest, objective) in pending)
        {
            var step = Progress(data, player, quest.Id, objective.Id, amount, add, random);
            if (step.Player is not { } after) continue;
            player = after;
            messages.AddRange(step.Messages);
            notes.Add(step.Description);
            steps &= step.Step;
        }
        return notes.Count == 0 ? null : new Outcome(player, string.Join("; ", notes), messages) { Step = steps };
    }

    /// <summary>Enemies that fell: each one moves one step of each mission, and only of the missions that can be asking for it (F-339).</summary>
    public static Outcome? Defeated(GameDataManager data, PlayerProfile player, IReadOnlyList<FallenEnemy> fallen, Random random)
    {
        var messages = new List<Outgoing>();
        var notes = new List<string>();
        bool steps = true;
        foreach (var enemy in fallen)
            foreach (var (quest, objective) in Pending(data, player, "KILL").Where(p => data.CanBe(enemy, p.Objective.Targets)).DistinctBy(p => p.Quest.Id).ToList())
            {
                var step = Progress(data, player, quest.Id, objective.Id, 1, true, random);
                if (step.Player is not { } after) continue;
                player = after;
                messages.AddRange(step.Messages);
                notes.Add(step.Description);
                steps &= step.Step;
            }
        return notes.Count == 0 ? null : new Outcome(player, string.Join("; ", notes), messages) { Step = steps };
    }

    /// <summary>
    /// Steps that wait for a sentence of the phone (CHAT_END, F-310). The official server raises them each time a sentence is read
    /// (HTGame.exe 0x84B6120), not only the last of a chat, and the client never reports them (0xA1758A0). A sentence read before
    /// its step counts too: the phone does not offer it again.
    /// </summary>
    public static Outcome FollowChats(GameDataManager data, Outcome outcome, Random random)
    {
        if (outcome.Player is not { } player || !Pending(data, player, "CHAT_END").Any()) return outcome;
        var messages = outcome.Messages.ToList();
        var notes = new List<string>();
        var seen = new HashSet<(string, string)>();
        for (bool more = true; more;)
        {
            more = false;
            foreach (var (quest, objective) in Pending(data, player, "CHAT_END").ToList())
            {
                if (objective.Targets.Count == 0 || !objective.Targets.Any(t => LikeabilitySystem.WasRead(data, player, t)) || !seen.Add((quest.Id, objective.Id))) continue;
                if (Progress(data, player, quest.Id, objective.Id, objective.Amount, add: false, random) is not { Player: { } after } step) continue;
                player = after;
                messages.AddRange(step.Messages);
                notes.Add(step.Description);
                more = true; // the quest that follows may wait for a sentence too
            }
        }
        return notes.Count == 0 ? outcome : outcome with { Player = player, Messages = messages, Description = string.Join("; ", notes.Prepend(outcome.Description).Where(n => n.Length > 0)) };
    }

    /// <summary>
    /// A step in progress asks to interact with this object (INTERACT, F-310). The client counts it by itself, but only when the object
    /// gets its "interaction finished" (HTGame.exe 0x8745B00).
    /// </summary>
    public static bool WaitsForInteraction(GameDataManager data, PlayerProfile player, string actor) =>
        Pending(data, player, "INTERACT").Any(p => p.Objective.Targets.Count == 0 || p.Objective.Targets.Any(t => actor.StartsWith(t, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Objectives of having an item (F-301): the game counts all that the bag has, also what was there when the quest began. With OnlyNew
    /// it adds up what comes in, or what is spent. Only the server does it, so the client never reports them.
    /// </summary>
    public static Outcome FollowItems(GameDataManager data, PlayerProfile before, Outcome outcome, Random random)
    {
        if (outcome.Player is not { } player || !Pending(data, player, "ITEM_BAG").Any()) return outcome;
        static long Has(PlayerProfile p, QuestObjective o) => (p.Items ?? []).Where(i => o.Targets.Contains(i.ItemId, StringComparer.OrdinalIgnoreCase)).Sum(i => i.Amount);
        var messages = outcome.Messages.ToList();
        var notes = new List<string>();
        var seen = new HashSet<(string, string)>();
        for (bool more = true; more;)
        {
            more = false;
            foreach (var (quest, objective) in Pending(data, player, "ITEM_BAG").ToList())
            {
                if (objective.Targets.Count == 0 || !seen.Add((quest.Id, objective.Id))) continue;
                bool add = objective.OnlyNew.Added;
                long change = Has(player, objective) - Has(before, objective);
                long amount = !add ? Has(player, objective) : objective.OnlyNew.Used ? -change : change;
                if (amount <= 0) continue;
                if (Progress(data, player, quest.Id, objective.Id, (int)Math.Min(amount, int.MaxValue), add, random) is not { Player: { } after } step) continue;
                player = after;
                messages.AddRange(step.Messages);
                notes.Add(step.Description);
                more = true; // the next objective, or the quest that follows
            }
        }
        return notes.Count == 0 ? outcome : outcome with { Player = player, Messages = messages, Description = string.Join("; ", notes.Prepend(outcome.Description).Where(n => n.Length > 0)) };
    }

    /// <summary>A talk of the story hands over a quest item (HTGame.exe 0xA181BE0 only asks for those, and only if the bag has them).</summary>
    static Outcome TakeItem(GameDataManager data, PlayerProfile player, string id, int amount)
    {
        if (!data.Progression.Items.TryGetValue(id, out var item) || item.Type != "QUEST") return Outcome.Refuse($"{id} is not a quest item");
        if (amount < 1 || RewardSystem.Spend(player, [new(id, amount)]) is not { } after) return Outcome.Refuse($"not enough {id}");
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, OtherReason);
        return new Outcome(after, $"{amount} x {id} handed over", messages);
    }

    const int DataLayerFn = 271;
    public const int LayerActive = 39, LayerInactive = 40, LayerLoaded = 41, LayerUnloaded = 42;
    public static StateRpc Layer(string name, int action) => new LayerRpc(DataLayerFn, name, action, w => w.HottaName(name, action));

    static bool Begun(PlayerProfile player, string id) => id is "None" or "" || Active(player, id) is not null || IsDone(player, id);
    static bool Exists(PlayerProfile player, QuestLayer layer) => Begun(player, layer.Begin) && !IsDone(player, layer.End);

    /// <summary>Map layers that the quests done so far have opened (login of an account in the prologue).</summary>
    public static IEnumerable<StateRpc> Layers(GameDataManager data, PlayerProfile player) =>
        data.World.Layers.Where(l => data.World.IsOn(l, MapOf(player))).GroupBy(l => l.Name).Select(g =>
        {
            var open = g.Where(l => Exists(player, l)).ToList();
            if (open.Any(l => l.Begin is not ("None" or ""))) return Layer(g.Key, open.All(l => l.OnlyLoad) ? LayerLoaded : LayerActive);
            // Present from the start of the story until its quest ends.
            return open.Count == 0 && g.Any(l => l.Begin is "None" or "") ? Layer(g.Key, LayerInactive) : null;
        }).OfType<StateRpc>();

    static PlayerQuest? Active(PlayerProfile player, string id) =>
        player.Quests?.FirstOrDefault(q => q.QuestId.Equals(id, StringComparison.OrdinalIgnoreCase));

    static bool CanStart(GameDataManager data, PlayerProfile player, QuestInfo quest) =>
        quest.Enabled && quest.Objectives.Count > 0 && player.RoleLevel >= quest.NeedLevel && Active(player, quest.Id) is null &&
        (quest.Loop || !IsDone(player, quest.Id)) &&
        Allowed(data, quest, p => IsDone(player, p));

    /// <summary>The earlier quests it asks for are finished.</summary>
    internal static bool Allowed(GameDataManager data, QuestInfo quest, Func<string, bool> done) =>
        quest.PreQuests.Count == 0 || (quest.AnyPreQuest ? quest.PreQuests.Any(done) : quest.PreQuests.All(p => done(p) || IsUnused(data, quest, p)));

    /// <summary>
    /// The main story names earlier quests that nothing leads to: q110027 asks for q1100251, which the official account
    /// never had, and it started all the same (F-164).
    /// </summary>
    static bool IsUnused(GameDataManager data, QuestInfo quest, string earlier) =>
        quest.Main && IsPrologue(quest.Id) && IsPrologue(earlier) && !data.World.Reachable.Contains(earlier);

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Random random)
    {
        if (channel != 4) return null;
        switch (function)
        {
            case AcceptFn:
            {
                if (!data.World.Quests.TryGetValue(args.Name(), out var quest)) return Outcome.Refuse("unknown quest");
                if (!CanStart(data, player, quest)) return Outcome.Refuse($"quest {quest.Id} is not available");
                var messages = new List<Outgoing>();
                return new Outcome(Start(player, quest, messages, data), $"quest {quest.Id} accepted", messages);
            }
            case SaveTimeFn:
            {
                // Part of the day, 0 to 1; the client sends it every minute and when the player rests. The login gives it back (F-345).
                string what = "";
                if (args.Left > 0)
                {
                    float time = args.Bool() ? BitConverter.Int32BitsToSingle(args.Raw.ReadInt32()) : 0;
                    if (!(time is >= 0 and <= 1)) return Outcome.Refuse($"time of day {time}");
                    player = player with { Events = EventSystem.Of(player) with { DayTime = time } };
                    what = FormattableString.Invariant($"time of day {time * 24:F2}");
                }
                if (Pending(data, player, "SLEEP").Any()) return Report(data, player, "SLEEP", 1, random);
                return new Outcome(player, what, []);
            }
            case SetTrackFn:
            {
                string id = args.Name();
                bool restoreMain = args.Bool();
                if (id == "None")
                {
                    // With nothing tracked the HUD asks every 3 s for the main quest (HTGame.exe RVA 0x9DF4D43, F-162).
                    string? main = !restoreMain ? null : player.Quests?.FirstOrDefault(q => data.World.Quests.GetValueOrDefault(q.QuestId)?.Main == true)?.QuestId;
                    if (restoreMain && main is null) return Outcome.Refuse("no main quest in progress");
                    return new Outcome(player with { TrackedQuest = main }, $"tracking {main ?? "nothing"}", [Track(main)]);
                }
                if (Active(player, id) is not { } quest) return Outcome.Refuse($"quest {id} is not in progress");
                return new Outcome(player with { TrackedQuest = quest.QuestId }, $"tracking {quest.QuestId}", [Track(quest.QuestId)]);
            }
            case TakeItemFn:
                return TakeItem(data, player, args.Name(), args.Int32());
            case CancelTrackFn:
                return new Outcome(player with { TrackedQuest = null }, "tracking nothing", [Track(null)]);
            case UpdateProgressFn:
                return Progress(data, player, args.Name(), args.Name(), args.Int32(), args.Bool(), random);
            case SubmitFn:
            {
                string id = args.Name();
                if (Active(player, id) is not { } active || !data.World.Quests.TryGetValue(id, out var quest)) return Outcome.Refuse($"quest {id} is not in progress");
                if (!IsFinished(quest, active)) return Outcome.Refuse($"quest {quest.Id} has objectives left");
                var messages = new List<Outgoing>();
                return Finish(data, player, quest, messages, random);
            }
            default: return null;
        }
    }

    internal static Outcome Progress(GameDataManager data, PlayerProfile player, string id, string objectiveId, int amount, bool add, Random random)
    {
        if (Active(player, id) is not { } active || !data.World.Quests.TryGetValue(id, out var quest)) return Outcome.Refuse($"quest {id} is not in progress");
        if (quest.Objectives.FirstOrDefault(o => o.Id.Equals(objectiveId, StringComparison.OrdinalIgnoreCase)) is not { } objective)
            return Outcome.Refuse($"quest {quest.Id} has no objective {objectiveId}");
        int before = active.Progress.GetValueOrDefault(objective.Id);
        int now = (int)Math.Clamp(add ? (long)before + amount : amount, 0, objective.Amount);
        // A value that is not added replaces the one before even if it is lower, as in the official server: the ring of a chase starts again
        // from zero each time its target appears, and it would stand still until it reached the old value (F-307).
        if (now == before) return Outcome.Refuse($"quest {quest.Id}: nothing new for objective {objective.Id}");

        var updated = active with { Progress = new Dictionary<string, int>(active.Progress) { [objective.Id] = now } };
        var after = player with { Quests = player.Quests!.Select(q => ReferenceEquals(q, active) ? updated : q).ToList() };
        var messages = new List<Outgoing> { new StateRpc(ObjectUpdateFn, w => w.Name(quest.Id).Name(objective.Id).Int32(now)) };
        if (now == objective.Amount) messages.Add(new StateRpc(ObjectCompletedFn, w => w.Name(quest.Id).Name(objective.Id)));
        else if (before == objective.Amount) messages.Add(new StateRpc(ObjectLostFn, w => w.Name(quest.Id).Name(objective.Id)));
        if (!IsFinished(quest, updated))
        {
            // ClientUpdateQuest: the next step begins. On its own the client only follows the first step pending when the quest starts
            // (HTGame.exe 0xA1759E0), so without this notice it shows the next one and never counts it (F-328, 40 of 40 official samples).
            if (now == objective.Amount && quest.Ordered && Current(quest, updated) is { } next && next != Current(quest, active))
                messages.Add(new StateRpc(ObjectBeginFn, w => w.Name(quest.Id).Name(next.Id)));
            if (now == objective.Amount && ArrivalOf(data, player, objective) is { } arrival) messages.Add(arrival);
            return new Outcome(after, $"quest {quest.Id} objective {objective.Id}: {now}/{objective.Amount}", messages) { Step = now < objective.Amount };
        }

        messages.Add(new StateRpc(ClientCompletedFn, w => w.Name(quest.Id)));
        return quest.NeedSubmit ? new Outcome(after, $"quest {quest.Id} ready to hand in", messages) : Finish(data, after, quest, messages, random);
    }

    /// <summary>
    /// The place written in a step that ends (290 steps, E-104). Nothing if the quest says that it is in another map: the position would be
    /// nowhere. The name of the order is "None", as in the transfers of the park, which the client accepts.
    /// </summary>
    static TransferOrder? ArrivalOf(GameDataManager data, PlayerProfile player, QuestObjective? step) =>
        step?.Arrival is not { } at || (at.Point.Level.Equals(BigWorld, StringComparison.OrdinalIgnoreCase) || data.World.Levels.ContainsKey(at.Point.Level)) && !at.Point.Level.Equals(MapOf(player), StringComparison.OrdinalIgnoreCase) ? null
            : new TransferOrder("None", at.LoadingType, at.Point with { Level = MapOf(player) });

    /// <summary>
    /// Who entered a closed map with a quest that had just begun, far from where the one before had to leave them: accounts that finished it
    /// before Mint sent that transfer, and whoever lost the connection in the middle. In the city everybody can walk there.
    /// </summary>
    internal static TransferOrder? Astray(GameDataManager data, PlayerProfile player)
    {
        const double far = 5000;
        if (MapOf(player) == BigWorld || player.Transform is not { Length: > 0 } transform) return null;
        foreach (var active in (player.Quests ?? []).Where(q => q.Progress.Values.All(v => v == 0)))
            foreach (string done in player.CompletedQuests ?? [])
                if (data.World.Quests.TryGetValue(done, out var before) && before.Next.Contains(active.QuestId, StringComparer.OrdinalIgnoreCase) &&
                    ArrivalOf(data, player, before.Objectives.LastOrDefault()) is { } order && FallingSystem.Distance(transform, order.Point.Transform) > far) return order;
        return null;
    }

    /// <summary>GM: completes and hands in a quest in progress, with its reward and what follows it.</summary>
    public static Outcome Skip(GameDataManager data, PlayerProfile player, string id, Random random)
    {
        if (Active(player, id) is null || !data.World.Quests.TryGetValue(id, out var quest)) return Outcome.Refuse($"la misión {id} no está en curso");
        var messages = new List<Outgoing>();
        foreach (var objective in quest.Objectives)
        {
            if (Active(player, id) is null) break;
            var step = Progress(data, player, quest.Id, objective.Id, objective.Amount, add: false, random);
            if (step.Player is not { } after) continue; // already done
            player = after;
            messages.AddRange(step.Messages);
        }
        var end = Active(player, id) is null ? new Outcome(player, "", messages) : Finish(data, player, quest, messages, random);
        // Completed from anywhere: without the name of the map, its place could be in the middle of nothing.
        return end with { Description = $"misión {quest.Id} completada", Messages = [.. end.Messages.Where(m => m is not TransferOrder { Id: "None" } || quest.Objectives.Any(o => o.Arrival?.Point.Level.Length > 0))] };
    }

    /// <summary>The step of an ordered quest that the client follows: the first one that is not complete.</summary>
    static QuestObjective? Current(QuestInfo quest, PlayerQuest active) =>
        quest.Objectives.FirstOrDefault(o => active.Progress.GetValueOrDefault(o.Id) < o.Amount);

    static bool IsFinished(QuestInfo quest, PlayerQuest active)
    {
        bool Done(QuestObjective o) => active.Progress.GetValueOrDefault(o.Id) >= o.Amount;
        return quest.AnyObjective ? quest.Objectives.Any(Done) : quest.Objectives.Where(o => !o.Optional).All(Done);
    }

    static Outcome Finish(GameDataManager data, PlayerProfile player, QuestInfo quest, List<Outgoing> messages, Random random)
    {
        bool tracked = quest.Id.Equals(player.TrackedQuest, StringComparison.OrdinalIgnoreCase);
        var after = player with
        {
            Quests = player.Quests!.Where(q => !q.QuestId.Equals(quest.Id, StringComparison.OrdinalIgnoreCase)).ToList(),
            CompletedQuests = IsDone(player, quest.Id) ? player.CompletedQuests : [.. player.CompletedQuests ?? [], quest.Id],
            TrackedQuest = tracked ? null : player.TrackedQuest,
        };
        if (tracked) messages.Add(Track(null));
        messages.Add(new StateRpc(ClientSubmitFn, w => w.Name(quest.Id)));
        // The three official transfers of this kind came right after the hand-in, with loading type 0.
        foreach (var objective in quest.Objectives.Where(o => o.TeleportId.Length > 0))
            if (TutorialSystem.Transfer(data, objective.TeleportId, 0) is { } order) messages.Add(order);
        if (ArrivalOf(data, player, quest.Objectives.LastOrDefault()) is { } arrival) messages.Add(arrival);

        string note = "";
        if (quest.AwardDropId.Length > 0)
        {
            if (RewardSystem.Resolve(data, quest.AwardDropId, player.RoleLevel, AppraisalSystem.Current(data, player), random) is { Count: > 0 } rewards)
            {
                var paid = RewardSystem.Apply(data, after, rewards);
                ExplorationSystem.AddRoleExp(data, messages, after, paid);
                ProgressionSystem.AddStacks(messages, after, paid, OtherReason, toast: !quest.ShowAward);
                if (quest.ShowAward) messages.Add(ProgressionSystem.Popup(rewards));
                after = paid;
            }
            else note = $" (reward {quest.AwardDropId} is not in the game tables)";
        }
        foreach (var layer in data.World.LayersByEnd[quest.Id].Where(l => data.World.IsOn(l, MapOf(player)) && Begun(player, l.Begin)).DistinctBy(l => l.Name))
            if (!data.World.Layers.Any(l => l.Name == layer.Name && Exists(after, l))) messages.Add(Layer(layer.Name, LayerInactive));
        if (data.TeleportPoints.TryGetValue(quest.UnlockTeleportId, out var point) && (after.Teleports ?? []).All(t => t.PointId != point.Id))
            after = after with { Teleports = [.. after.Teleports ?? [], new PlayerTeleport(point.Id)] };

        if (quest.AutoNext)
            foreach (string next in quest.Next)
                if (data.World.Quests.TryGetValue(next, out var following) && CanStart(data, after, following))
                {
                    after = Start(after, following, messages, data);
                    if (tracked && after.TrackedQuest is null)
                    {
                        after = after with { TrackedQuest = following.Id };
                        messages.Add(Track(following.Id));
                    }
                }
        return new Outcome(after, $"quest {quest.Id} completed{note}", messages);
    }

    static PlayerProfile Start(PlayerProfile player, QuestInfo quest, List<Outgoing> messages, GameDataManager? data = null)
    {
        messages.Add(Accepted(quest.Id));
        foreach (var layer in data?.World.LayersByBegin[quest.Id].Where(l => data.World.IsOn(l, MapOf(player)) && !IsDone(player, l.End)).DistinctBy(l => l.Name) ?? [])
            if (!data!.World.Layers.Any(l => l.Name == layer.Name && l.OnlyLoad == layer.OnlyLoad && Exists(player, l)))
                messages.Add(Layer(layer.Name, layer.OnlyLoad ? LayerLoaded : LayerActive));
        return player with { Quests = [.. player.Quests ?? [], new PlayerQuest(quest.Id, [], DateTimeOffset.UtcNow.ToUnixTimeSeconds())] };
    }

    /// <summary>
    /// A phone chat offers this quest: it is in progress or could be. A quest without requirements that follows another one
    /// (W106204, stage 4 of its chain) waits for it: the official accounts do not have its chat.
    /// </summary>
    public static bool IsOffered(GameDataManager data, PlayerProfile player, string id)
    {
        if (Active(player, id) is not null) return true;
        if (!data.World.Quests.TryGetValue(id, out var quest) || !CanStart(data, player, quest)) return false;
        return quest.PreQuests.Count > 0 || !data.World.Reachable.Contains(id) ||
            data.World.Quests.Values.Any(q => q.Next.Contains(id, StringComparer.OrdinalIgnoreCase) && IsDone(player, q.Id));
    }

    /// <summary>A phone chat gives a quest; nothing happens if the player cannot have it.</summary>
    public static PlayerProfile Accept(GameDataManager data, PlayerProfile player, string id, List<Outgoing> messages) =>
        data.World.Quests.TryGetValue(id, out var quest) && CanStart(data, player, quest) ? Start(player, quest, messages, data) : player;

    /// <summary>In progress or finished.</summary>
    public static bool HasBegun(PlayerProfile player, string id) => Active(player, id) is not null || IsDone(player, id);

    /// <summary>In progress and, if an objective is named, with that objective still to do.</summary>
    public static bool IsDoing(GameDataManager data, PlayerProfile player, string id, string? objective) =>
        Active(player, id) is { } quest && (objective is null || (data.World.Quests.TryGetValue(id, out var info) &&
            info.Objectives.FirstOrDefault(o => o.Id == objective) is { } goal && quest.Progress.GetValueOrDefault(objective) < goal.Amount));

    // Params: quest, online seconds of the account, objectives (none in the 8 official messages), true.
    /// <summary>ClientSetTrialCharacterType: the same constant byte in the three official messages.</summary>
    /// <summary>ETrialCharacterType: 1 for a story, 2 for the haunted house (its logic actor lends with that one, 0x8881550). The state is CHARACTER_CHANGING_START.</summary>
    public static StateRpc TrialNotice(string trialId) => new(433, w =>
    {
        w.Name(trialId);
        w.Raw.WriteBit(true);
        w.Raw.WriteBits(trialId == CloneTables.HouseKind ? 2ul : 1ul, 4);
        w.Raw.WriteBit(true);
        w.Raw.WriteBits(1, 3);
    });

    /// <summary>The same function when the own team comes back: no team, default type, state 1 (N2, second 951.23).</summary>
    public static StateRpc TrialEnded() => new(433, w => w.Raw.WriteBits(0x0C, 6));

    /// <summary>Shows a quest that another system keeps (taxi, deliveries): it is not saved.</summary>
    public static StateRpc ShowAccepted(string id) => Accepted(id);
    static StateRpc Accepted(string id) => new(ClientAcceptFn, w => w.Name(id).Int32(0).EmptyArray().Bool(true));
    /// <summary>Client_SetTimeOfDayNormalize, once at each login; 0 for an account that has saved none, as the official server does (F-345).</summary>
    /// <remarks>
    /// A quest that holds the clock moves it forward until its hour, and if it is already that hour the client goes around the whole day
    /// (0x8E58380, 0x8E63DA7). One step before it, the clock only takes that step (F-346).
    /// </remarks>
    public static StateRpc DayTime(PlayerProfile player, GameDataManager? data = null)
    {
        const float Day = 2400;
        float time = player.Events?.DayTime ?? (player.Likeability?.Hour ?? 0) / 24f;
        foreach (var quest in player.Quests ?? [])
            if (data?.World.Quests.GetValueOrDefault(quest.QuestId)?.Lock is { Speed: > 0 } held && time * Day - held.Hour is var past && past >= -0.5f && past <= 2 * held.Speed + 1)
            {
                time = Math.Max(0, held.Hour - held.Speed) / Day;
                break;
            }
        return new(187, w =>
        {
            w.Raw.WriteBit(time != 0);
            if (time != 0) w.Raw.WriteUInt32(BitConverter.SingleToUInt32Bits(time));
        });
    }

    static StateRpc Track(string? id) => new(ClientSetTrackFn, w => w.Name(id ?? "None").Bool(false));

    /// <summary>Starts a quest that another system gives (a tycoon level), if the account can have it.</summary>
    public static PlayerProfile StartNow(GameDataManager data, PlayerProfile player, string id, List<Outgoing> messages) =>
        data.World.Quests.TryGetValue(id, out var quest) && CanStart(data, player, quest) ? Start(player, quest, messages, data) : player;

    /// <summary>The trial that the account level asks for. The next ones name the earlier trial, which old accounts never had.</summary>
    public static PlayerProfile StartTrial(GameDataManager data, PlayerProfile player, List<Outgoing> messages) =>
        AppraisalSystem.PendingTrial(data, player) is { } trial && Active(player, trial.TrialQuest) is null && data.World.Quests.TryGetValue(trial.TrialQuest, out var quest)
            ? Start(player, quest, messages, data) : player;

    /// <summary>Starts every quest that follows a finished one and now has its level (new account, or after a level-up).</summary>
    public static PlayerProfile StartPending(GameDataManager data, PlayerProfile player, List<Outgoing> messages)
    {
        var followers = data.World.Quests.Values.Where(q => q.AutoNext && IsDone(player, q.Id)).SelectMany(q => q.Next)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        int started = 0;
        foreach (string id in followers)
            if (started < MaxChain && data.World.Quests.TryGetValue(id, out var quest) && !quest.Loop && CanStart(data, player, quest))
            {
                player = Start(player, quest, messages, data);
                started++;
            }
        return player;
    }

}
