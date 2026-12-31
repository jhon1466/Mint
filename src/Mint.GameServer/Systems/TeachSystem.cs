using System.Collections.Concurrent;
using System.Collections.Immutable;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>A message whose arguments name an object of the game: the client learns its number with the first one.</summary>
internal sealed record ObjectRpc(int Function, string Package, string Object, Action<RpcWriter, ulong> Args) : Outgoing;

/// <summary>
/// Lessons to try a character (F-263). The client plays them: it shows the steps and reports most of what the player does. The
/// server lends the team, chooses the enemies and the effects, counts, and says when each step begins and ends. Everything here
/// follows the code of the official server that the game still has (AHTTeachCloneLogicActor, RVA 0x889D870 judge, 0x88BDD00 start
/// of a stage, 0x88A0F40 end); no capture has a lesson.
/// </summary>
internal static class TeachSystem
{
    /// <summary>Message of 721 (EOpActivityMsgId.GetTeachAward): the player accepts the reward that the page of the event offers.</summary>
    const int PageAward = 9;
    public const int AwardFn = 684, AwardReply = 469;
    // Messages of the client.
    const int Enter = 0x4C, Report = 0x53, SceneReady = 0x5C, SceneShown = 0x52, Begin = 0x4D, Reset = 0x51;
    // Messages of the server.
    const int SaveData = 0x55, Result = 0x57, Left = 0x58, StageBegins = 0x5A, Progress = 0x5B, StageEnds = 0x5C;
    const int Kind = 7, KindBits = 5, LoadingType = 4, AgainMs = 500, Custom = 8;
    /// <summary>Condition of an effect that Elyms does not get.</summary>
    public const string NotElyms = "TeachCloneCondition_Elyms_ExcludeElyms", Elyms = "1090";
    public const string ClearCooldowns = "Buff_ClearSkillCD_TA";
    public const string DataPackage = "/Script/HTGame", DataObject = "PlayerCloneData_Teach";
    const string LockHealth = "buff_Trial_LockHP100_BP", Main = "Buff_Guide_AddReactionEnergy";

    /// <summary>What the player did, as the server sees it.</summary>
    internal enum Act { Section, Next, End }

    /// <summary>Something that the world has to do with the characters.</summary>
    /// <param name="Kind">Charge, HP, Heterochrome, PlayerLogicFunction, Drop (an effect of the character itself) or MonsterHealth.</param>
    internal sealed record Order(string Kind, string Id = "", double Value = 0);

    /// <summary>A stage, or one of the parts of a stage, and what is left of it.</summary>
    internal sealed class Goal
    {
        public TeachStage Stage { get; }
        public int[] Left { get; private set; }
        public int Need { get; set; }
        public bool Started { get; set; }
        public bool Judged { get; set; } // finished by an event that ends all of it
        public double ReadyAt { get; set; } = double.MaxValue;
        public Goal?[] Parts { get; }
        readonly Dictionary<int, (long At, bool Client)> _last = [];

        public Goal(TeachStage stage)
        {
            Stage = stage;
            Left = Full();
            Need = stage.Need;
            Parts = [.. stage.Nested.Select(n => n is null ? null : new Goal(n))];
        }
        int[] Full() => Stage.Details.Count > 0 ? [.. Stage.Details.Select(d => d.Count)] : [.. Enumerable.Repeat(1, Stage.Slots)];
        public void Refill() => Left = Full();
        public int Total(int i) => Stage.Details.Count > 0 ? Stage.Details[i].Count : 1;

        public bool Done => Judged || (Parts.Length > 0 ? Parts.All(p => p is null || p.Done) : Stage.Need > 0 ? Need <= 0 : Left.All(l => l <= 0));
        public int Finished => Parts.Length > 0 ? Parts.Count(p => p is { Done: true }) : Stage.Need > 0 ? Math.Max(0, Stage.Need - Need) : Judged ? Left.Length : Left.Count(l => l <= 0);

        /// <summary>What the client shows: done of each detail, or all of them together.</summary>
        public List<int> Counts()
        {
            if (Parts.Length > 0) return [.. Parts.SelectMany(p => p?.Counts() ?? [])];
            if (Stage.Need > 0) return [Math.Max(0, Stage.Need - Need)];
            int[] done = [.. Left.Select((l, i) => Judged ? Total(i) : Total(i) - Math.Max(0, l))];
            return Stage.Independent ? [.. done] : [Stage.Details.Count > 1 ? done.Where((d, i) => d >= Total(i)).Count() : done.Sum()];
        }

        /// <summary>One more of a detail. False: it was done already, or the other side told the same thing.</summary>
        public bool Count(int i, long now, bool client)
        {
            if (Done || i < 0 || i >= Left.Length || Left[i] <= 0) return false;
            if (_last.TryGetValue(i, out var last) && last.Client != client && now - last.At < AgainMs) return false;
            _last[i] = (now, client);
            Left[i]--;
            if (Stage.Need == 0) return true;
            // Any of them is enough, as many times as it asks for.
            if (Left[i] > 0) return true;
            Left[i] = Total(i);
            Need--;
            return true;
        }
        public int FirstOpen => Array.FindIndex(Left, l => l > 0);
    }

    /// <summary>The lesson where the player is.</summary>
    internal sealed class Run(TeachLesson lesson, string clone, int activity)
    {
        public TeachLesson Lesson => lesson;
        /// <summary>Name that the client gave to the dungeon.</summary>
        public string Clone => clone;
        /// <summary>Event from whose page the player came; -1 from the guide.</summary>
        public int Activity => activity;
        public int Number { get; set; }
        public bool Arrived { get; set; }
        public int Index { get; set; } = -1;
        public Goal? Goal { get; set; }
        public bool Finished { get; set; }
        /// <summary>When the next stage begins; the client is still showing the end of this one.</summary>
        public double NextAt { get; set; } = double.MaxValue;
        public int Sent { get; set; }
        public string Group { get; set; } = "";
        public int Fallen { get; set; }
        /// <summary>Team before the one that the stage lent for a while.</summary>
        public string Before { get; set; } = "";
        public Dictionary<int, int> Progress { get; } = [];
        public HashSet<TeachEffect> Once { get; } = [];
        /// <summary>Effects that the characters must have now (packages), with the condition of each one.</summary>
        public ImmutableDictionary<string, string> Buffs { get; set; } = ImmutableDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase);
        public ConcurrentQueue<Order> Orders { get; } = [];
        public Dictionary<string, string> Sections { get; } = new(StringComparer.OrdinalIgnoreCase); // ability in use -> its section
        public List<(double At, int Stage, Goal Goal, int Detail)> Late { get; } = [];
        public bool Running => Goal is not null && !Finished;
        /// <summary>The enemies of the lessons do not lose health, except in the steps that ask to beat them.</summary>
        public bool Locked => !Finished && Goal?.Stage.Effects.Any(e => e is { Monster: true, Op: "Remove" } && e.Begins && e.Id.EndsWith(LockHealth, StringComparison.OrdinalIgnoreCase)) != true;
        /// <summary>The client finishes off an enemy at a moment of this step.</summary>
        public bool Executable => Goal is { } goal && goal.Parts.Append(goal).Any(g => g?.Stage.Effects.Any(e => e is { Monster: true, Op: "Remove", Time: Custom }) == true);
        /// <summary>Part of its health at which an enemy waits to be finished off, or 0.</summary>
        public double WaitingHealth => Active().Select(g => g.Stage.MonsterHealth).FirstOrDefault(h => h > 0);
        public bool Has(string name) => Buffs.Keys.Any(b => Short(b).Equals(name, StringComparison.OrdinalIgnoreCase));
        public bool FreeUltimate => Has("Buff_NoConsume_TA");
        public bool FreeSkills => Has(ClearCooldowns);
        public bool KeepsEnergy => Has("Buff_UltraSkillEnergyAdd");
        public bool KeepsRing => Has(Main);
        public bool BreaksBalance => Has("buff_Trial_UnbalDmgUp999_BP");

        /// <summary>The parts that can move now.</summary>
        public IEnumerable<Goal> Active()
        {
            if (Goal is not { } goal || Finished) yield break;
            if (goal.Parts.Length == 0) { if (!goal.Done) yield return goal; yield break; }
            foreach (var part in goal.Parts) if (part is { Started: true, Done: false }) yield return part;
        }
    }

    internal static string Short(string package) => package[(package.LastIndexOf('/') + 1)..];
    public static PlayerTeach Of(PlayerProfile player) => EventSystem.Of(player).Teach ?? PlayerTeach.Empty;
    static PlayerProfile With(PlayerProfile player, PlayerTeach teach) => player with { Events = EventSystem.Of(player) with { Teach = teach } };

    // --- messages

    static StateRpc Message(int type, params Wrapper[] values) => OpActivitySystem.HottaMessage(CloneSystem.MessageFn, type, values);

    static StateRpc State(Run? run) => Message(SaveData, new Wrapper(38, new Bytes().Text(run?.Clone ?? "None").Int(run?.Activity ?? -1).Byte((byte)(run is null ? 0 : Kind))
        .Text(run?.Lesson.Id ?? "None").Int(run is null ? 0 : 1).ToArray(), "FCloneSaveData"));

    internal static StateRpc StateProperty(Run run) => EventSystem.Property(("CurCloneSaveData", w =>
    {
        RpcWriter.RawName(w, run.Clone);
        w.WriteInt32(run.Activity);
        w.WriteBits(Kind, KindBits);
        RpcWriter.RawName(w, run.Lesson.Id);
        w.WriteBit(true);
    }));

    static StateRpc Finished(PlayerProfile player) => EventSystem.Property(("FinishedTrialTeachSaveData", w =>
    {
        w.WriteUInt16((ushort)Of(player).Finished.Count);
        foreach (string id in Of(player).Finished) RpcWriter.RawName(w, id);
    }));
    static StateRpc Claimed(PlayerProfile player) => EventSystem.Property(("TeachingAwardClaimedIndex", w => w.WriteInt32(Of(player).Claimed)));

    /// <summary>FPlayerCloneData with FPlayerCloneData_Teach inside: stage, state of each stage and what is done of it.</summary>
    static ObjectRpc Data(int type, Run run, long role, params Wrapper[] values) => new(CloneSystem.DataFn, DataPackage, DataObject, (w, guid) =>
    {
        var raw = w.Raw;
        OpActivitySystem.HottaMessage(CloneSystem.DataFn, type, values).Args(w);
        raw.WriteBit(true);
        raw.WriteUInt64(unchecked((ulong)role));
        raw.WriteBit(!run.Finished);
        raw.WriteInt32(0);
        raw.WriteUInt32(0);
        raw.WriteBit(run.Finished);
        raw.WriteBit(false);
        raw.WriteBit(true); // FInstancedStruct with content
        raw.WritePackedUInt64(guid);
        int stages = run.Lesson.Stages.Count, at = Math.Clamp(run.Index, 0, stages - 1);
        raw.WriteInt32(at);
        raw.WriteUInt16((ushort)stages);
        for (int i = 0; i < stages; i++)
        {
            raw.WriteInt32(i);
            raw.WriteBits(run.Finished || i < run.Index || i == run.Index && run.NextAt != double.MaxValue ? 2u : i == run.Index ? 1u : 0u, 2);
        }
        raw.WriteUInt16((ushort)stages);
        for (int i = 0; i < stages; i++)
        {
            raw.WriteInt32(i);
            raw.WriteInt32(run.Progress.GetValueOrDefault(i));
        }
        raw.WriteBit(false);
    });

    static Outgoing[] Enemies(uint[] guid, string group) =>
    [
        new ControllerRpc(CloneSystem.SpawnGroupFn, w =>
        {
            w.Raw.WriteBit(true);
            foreach (uint part in guid) w.Raw.WriteUInt32(part);
            w.Name(group).EmptyArray().Int32(0);
        }),
        CombatSystem.Order(guid),
    ];

    static TransferOrder ToStart() => new("CloneTransform", LoadingType, new TransferPoint(TeachTables.Map, TeachTables.Start));
    static StateRpc Tip(string text) => new(AppearanceSystem.MessageFn, w => w.Text(text).Default().Name("Common"));

    // --- entering and leaving

    public static bool IsLesson(GameDataManager data, IReadOnlyList<Wrapper> values) => values.Count > 3 && values[2].Number == Kind && data.Teach.Lessons.ContainsKey(values[3].Word);

    /// <summary>Null: not a message of the lessons.</summary>
    public static (Run? Run, Outcome Outcome)? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Run? run, long role, double clock, long ms, DateTimeOffset now, Random random)
    {
        if (channel != 4) return null;
        if (function == AwardFn) return (run, Award(data, player));
        if (function == OpActivitySystem.RequestFn) return (run, Claim(data, player, args, now));
        if (function == CloneSystem.ExitFn) return run is null && Of(player).Inside.Length == 0 ? null : (null, Exit(player, run));
        if (function != CloneSystem.RequestFn) return null;
        int start = args.Raw.Position;
        var (type, values) = args.HottaMessage();
        if (type == Enter ? !IsLesson(data, values) : run is null)
        {
            args.Raw.Position = start; // it belongs to the other dungeons
            return null;
        }
        if (type == Enter)
        {
            var lesson = data.Teach.Lessons[values[3].Word];
            if (Of(player).Inside.Length > 0 || CloneSystem.Of(player).Inside.Length > 0) return (run, Outcome.Refuse($"lesson {lesson.Id}: the player is in a dungeon"));
            if (!player.Sandbox && !EventSystem.Unlocked(data, player, "AdventureTeach") && (int)values[1].Number <= 0) return (run, Outcome.Refuse($"lesson {lesson.Id}: the lessons are not open yet"));
            var next = new Run(lesson, values[0].Word, (int)values[1].Number);
            var inside = With(player, Of(player) with { Inside = lesson.Id, Trial = lesson.Trial, Map = player.Map, Place = player.Transform });
            return (next, new Outcome(inside, $"into the lesson {lesson.Id}", [State(next), ToStart()]));
        }
        switch (type)
        {
            case SceneReady or SceneShown or Begin:
                return (run, run!.Goal is null && !run.Finished && (type != SceneShown || run.Arrived) ? Open(data, player, run, role, clock)! : new Outcome(player, $"lesson {run.Lesson.Id}: scene ready", []));
            case Reset: return (run, Again(player, run!));
            case Report: return (run, Told(data, player, run!, values, role, clock, ms, now, random));
            default: return (run, Outcome.Refuse($"lesson message {type:X} has no use in a lesson"));
        }
    }

    static Outcome Again(PlayerProfile player, Run run)
    {
        Clean(run);
        run.Number++;
        (run.Goal, run.Index, run.Finished, run.Arrived, run.NextAt, run.Sent, run.Group, run.Fallen, run.Before) = (null, -1, false, false, double.MaxValue, 0, "", 0, "");
        run.Progress.Clear();
        run.Once.Clear();
        return new Outcome(With(player, Of(player) with { Trial = run.Lesson.Trial }), $"lesson {run.Lesson.Id}: again", [State(run), ToStart()]);
    }

    static void Clean(Run run)
    {
        run.Buffs = run.Buffs.Clear();
        run.Orders.Clear();
        run.Sections.Clear();
        lock (run.Late) run.Late.Clear();
    }

    static Outcome Exit(PlayerProfile player, Run? run)
    {
        var teach = Of(player);
        if (run is not null) Clean(run);
        var messages = new List<Outgoing> { State(null), Message(Left, Wrapper.Name(run?.Clone ?? "None"), Wrapper.Enum(Kind)) };
        if (teach.Place is { } place) messages.Add(new TransferOrder("CloneTransform", LoadingType, new TransferPoint(teach.Map ?? QuestSystem.BigWorld, place)));
        return new Outcome(With(player, teach with { Inside = "", Trial = "", Map = null, Place = null }), $"out of the lesson {teach.Inside}", messages);
    }

    /// <summary>An account that was left inside a lesson comes back where it was before.</summary>
    public static PlayerProfile Out(PlayerProfile player)
    {
        var teach = Of(player);
        if (teach.Inside.Length == 0) return player;
        var outside = With(player, teach with { Inside = "", Trial = "", Map = null, Place = null });
        return teach.Place is { } place ? outside with { Map = teach.Map, Transform = place } : outside;
    }

    public static IReadOnlyList<Outgoing> Login(PlayerProfile player, Run? run)
    {
        var messages = new List<Outgoing>();
        if (run is not null) messages.Add(StateProperty(run));
        if (run is not null && Of(player).Trial is { Length: > 0 } trial) messages.Add(QuestSystem.TrialNotice(trial));
        if (Of(player).Finished.Count > 0) messages.Add(Finished(player));
        if (Of(player).Claimed > 0) messages.Add(Claimed(player));
        return messages;
    }

    // --- the stages

    /// <summary>The first stage. Null: the lesson has begun already.</summary>
    public static Outcome? Open(GameDataManager data, PlayerProfile player, Run run, long role, double clock)
    {
        if (run.Goal is not null || run.Finished) return null;
        var messages = new List<Outgoing>();
        run.Group = run.Lesson.Group;
        run.Fallen = 0;
        messages.AddRange(Enemies(TeachTables.Spawner, run.Group));
        player = StartStage(data, player, run, 0, role, clock, messages);
        return new Outcome(player, $"lesson {run.Lesson.Id}: begins", messages);
    }

    static PlayerProfile StartStage(GameDataManager data, PlayerProfile player, Run run, int index, long role, double clock, List<Outgoing> messages)
    {
        var stage = run.Lesson.Stages[index];
        run.Index = index;
        run.Goal = new Goal(stage) { Started = true };
        run.NextAt = double.MaxValue;
        run.Sent = 0;
        run.Before = "";
        lock (run.Late) run.Late.Clear();
        run.Progress[index] = 0;
        // The blocks of the lesson hold unless this stage lifts them.
        var lifted = stage.Effects.Where(e => e is { Kind: "GE", Op: "FillOrRemove" }).Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string block in run.Lesson.Blocks) run.Buffs = lifted.Contains(block) ? run.Buffs.Remove(block) : run.Buffs.SetItem(block, "");
        player = Apply(data, player, run, stage, 1, messages);
        for (int i = 0; i < run.Goal.Parts.Length; i++)
        {
            if (run.Goal.Parts[i] is not { } part) continue;
            part.Started = true;
            player = Apply(data, player, run, part.Stage, 1, messages);
            if (!stage.AllNest) break;
        }
        // This one gives back every use of the skill (RVA 0x88C53E0).
        foreach (var e in stage.Effects.Where(e => e is { Kind: "GA", Time: Custom })) run.Orders.Enqueue(new("Uses", e.Id));
        if (stage.Kind == "AttributeChange" && stage.Attribute == "Attribute_Heterochrome") run.Orders.Enqueue(new("Heterochrome", "", stage.Current));
        messages.Add(Data(StageBegins, run, role));
        return player;
    }

    static bool Allowed(GameDataManager data, PlayerProfile player, Run run, TeachEffect e) => e.If switch
    {
        "TeachCloneCondition_Elyms_ExecuteOnce" => run.Once.Add(e),
        _ => true, // ExcludeElyms is decided for each character
    };

    /// <param name="time">1: what a stage does when it begins. 2: when it ends, with what has to be undone.</param>
    static PlayerProfile Apply(GameDataManager data, PlayerProfile player, Run run, TeachStage stage, int time, List<Outgoing> messages)
    {
        if (time == 1 && stage.RecoverSteal && stage.Details.SelectMany(d => d.Abilities).FirstOrDefault(data.Steals.All.ContainsKey) is { } taken) run.Orders.Enqueue(new("Steal", taken));
        foreach (var e in stage.Effects)
        {
            bool undo = time == 2 && e.Undone;
            if (e.Client || e.Op == "FillOrRemove" || !undo && (e.Time & time) == 0 || !undo && !Allowed(data, player, run, e)) continue;
            switch (e.Kind)
            {
                case "GE" when !e.Monster:
                    if ((e.Op == "Add") != undo) run.Buffs = run.Buffs.SetItem(e.Id, e.If);
                    else if (run.Buffs.ContainsKey(e.Id)) run.Buffs = run.Buffs.Remove(e.Id);
                    else run.Orders.Enqueue(new("Drop", Short(e.Id)));
                    break;
                case "ChangeTrial":
                    string team = undo ? run.Before : e.Id;
                    if (team.Length == 0) break;
                    if (!undo && e.Undone) run.Before = Of(player).Trial;
                    player = Lend(data, player, team);
                    break;
                case "SpawnMonster" when e.Op == "Add" && e.Id.Length > 0: messages.AddRange(Spawn(run, e.Id)); break;
                case "Charge" or "HP" or "Heterochrome": run.Orders.Enqueue(new(e.Kind, e.If, e.Op == "Remove" ? 0 : e.Value)); break;
                case "PlayerLogicFunction": run.Orders.Enqueue(new(e.Kind, e.Id, e.Value)); break;
            }
        }
        return player;
    }

    static Outgoing[] Spawn(Run run, string group)
    {
        run.Group = group;
        run.Fallen = 0;
        return Enemies(TeachTables.Spawner, group);
    }

    static PlayerProfile Lend(GameDataManager data, PlayerProfile player, string team) =>
        data.World.Trials.ContainsKey(team) && !Of(player).Trial.Equals(team, StringComparison.OrdinalIgnoreCase) ? With(player, Of(player) with { Trial = team }) : player;

    /// <summary>Looks at the stage after something moved: parts that follow, progress, and its end.</summary>
    static PlayerProfile Judge(GameDataManager data, PlayerProfile player, Run run, long role, double clock, List<Outgoing> messages, DateTimeOffset now, Random random)
    {
        if (run.Goal is not { } goal || run.Finished || run.NextAt != double.MaxValue) return player;
        for (int i = 0; i < goal.Parts.Length; i++)
        {
            if (goal.Parts[i] is not { Started: true, Done: true } part || part.ReadyAt != double.MaxValue) continue;
            part.ReadyAt = clock + part.Stage.Wait;
            if (goal.Stage.EndNest) player = Apply(data, player, run, part.Stage, 2, messages);
        }
        int finished = goal.Finished, was = run.Sent;
        bool done = goal.Done;
        if (done)
        {
            // The client goes on with the next stage only when the last part had its time.
            double part = goal.Parts.Where(p => p is not null).Select(p => p!.ReadyAt).DefaultIfEmpty(clock).Max();
            run.NextAt = Math.Max(clock, part) + goal.Stage.Wait;
            messages.Add(Message(StageEnds));
        }
        run.Sent = finished;
        run.Progress[run.Index] = finished;
        if (finished != was || goal.Parts.Length > 0) messages.Add(Data(Progress, run, role, Wrapper.Int32(was), Wrapper.Ints(goal.Counts())));
        return player;
    }

    /// <summary>Whether <see cref="Tick"/> has something to do. It changes nothing.</summary>
    public static bool Due(Run run, double clock)
    {
        if (run.Goal is not { } goal || run.Finished) return false;
        if (run.NextAt != double.MaxValue) return run.NextAt <= clock;
        if (goal.Parts.Length == 0 && goal.Done) return true;
        lock (run.Late) if (run.Late.Any(l => l.At <= clock)) return true;
        return !goal.Stage.AllNest && goal.Parts.Zip(goal.Parts.Skip(1)).Any(p => p is { First: { Started: true, Done: true } f, Second: { Started: false } } && f.ReadyAt <= clock);
    }

    /// <summary>What only needs time to pass: details that count later, parts and stages that follow. Null: nothing yet.</summary>
    public static Outcome? Tick(GameDataManager data, PlayerProfile player, Run run, long role, double clock, long ms, DateTimeOffset now, Random random)
    {
        if (run.Goal is not { } goal || run.Finished) return null;
        var messages = new List<Outgoing>();
        var before = player;
        string note = "";
        List<(double At, int Stage, Goal Goal, int Detail)> due;
        lock (run.Late) due = [.. run.Late.Where(l => l.At <= clock)];
        foreach (var late in due)
        {
            lock (run.Late) run.Late.Remove(late);
            if (late.Stage == run.Index && late.Goal.Count(late.Detail, ms, client: false)) player = Judge(data, player, run, role, clock, messages, now, random);
        }
        if (run.NextAt == double.MaxValue && !goal.Stage.AllNest)
            for (int i = 0; i + 1 < goal.Parts.Length; i++)
                if (goal.Parts[i] is { Started: true, Done: true } part && part.ReadyAt <= clock && goal.Parts[i + 1] is { Started: false } next)
                {
                    next.Started = true;
                    player = Apply(data, player, run, next.Stage, 1, messages);
                    note = $"part {i + 2}";
                    break;
                }
        // A stage without anything to do ends by itself.
        if (goal.Parts.Length == 0 && goal.Done) player = Judge(data, player, run, role, clock, messages, now, random);
        if (run.NextAt <= clock)
        {
            if (!goal.Stage.EndNest) foreach (var part in goal.Parts) if (part is not null) player = Apply(data, player, run, part.Stage, 2, messages);
            player = Apply(data, player, run, goal.Stage, 2, messages);
            if (run.Index + 1 < run.Lesson.Stages.Count)
            {
                player = StartStage(data, player, run, run.Index + 1, role, clock, messages);
                note = $"stage {run.Index} of {run.Lesson.Stages.Count - 1} ({goal.Stage.Kind} -> {run.Goal!.Stage.Kind})";
            }
            else
            {
                var end = Finish(data, player, run, role, now, random);
                messages.AddRange(end.Messages);
                return new Outcome(end.Player, end.Description, messages);
            }
        }
        if (messages.Count == 0 && ReferenceEquals(before, player) && note.Length == 0) return null;
        return new Outcome(player, $"lesson {run.Lesson.Id}: {(note.Length > 0 ? note : "progress")}", messages);
    }

    static Outcome Finish(GameDataManager data, PlayerProfile player, Run run, long role, DateTimeOffset now, Random random)
    {
        run.Finished = true;
        run.NextAt = double.MaxValue;
        run.Buffs = run.Buffs.Clear();
        lock (run.Late) run.Late.Clear();
        var messages = new List<Outgoing> { Data(Result, run, role) };
        var teach = Of(player);
        string id = run.Lesson.Id;
        var after = player;
        if (!teach.Finished.Contains(id, StringComparer.OrdinalIgnoreCase))
        {
            after = With(after, teach with { Finished = [.. teach.Finished, id] });
            messages.Add(Finished(after));
        }
        string note = "";
        if (PageOf(data, after, now) is { } page && page.Characters.Contains(id, StringComparer.OrdinalIgnoreCase))
        {
            var own = Page(after, page.Id);
            bool paid = own.Paid!.Contains(id, StringComparer.OrdinalIgnoreCase);
            after = With(after, own with { Tried = [.. own.Tried!.Append(id).Distinct(StringComparer.OrdinalIgnoreCase)] });
            if (run.Activity > 0 && paid) messages.Add(Tip("TeachCloneGetTrialAwardFailed"));
            else if (run.Activity > 0 && data.Teach.Page.TryGetValue(id, out var award))
            {
                var given = Pay(data, after, own, id, award);
                after = given.Player!;
                messages.AddRange(given.Messages);
                note = "; reward of the event page";
            }
        }
        run.Group = run.Lesson.Loop;
        run.Fallen = 0;
        if (run.Group.Length > 0) messages.AddRange(Enemies(TeachTables.LoopSpawner, run.Group));
        return new Outcome(after, $"lesson {id}: finished{note}", messages);
    }

    // --- what the player does

    /// <summary>Report of the client: [part or stage, flag, detail, more].</summary>
    static Outcome Told(GameDataManager data, PlayerProfile player, Run run, IReadOnlyList<Wrapper> values, long role, double clock, long ms, DateTimeOffset now, Random random)
    {
        if (run.Goal is not { } goal || run.Finished) return new Outcome(player, $"lesson {run.Lesson.Id}: report out of time", []);
        int part = values.Count > 0 ? (int)values[0].Number : 0, detail = values.Count > 2 ? (int)values[2].Number : 0;
        string word = values.Skip(2).Select(v => v.Word).FirstOrDefault(w => w.Length > 0) ?? "";
        var target = part >= 0 && part < goal.Parts.Length && goal.Parts[part] is { Started: true, Done: false } nested ? nested
            : goal.Parts.Length == 0 ? goal : run.Active().FirstOrDefault();
        var messages = new List<Outgoing>();
        // Some steps change the team when a guide has been read: the report names that guide.
        if (word.Length > 0 && goal.Stage.Trials is { Count: > 0 } teams && Reads(goal.Stage, word) is { } team) player = Lend(data, player, teams[Math.Min(team, teams.Count - 1)]);
        if (target is not null && !Alone(target.Stage.Kind) && run.NextAt == double.MaxValue)
        {
            int at = detail >= 0 && detail < target.Left.Length && (target.Stage.Details.Count > 0 || target.Left[detail] > 0) ? detail : target.FirstOpen;
            // What the client does by itself in the middle of a step (energy of 1071).
            foreach (var e in target.Stage.Effects.Where(e => e is { Kind: "Charge", Time: Custom })) run.Orders.Enqueue(new(e.Kind, "", e.Value));
            if (target.Count(at, ms, client: true)) player = Judge(data, player, run, role, clock, messages, now, random);
        }
        return new Outcome(player, $"lesson {run.Lesson.Id}: stage {run.Index} reports {part}/{detail}{(word.Length > 0 ? " " + word : "")}", messages);
    }

    /// <summary>Stages that only the server judges.</summary>
    static bool Alone(string kind) => kind is "SimpleStage" or "TriggerReaction" or "Reaction_MonsterAllDead" or "Character_Xun_3_TriggerReaction" or "Reaction_Type1" or "Reaction_Type2";

    /// <summary>Which of its teams a stage lends after that guide, or null.</summary>
    static int? Reads(TeachStage stage, string guide)
    {
        int at = stage.Guides.ToList().FindIndex(g => g.Equals(guide, StringComparison.OrdinalIgnoreCase));
        return stage.Kind switch
        {
            "Reaction_Type2" => at is 0 or 1 ? at : null,
            "Reaction_Type1" or "Character_General_ReactionBeParry" => at >= 0 || stage.Guides.Count == 0 ? 0 : null,
            _ => null,
        };
    }

    static readonly HashSet<string> Watched = ["GaCount", "MultiGaCount", "Character_Xun_3_OtherGa", "Character_ChiiChan_3", "Character_ChiiChanUltraSkill2", "Character_Lacrimosa_MeleeForceGuide",
        "Character_Lacrimosa_UseStealAbility", "Character_Iroi_UltraSkill", "Character_Shinku_SkillRage", "Character_Shinku_UltraSkillRage", "Character_General_TriggerLinkTime",
        "Character_Radio_Skill", "Character_Radio_UltraSkillLTE", "Character_Radio_SelfQTE"];

    static bool Fits(IReadOnlyList<string> names, string name) => names.Count == 0 || names.Any(n => n.Equals("Default", StringComparison.OrdinalIgnoreCase) || n.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>An ability begins a section, goes on with the next one, or ends.</summary>
    public static Outcome? Used(GameDataManager data, PlayerProfile player, Run run, Act act, string ability, string section, long role, double clock, long ms, DateTimeOffset now, Random random)
    {
        if (!run.Running) return null;
        if (act == Act.End) { section = run.Sections.GetValueOrDefault(ability, ""); run.Sections.Remove(ability); }
        else run.Sections[ability] = section;
        if (run.NextAt != double.MaxValue) return null;
        bool moved = false;
        foreach (var goal in run.Active().Where(g => Watched.Contains(g.Stage.Kind)).ToList())
        {
            var stage = goal.Stage;
            for (int i = 0; i < stage.Details.Count; i++)
            {
                var d = stage.Details[i];
                bool when = act switch { Act.End => d.When == "End", Act.Next => d.When is "None" or "NoneAndTrigger", _ => d.When is "Trigger" or "None" or "NoneAndTrigger" };
                if (!when || !d.Abilities.Contains(ability, StringComparer.OrdinalIgnoreCase) || !Fits(d.Sections, section)) continue;
                if (d.Delay > 0) lock (run.Late) run.Late.Add((clock + d.Delay, run.Index, goal, i));
                else moved |= goal.Count(i, ms, client: false);
            }
            // A combo that is cut has to begin again.
            if (act == Act.End && stage.Period.Equals(ability, StringComparison.OrdinalIgnoreCase) && !goal.Done && goal.Left.Where((l, i) => l < goal.Total(i)).Any()) { goal.Refill(); moved = true; }
        }
        return moved ? Moved(data, player, run, $"{ability} {section}", role, clock, now, random) : null;
    }

    static Outcome Moved(GameDataManager data, PlayerProfile player, Run run, string what, long role, double clock, DateTimeOffset now, Random random)
    {
        var messages = new List<Outgoing>();
        player = Judge(data, player, run, role, clock, messages, now, random);
        return new Outcome(player, $"lesson {run.Lesson.Id}: {what} ({string.Join(",", run.Goal?.Counts() ?? [])})", messages);
    }

    /// <summary>An event that ends the steps of one kind.</summary>
    static Outcome? Happened(GameDataManager data, PlayerProfile player, Run run, Func<TeachStage, bool> which, string what, long role, double clock, DateTimeOffset now, Random random)
    {
        if (run.NextAt != double.MaxValue || run.Active().FirstOrDefault(g => which(g.Stage)) is not { } goal) return null;
        goal.Judged = true;
        return Moved(data, player, run, what, role, clock, now, random);
    }

    /// <summary>Two characters made a reaction (EReactionResultType).</summary>
    public static Outcome? Reacted(GameDataManager data, PlayerProfile player, Run run, int reaction, long role, double clock, DateTimeOffset now, Random random) => Happened(data, player, run,
        s => s.Kind is "TriggerReaction" or "Character_Xun_3_TriggerReaction" or "Reaction_Type1" or "Reaction_Type2" && (s.Reactions.Count == 0 || s.Reactions.Contains(0) || s.Reactions.Contains(reaction)),
        $"reaction {reaction}", role, clock, now, random);

    /// <summary>The ring gauge reached a value.</summary>
    public static Outcome? Filled(GameDataManager data, PlayerProfile player, Run run, float ring, long role, double clock, DateTimeOffset now, Random random) => Happened(data, player, run,
        s => s is { Kind: "AttributeChange", Attribute: "Attribute_Heterochrome" } && ring >= s.Target, "ring full", role, clock, now, random);

    /// <summary>An enemy lost its balance.</summary>
    public static Outcome? Broke(GameDataManager data, PlayerProfile player, Run run, long role, double clock, DateTimeOffset now, Random random) => Happened(data, player, run,
        s => s is { Kind: "AttributeChange", Attribute: "Attribute_Unbal" }, "balance lost", role, clock, now, random);

    public static Outcome? Changed(GameDataManager data, PlayerProfile player, Run run, long role, double clock, DateTimeOffset now, Random random) => Happened(data, player, run,
        s => s.Kind == "ChangeCharacter", "another character", role, clock, now, random);

    /// <summary>An effect that the server gives was given.</summary>
    public static Outcome? Given(GameDataManager data, PlayerProfile player, Run run, string effect, long role, double clock, long ms, DateTimeOffset now, Random random)
    {
        if (run.NextAt != double.MaxValue) return null;
        bool moved = false;
        foreach (var goal in run.Active().Where(g => g.Stage.Server).ToList())
            for (int i = 0; i < goal.Stage.Details.Count; i++)
                if (goal.Stage.Details[i].Effect.Equals(effect, StringComparison.OrdinalIgnoreCase)) moved |= goal.Count(i, ms, client: false);
        return moved ? Moved(data, player, run, effect, role, clock, now, random) : null;
    }

    /// <summary>What the enemies of the step give, or null if the step has nothing to do with it.</summary>
    public static StealTables.Steal? Stealable(Run run, StealTables tables) => run.Active().SelectMany(g => g.Stage.Details.SelectMany(d => d.Abilities).Prepend(g.Stage.Steal))
        .Select(name => tables.All.GetValueOrDefault(name)).FirstOrDefault(s => s is not null);

    /// <summary>The character took an ability of an enemy.</summary>
    public static Outcome? Stole(GameDataManager data, PlayerProfile player, Run run, string ability, long role, double clock, long ms, DateTimeOffset now, Random random)
    {
        if (run.NextAt != double.MaxValue || run.Active().FirstOrDefault(g => g.Stage.Kind == "StealGaCount" && g.Stage.Steal.Equals(ability, StringComparison.OrdinalIgnoreCase)) is not { } goal) return null;
        return goal.Count(goal.FirstOpen, ms, client: false) ? Moved(data, player, run, $"took {ability}", role, clock, now, random) : null;
    }

    /// <summary>Enemies that fell. When none is left the same group comes again, unless the stage was to beat them.</summary>
    public static Outcome? Defeated(GameDataManager data, PlayerProfile player, Run run, int count, long role, double clock, DateTimeOffset now, Random random)
    {
        run.Fallen += count;
        if (run.Fallen < Math.Max(1, data.Teach.Enemies.GetValueOrDefault(run.Group))) return null;
        run.Fallen = 0;
        if (run.Finished) return new Outcome(player, $"lesson {run.Lesson.Id}: more enemies", Enemies(TeachTables.LoopSpawner, run.Group));
        if (Happened(data, player, run, s => s.Kind == "Reaction_MonsterAllDead", "all enemies beaten", role, clock, now, random) is { } won) return won;
        return run.Goal is null || run.Goal.Stage.NoRespawn ? null : new Outcome(player, $"lesson {run.Lesson.Id}: the enemies come back", Enemies(TeachTables.Spawner, run.Group));
    }

    // --- rewards

    /// <summary>Rewards of the guide that can be taken.</summary>
    public static List<TeachAward> Ready(GameDataManager data, PlayerProfile player) => [.. data.Teach.Guide.Where(a => a.Index > Of(player).Claimed && Of(player).Finished.Count >= a.Count).OrderBy(a => a.Index)];

    static Outcome Pay(GameDataManager data, PlayerProfile player, PlayerTeach page, string id, IReadOnlyList<(string Id, int Amount)> award)
    {
        var noted = With(player, Of(player) with { Page = page.Page, Tried = [.. page.Tried!.Append(id).Distinct(StringComparer.OrdinalIgnoreCase)], Paid = [.. page.Paid!, id] });
        return EventSystem.Give(data, noted, noted, [.. award.Select(a => new RewardSystem.Reward(a.Id, a.Amount))], $"reward for trying {id}", _ => []);
    }

    /// <summary>
    /// Who had tried the character before, from the guide, gets the reward when the page asks for it (OpMonopolyLotteryMain_TeachAward).
    /// The message has the event and the character (0x84D2AD0).
    /// </summary>
    static Outcome Claim(GameDataManager data, PlayerProfile player, RpcReader args, DateTimeOffset now)
    {
        var (type, values) = args.HottaMessage();
        if (type != PageAward || values.Count < 2) return Outcome.Refuse($"event message {type}: there is nothing to claim");
        string id = values[1].Word;
        if (!OpActivitySystem.Offered(data, player, now).Any(e => e.Id == (int)values[0].Number) || PageOf(data, player, now) is not { } page || page.Id != (int)values[0].Number || !page.Characters.Contains(id, StringComparer.OrdinalIgnoreCase))
            return Outcome.Refuse($"event {values[0].Number}: {id} cannot be tried there");
        var own = Page(player, page.Id);
        if (!own.Tried!.Contains(id, StringComparer.OrdinalIgnoreCase)) return Outcome.Refuse($"event {page.Id}: {id} has not been tried");
        if (own.Paid!.Contains(id, StringComparer.OrdinalIgnoreCase)) return Outcome.Refuse($"event {page.Id}: the reward of {id} was given");
        return data.Teach.Page.TryGetValue(id, out var award) ? Pay(data, player, own, id, award) : Outcome.Refuse($"event {page.Id}: {id} has no reward");
    }

    static Outcome Award(GameDataManager data, PlayerProfile player)
    {
        if (Ready(data, player) is not { Count: > 0 } ready) return Outcome.Refuse("no reward of the lessons is ready");
        int last = ready[^1].Index;
        var noted = With(player, Of(player) with { Claimed = last });
        var items = ready.SelectMany(r => r.Items).GroupBy(i => i.Id, StringComparer.OrdinalIgnoreCase).Select(g => new RewardSystem.Reward(g.Key, g.Sum(i => i.Amount))).ToList();
        return EventSystem.Give(data, player, noted, items, $"rewards of {ready.Count} lessons", after => [Claimed(after), new StateRpc(AwardReply, w => w.Int32(last))]);
    }

    /// <summary>The page of the event that is running, with the characters that can be tried there.</summary>
    internal static (int Id, IReadOnlyList<string> Characters)? PageOf(GameDataManager data, PlayerProfile player, DateTimeOffset now) => OpActivitySystem.TrialPage(data, now) is { } page
        ? (page.Id, [.. page.Boards.SelectMany(b => data.Teach.Boards.GetValueOrDefault(b) ?? []).Distinct()]) : null;

    /// <summary>What was tried in that event: nothing if the lists belong to another one.</summary>
    public static PlayerTeach Page(PlayerProfile player, int id) => Of(player) is var own && own.Page == id ? own with { Tried = own.Tried ?? [], Paid = own.Paid ?? [] } : own with { Page = id, Tried = [], Paid = [] };
}
