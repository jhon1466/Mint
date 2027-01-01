using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>
/// Dungeons under the city and weekly bosses (F-253). The enemies live in the game: the server says which group comes out, counts
/// those that fall and pays. The checks and the reward follow the code of the official server that the game still has
/// (RVA 0x88871A0 reward, 0x8873E90 result, 0x887BE00 enemies); the moment of each step is deduced from what the client asks.
/// </summary>
internal static class CloneSystem
{
    public const int RequestFn = 613, ExitFn = 658, MessageFn = 255, DataFn = 256, SpawnGroupFn = 120;
    // Messages of the client.
    const int Enter = 0x4C, Start = 0x4D, FirstVisit = 0x4F, Award = 0x50, Reset = 0x51, SceneShown = 0x52, AwardWithoutFight = 0x54, Darkened = 0x5F;
    // Messages of the server.
    const int SaveData = 0x55, Left = 0x58, Result = 0x57, Sync = 0x6A, NextGroup = 0x6B;
    const int Reason = 0x16, KindBits = 5, LoadingType = 4;
    /// <summary>PlayerState.CloneReceiveAwardDatas: rewards taken this week.</summary>
    public const uint TakenHandle = 110;
    const string TransferId = "CloneTransform";
    static readonly string[] KindNames = ["Default", "Weekly_Clone", "AirCurtain_Clone", "Talent_Clone", "ArcDisk_Clone", "Trial_Clone", "Gold_Clone", "Trial_Player_Clone", "Abyss", "AdvVision",
        "MultiVision", "SingleVision", "RobBank", "BreakThrough_Clone",
        "WorldBoss_Display", "VehicleTrial", "DiyBossClone", "BidKing", "PropHunt", "Survival_Clone", "CanhongDatingClone", "Motorboat_Collect", "VolleyballPvp", CloneTables.HouseKind];

    /// <summary>DA_PukalandHauntedHouse: one zone for each side, the room of the count and the pool of tasks, of which two are drawn.</summary>
    internal static readonly string[] HouseZones = ["LeftGamePlay01", "RightGamePlay01"], HouseLayers = ["DL_Gameplay_Left_Random01", "DL_Gameplay_BossRoom_Random01", "DL_Gameplay_Right_Random01"],
        HouseTasks = ["SIDE1", "SIDE2", "SIDE3", "SIDE4", "SIDE5", "SIDE6", "SIDE7", "SIDE8", "SIDE9", "SIDE10", "SIDE12"];
    const int HouseTaskCount = 2;
    public static bool InHouse(PlayerProfile player) => Of(player).Inside.Equals(CloneTables.House, StringComparison.OrdinalIgnoreCase);

    internal enum Step { Entering, Fighting, Changing, Won, Lost }

    /// <summary>The dungeon where the player is. It outlives the connection: the weekly bosses are in a level of their own.</summary>
    internal sealed class Run(CloneInfo clone, CloneNode node)
    {
        public CloneInfo Clone => clone;
        public CloneNode Node => node;
        public Step Step { get; set; } = Step.Entering;
        public bool Second { get; set; }
        public int Fallen { get; set; }
        /// <summary>The player stands inside.</summary>
        public bool Arrived { get; set; }
        /// <summary>Attempt: each start over is another one.</summary>
        public int Number { get; set; }
        public double Ends { get; set; }
        public bool Paid { get; set; }
        public string Group => Second ? node.Second : node.Spawn;
        public bool House => clone.Kind == CloneTables.HouseKind;
        /// <summary>Vehicle of the test drive: the client makes it by itself on the track (0x86240C0).</summary>
        public string Vehicle { get; init; } = "";
        public bool Drive => clone.Kind == CloneTables.DriveKind;
        /// <summary>Places without an entrance in the tables: the player goes back to where they were.</summary>
        public bool Visit => House || Drive;
        /// <summary>Side tasks drawn for this visit to the haunted house.</summary>
        public IReadOnlyList<string> Tasks { get; set; } = [];
    }

    public static PlayerClones Of(PlayerProfile player) => EventSystem.Of(player).Clones ?? PlayerClones.Empty;
    static PlayerProfile With(PlayerProfile player, PlayerClones clones) => player with { Events = EventSystem.Of(player) with { Clones = clones } };
    public static PlayerProfile From(PlayerProfile player, string place) => With(player, Of(player) with { Back = place });
    static int KindOf(CloneInfo clone) => Array.IndexOf(KindNames, clone.Kind);

    /// <summary>Rewards taken this week of a kind that has a limit.</summary>
    public static int Taken(PlayerProfile player, string kind, DateTimeOffset now) =>
        Of(player).Week == ShopSystem.PeriodStart("Weekly", now) ? Of(player).Taken.GetValueOrDefault(kind) : 0;

    // --- messages

    static StateRpc Message(int type, params Wrapper[] values) => OpActivitySystem.HottaMessage(MessageFn, type, values);

    /// <summary>Where the player is: the client opens the dungeon with it (0x859F630; its last field takes four bytes).</summary>
    static StateRpc State(Run? run) => Message(SaveData, new Wrapper(38, new Bytes().Text(run?.Clone.Id ?? "None").Int(run?.Node.Level ?? -1).Byte((byte)(run is null ? 0 : KindOf(run.Clone)))
        .Text("None").Int(run is null ? 0 : 1).ToArray(), "FCloneSaveData"));

    /// <summary>The same as a property, for a level of its own: there the player state is new (official login format).</summary>
    internal static StateRpc StateProperty(Run run) => run.Drive
        ? EventSystem.Property(("CurCloneSaveData", w => WriteState(w, run)), ("VehicleTrialCloneUseVehicleID", w => RpcWriter.RawName(w, run.Vehicle)))
        : EventSystem.Property(("CurCloneSaveData", w => WriteState(w, run)));

    /// <summary>
    /// "Test drive" of a dealer or of the garage (F-340): the server's own function checks CanTryDrive and sends the player to CanTryDriveCloneID
    /// with the vehicle as one more value (0x7C64F0B, 0x85AF670). It asks for no ownership.
    /// </summary>
    public static (Run? Run, Outcome Outcome) TestDrive(GameDataManager data, PlayerProfile player, string vehicle, Run? run)
    {
        if (run is not null || Of(player).Inside.Length > 0) return (run, Outcome.Refuse($"test drive of {vehicle}: the player is in {run?.Clone.Id ?? Of(player).Inside}"));
        if (!data.Progression.TestDrives.TryGetValue(vehicle, out var drive) || !data.Clones.TryGet(drive.Clone, out var clone) || clone.Kind != CloneTables.DriveKind)
            return (run, Outcome.Refuse($"{vehicle} has no test drive"));
        var next = new Run(clone, new CloneNode(0, 0, "", 0, "", "")) { Vehicle = drive.Vehicle };
        return (next, new Outcome(With(player, Of(player) with { Inside = clone.Id }), $"test drive of {drive.Vehicle} in {clone.Id}", [State(next), .. Arena(data, clone, QuestSystem.LayerActive), ToStart(next)]));
    }
    internal static void WriteState(BitWriter w, Run? run)
    {
        void None() { w.WriteBit(true); w.WriteByte(0); } // NAME_None
        if (run is null) None(); else RpcWriter.RawName(w, run.Clone.Id);
        w.WriteInt32(run?.Node.Level ?? -1);
        w.WriteBits((ulong)(run is null ? 0 : KindOf(run.Clone)), KindBits);
        None();
        w.WriteBit(run is not null);
    }

    static StateRpc Beaten(PlayerProfile player) => EventSystem.Property(("CloneSystemChallengeSuccessIDs", w =>
    {
        w.WriteUInt16((ushort)Of(player).Beaten.Count);
        foreach (string id in Of(player).Beaten) RpcWriter.RawName(w, id);
    }));

    static StateField TakenField(PlayerProfile player, DateTimeOffset now) => new(TakenHandle, w =>
    {
        var taken = Of(player).Taken.Keys.Select(k => (Kind: Array.IndexOf(KindNames, k), Count: Taken(player, k, now))).Where(t => t.Kind >= 0 && t.Count > 0).ToList();
        w.WriteUInt16((ushort)taken.Count);
        uint field = 0;
        foreach (var (kind, count) in taken)
        {
            w.WritePackedUInt32(++field);
            w.WriteBits((ulong)kind, KindBits);
            w.WritePackedUInt32(++field);
            w.WriteInt32(count);
        }
        w.WritePackedUInt32(0);
    });

    /// <summary>FPlayerCloneData with an empty FInstancedStruct.</summary>
    static StateRpc Data(int type, Run run, long role, int enemies) => new(DataFn, w =>
    {
        var raw = w.Raw;
        OpActivitySystem.HottaMessage(DataFn, type).Args(w);
        raw.WriteBit(true);
        raw.WriteUInt64(unchecked((ulong)role));
        raw.WriteBit(run.Step is Step.Fighting or Step.Changing);
        raw.WriteInt32(enemies);
        raw.WriteUInt32(BitConverter.SingleToUInt32Bits((float)run.Ends));
        raw.WriteBit(run.Step == Step.Won);
        raw.WriteBit(run.Paid);
        raw.WriteBit(false);
        raw.WriteBit(false);
    });

    /// <summary>FPlayerCloneData with FPlayerCloneData_HauntedHouse inside: zones and side tasks.</summary>
    static ObjectRpc HouseData(Run run, long role) => new(DataFn, TeachSystem.DataPackage, "PlayerCloneData_HauntedHouse", (w, guid) =>
    {
        var raw = w.Raw;
        OpActivitySystem.HottaMessage(DataFn, Sync).Args(w);
        raw.WriteBit(true);
        raw.WriteUInt64(unchecked((ulong)role));
        raw.WriteBit(true);
        raw.WriteInt32(0);
        raw.WriteUInt32(0);
        raw.WriteBit(false);
        raw.WriteBit(false);
        raw.WriteBit(true); // FInstancedStruct with content
        raw.WritePackedUInt64(guid);
        raw.WriteUInt16((ushort)HouseZones.Length);
        foreach (string zone in HouseZones) { raw.WriteInt32(zone.Length + 1); raw.WriteBytes(System.Text.Encoding.ASCII.GetBytes(zone + "\0")); }
        raw.WriteUInt16((ushort)run.Tasks.Count);
        foreach (string task in run.Tasks) RpcWriter.RawName(raw, task);
        raw.WriteBit(false);
    });

    /// <summary>The groups of an advanced anomaly are in a table of pools, like those of the abyss, and go in the message for them.</summary>
    static Outgoing[] Enemies(Run run) =>
    [
        new ControllerRpc(run.Clone.Kind == CloneTables.AdvancedKind ? AbyssSystem.PoolFn : SpawnGroupFn, w =>
        {
            w.Raw.WriteBit(true);
            foreach (uint part in run.Clone.Guid) w.Raw.WriteUInt32(part);
            w.Name(run.Group).EmptyArray();
            if (run.Clone.Kind != CloneTables.AdvancedKind) w.Int32(0);
        }),
        CombatSystem.Order(run.Clone.Guid),
    ];

    /// <summary>The arena of an advanced anomaly, which the city only has while it is fought.</summary>
    static IEnumerable<Outgoing> Arena(GameDataManager data, CloneInfo clone, int action) =>
        clone.Kind == CloneTables.AdvancedKind && data.Vision.Advanced.TryGetValue(clone.Id, out var adv)
            && data.World.LayerNames.TryGetValue(data.Vision.SceneLayers.GetValueOrDefault(adv.Scenes.ElementAtOrDefault(0) ?? "", ""), out string? layer)
            ? [QuestSystem.Layer(layer, action)] : [];

    internal static StateRpc Tip(string text) => new(AppearanceSystem.MessageFn, w => w.Text(text).Default().Name("Common"));

    static TransferOrder ToStart(Run run) => new(TransferId, LoadingType, new TransferPoint(run.Clone.Map.Length == 0 ? QuestSystem.BigWorld : run.Clone.Map, run.Clone.Start));

    // --- entering and leaving

    static string? Closed(GameDataManager data, PlayerProfile player, CloneInfo clone)
    {
        if (player.Sandbox) return null;
        if (player.RoleLevel < clone.UnlockLevel) return $"{clone.Entrance} opens at level {clone.UnlockLevel}";
        if (clone.After.Length > 0 && !QuestSystem.IsDone(player, clone.After)) return $"{clone.Id} waits for the quest {clone.After}";
        if (clone.Quest.Length > 0 && player.Quests?.Any(q => q.QuestId.Equals(clone.Quest, StringComparison.OrdinalIgnoreCase)) != true) return $"{clone.Id} belongs to the quest {clone.Quest}, which is not in progress";
        return clone.Again || !Of(player).Beaten.Contains(clone.Id, StringComparer.OrdinalIgnoreCase) || clone.Quest.Length > 0 ? null : $"{clone.Id} can only be done once";
    }

    /// <summary>Null: not a message of the dungeons.</summary>
    public static (Run? Run, Outcome Outcome)? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Run? run, long role, double clock, DateTimeOffset now, Random random)
    {
        if (channel != 4) return null;
        if (function == ExitFn) return (null, Exit(data, player, run));
        if (function != RequestFn) return null;
        var (type, values) = args.HottaMessage();
        string Word(int i) => i < values.Count ? values[i].Word : "";
        int Value(int i) => i < values.Count ? (int)values[i].Number : 0;
        (Run?, Outcome)? No(string why) => (run, Outcome.Refuse($"dungeon message {type:X}: {why}"));
        switch (type)
        {
            case Enter:
            {
                CloneInfo? clone;
                if (!data.Clones.TryGet(Word(0), out clone) && !data.Vision.Dungeons.TryGetValue(Word(0), out clone))
                    return No($"{Word(0)} is not a dungeon for one player");
                if (clone.Kind == CloneTables.DriveKind) return TestDrive(data, player, Word(3), run);
                var node = clone.Kind == CloneTables.HouseKind ? new CloneNode(Value(1), 0, "", 0, "", "") : clone.Nodes.FirstOrDefault(n => n.Level == Value(1));
                if (node is null) return No($"{clone.Id} has no difficulty {Value(1)}");
                string? closed = clone.Kind == "AdvVision" ? VisionSystem.AdvClosed(data, player, clone.Id, node.Level, now) : Closed(data, player, clone);
                if (closed is { } why) return No(why);
                var next = new Run(clone, node);
                var inside = With(player, Of(player) with { Inside = clone.Id });
                return (next, new Outcome(inside, $"into {clone.Id}, difficulty {node.Level}", [State(next), .. Arena(data, clone, QuestSystem.LayerActive), ToStart(next)]));
            }
            case SceneShown when run is not null:
                return (run, run is { Step: Step.Entering, Arrived: true } ? Begin(player, data, run, role, clock)! : new Outcome(player, $"{run.Clone.Id}: scene ready", []));
            case Start when run is { Step: Step.Entering }: return (run, Begin(player, data, run, role, clock)!);
            case Start when run is not null: return (run, new Outcome(player, $"{run.Clone.Id}: already started", []));
            case Darkened when run is { Step: Step.Changing }: return (run, NextEnemies(player, data, run, role)!);
            case Award when run is not null: return (run, Pay(data, player, run, Value(0) != 0, role, now, random));
            case AwardWithoutFight: return (run, PayAgain(data, player, Word(0), Value(1), now, random));
            case Reset when run is not null: return (run, Restart(player, run));
            case FirstVisit: return No($"{Word(0)} gives nothing for finding it"); // no entrance has a reward in the tables
            default: return No(run is null ? "the player is in no dungeon" : "it needs other players");
        }
    }

    static Outcome Restart(PlayerProfile player, Run run)
    {
        run.Step = Step.Entering;
        (run.Second, run.Paid, run.Arrived, run.Fallen) = (false, false, false, 0);
        run.Number++;
        return new Outcome(player, $"{run.Clone.Id}: again", [State(run), ToStart(run)]);
    }

    static Outcome Exit(GameDataManager data, PlayerProfile player, Run? run)
    {
        string id = run?.Clone.Id ?? Of(player).Inside;
        CloneInfo? clone;
        if (id.Length == 0 || (!data.Clones.TryGet(id, out clone) && !data.Vision.Dungeons.TryGetValue(id, out clone)))
            return Outcome.Refuse("the player is in no dungeon");
        var outside = With(player, Of(player) with { Inside = "" });
        if (run is { Clone.Kind: "AdvVision", Step: not Step.Won }) outside = VisionSystem.Abandon(data, outside, run.Clone.Id, run.Node.Level, DateTimeOffset.UtcNow);
        var messages = new List<Outgoing> { State(null), Message(Left, Wrapper.Name(clone.Id), Wrapper.Enum(KindOf(clone))) };
        messages.AddRange(Arena(data, clone, QuestSystem.LayerUnloaded));
        if (clone.Kind == CloneTables.HouseKind)
        {
            if (Of(player).Back is { } back) messages.Add(new TransferOrder(TransferId, LoadingType, new TransferPoint(QuestSystem.BigWorld, back)));
            var tidy = PukalandSystem.Leave(data, With(outside, Of(outside) with { Back = null }));
            outside = tidy.Player!;
            messages.InsertRange(0, tidy.Messages);
        }
        if (clone.Kind == CloneTables.DriveKind && Of(player).Back is { } street)
        {
            messages.Add(new TransferOrder(TransferId, LoadingType, new TransferPoint(QuestSystem.BigWorld, street)));
            outside = With(outside, Of(outside) with { Back = null });
        }
        if (!messages.Any(m => m is TransferOrder) && TutorialSystem.Transfer(data, clone.Exit, LoadingType) is { } way) messages.Add(way);
        return new Outcome(outside, $"out of {clone.Id}", messages);
    }

    /// <summary>An account that was left inside a dungeon comes back at its entrance.</summary>
    public static PlayerProfile Out(GameDataManager data, PlayerProfile player)
    {
        if (Of(player).Inside is not { Length: > 0 } id) return player;
        var outside = With(player, Of(player) with { Inside = "", Back = null });
        if (InHouse(player) && Of(player).Back is { } back) return PukalandSystem.Leave(data, outside with { Map = null, Transform = back }).Player!;
        if (data.Clones.TryGet(id, out var track) && track.Kind == CloneTables.DriveKind && Of(player).Back is { } street) return outside with { Map = null, Transform = street };
        return (data.Clones.TryGet(id, out var clone) || data.Vision.Dungeons.TryGetValue(id, out clone)) && data.World.Transfers.TryGetValue(clone.Exit, out var door)
            ? outside with { Map = door.Level.Equals(QuestSystem.BigWorld, StringComparison.OrdinalIgnoreCase) ? null : door.Level, Transform = door.Transform } : outside;
    }

    public static IReadOnlyList<Outgoing> Login(PlayerProfile player, Run? run, DateTimeOffset now)
    {
        var messages = new List<Outgoing>();
        if (run is not null) messages.Add(StateProperty(run));
        if (Of(player).Beaten.Count > 0) messages.Add(Beaten(player));
        if (Of(player).Taken.Keys.Any(k => Taken(player, k, now) > 0)) messages.Add(TakenField(player, now));
        return messages;
    }

    // --- the fight

    /// <summary>The enemies come out. Null: they are out already.</summary>
    public static Outcome? Begin(PlayerProfile player, GameDataManager data, Run run, long role, double clock)
    {
        if (run.Step != Step.Entering) return null;
        run.Step = Step.Fighting;
        run.Ends = clock + run.Node.Seconds;
        if (run.House)
        {
            run.Tasks = [.. HouseTasks.OrderBy(_ => Random.Shared.Next()).Take(HouseTaskCount)];
            return new Outcome(player, $"{run.Clone.Id}: {string.Join(", ", run.Tasks)}",
                [HouseData(run, role), .. HouseLayers.Where(data.World.LayerNames.ContainsKey).Select(l => QuestSystem.Layer(data.World.LayerNames[l], QuestSystem.LayerActive))]);
        }
        if (run.Drive) return new Outcome(player, $"{run.Clone.Id}: {run.Vehicle} on the track", []);
        int enemies = data.Clones.Enemies.GetValueOrDefault(run.Group);
        return new Outcome(player, $"{run.Clone.Id}: {enemies} enemies ({run.Group})", [Data(Sync, run, role, enemies), .. Enemies(run)]);
    }

    /// <summary>The second form of a boss, once the screen is dark.</summary>
    public static Outcome? NextEnemies(PlayerProfile player, GameDataManager data, Run run, long role)
    {
        if (run.Step != Step.Changing) return null;
        run.Step = Step.Fighting;
        (run.Second, run.Fallen) = (true, 0);
        return new Outcome(player, $"{run.Clone.Id}: second form ({run.Group})", [Data(Sync, run, role, data.Clones.Enemies.GetValueOrDefault(run.Group)), .. Enemies(run)]);
    }

    internal const string Wins = "Clone:";
    /// <summary>Times that a kind of dungeon, or some of them, were won.</summary>
    public static long Won(PlayerProfile player, string kind, IReadOnlyList<string> ids) =>
        ids.Count == 0 ? TycoonSystem.Count(player, Wins + kind) : ids.Sum(id => TycoonSystem.Count(player, Wins + id));

    /// <summary>Enemies that fell. Null: the group is not finished.</summary>
    public static Outcome? Defeated(GameDataManager data, PlayerProfile player, Run run, int count, long role, double clock, Random random)
    {
        if (run.Visit) return null; // the ghosts of the house only run away, and a track has no enemies
        if (run.Step != Step.Fighting) return null;
        run.Fallen += count;
        int enemies = data.Clones.Enemies.GetValueOrDefault(run.Group);
        if (run.Fallen < enemies) return null;
        if (!run.Second && run.Node.Second.Length > 0)
        {
            run.Step = Step.Changing;
            return new Outcome(player, $"{run.Clone.Id}: first form beaten", [Data(NextGroup, run, role, enemies)]);
        }
        bool intime = clock <= run.Ends;
        run.Step = intime ? Step.Won : Step.Lost;
        double left = run.Ends - clock;
        var messages = new List<Outgoing> { Data(Result, run, role, enemies) };
        var after = player;
        if (run.Clone.Kind == "AdvVision")
        {
            var advanced = VisionSystem.Advance(data, after, run.Clone.Id, run.Node.Level, intime, (long)Math.Max(0, (run.Node.Seconds - left) * 1000), DateTimeOffset.UtcNow);
            if (advanced.Player is not null) after = advanced.Player;
            messages.AddRange(advanced.Messages);
        }
        if (!intime) return new Outcome(after, $"{run.Clone.Id}: too late", messages);
        if (!Of(after).Beaten.Contains(run.Clone.Id, StringComparer.OrdinalIgnoreCase))
        {
            after = With(after, Of(after) with { Beaten = [.. Of(after).Beaten, run.Clone.Id] });
            messages.Add(Beaten(after));
        }
        after = TycoonSystem.Add(TycoonSystem.Add(after, Wins + run.Clone.Kind), Wins + run.Clone.Id);
        string counted = "";
        if (QuestSystem.Report(data, after, "CLONE_COMPLETED", 1, random, what: [run.Clone.Id]) is { Player: { } reported } quest)
        {
            after = reported;
            messages.AddRange(quest.Messages);
            counted = "; " + quest.Description;
        }
        return new Outcome(after, FormattableString.Invariant($"{run.Clone.Id}, difficulty {run.Node.Level}: won in {run.Node.Seconds - left:F0} s{counted}"), messages);
    }

    // --- rewards

    static Outcome Pay(GameDataManager data, PlayerProfile player, Run run, bool twice, long role, DateTimeOffset now, Random random)
    {
        if (run.Step != Step.Won || run.Paid) return Outcome.Refuse($"{run.Clone.Id}: {(run.Paid ? "the reward is taken" : "it is not beaten")}");
        var paid = Reward(data, player, run.Clone, run.Node, twice && run.Clone.Double, now, random);
        if (run.Clone.Kind == "AdvVision")
        {
            if (paid.Player is null) return paid;
            run.Paid = true;
            return paid with { Messages = [.. paid.Messages, Data(Sync, run, role, data.Clones.Enemies.GetValueOrDefault(run.Group))] };
        }
        if (ReferenceEquals(paid.Player, player) || paid.Player is null) return paid;
        run.Paid = true;
        return paid with { Messages = [.. paid.Messages, Data(Sync, run, role, data.Clones.Enemies.GetValueOrDefault(run.Group))] };
    }

    /// <summary>The reward without the fight, of a dungeon that has been beaten.</summary>
    static Outcome PayAgain(GameDataManager data, PlayerProfile player, string id, int level, DateTimeOffset now, Random random)
    {
        if (!data.Clones.TryGet(id, out var clone) || clone.Nodes.FirstOrDefault(n => n.Level == level) is not { } node) return Outcome.Refuse($"dungeon {id} {level} does not exist");
        if (!clone.Skip || !Of(player).Beaten.Contains(clone.Id, StringComparer.OrdinalIgnoreCase)) return Outcome.Refuse($"{clone.Id} has to be fought");
        return Reward(data, player, clone, node, false, now, random);
    }

    static Outcome Reward(GameDataManager data, PlayerProfile player, CloneInfo clone, CloneNode node, bool twice, DateTimeOffset now, Random random)
    {
        if (clone.Kind == "AdvVision") return VisionSystem.AdvReward(data, player, clone.Id, node.Level, now, random);
        int limit = data.Clones.Weekly.GetValueOrDefault(clone.Kind), taken = Taken(player, clone.Kind, now);
        if (limit > 0 && taken >= limit) return new Outcome(player, $"{clone.Id}: {taken} of {limit} rewards this week", [Tip("ui_clone_weekly_award_receive_limit")]);
        int times = twice ? 2 : 1, cost = node.Stamina * times;
        if (cost > 0 && (!data.City.Stamina.ContainsKey(clone.Stamina) || CityStaminaSystem.Now(data, player, clone.Stamina, now).Value < cost))
            return new Outcome(player, $"{clone.Id}: it takes {cost} of {clone.Stamina}", [Tip("ui_clone_award_stamina_not_enough")]);
        var rewards = new List<RewardSystem.Reward>();
        if (node.Drop is not ("" or "None"))
            for (int i = 0; i < times; i++)
            {
                if (RewardSystem.Resolve(data, node.Drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { } drop) return Outcome.Refuse($"drop {node.Drop} is not known");
                rewards.AddRange(drop);
            }
        rewards = [.. rewards.GroupBy(r => r.ItemId, StringComparer.OrdinalIgnoreCase).Select(g => new RewardSystem.Reward(g.Key, g.Sum(r => r.Amount)))];
        var messages = new List<Outgoing>();
        var after = cost > 0 ? CityStaminaSystem.Consume(data, player, clone.Stamina, cost, now, messages).Player : player;
        if (limit > 0)
        {
            after = With(after, Of(after) with { Week = ShopSystem.PeriodStart("Weekly", now), Taken = new Dictionary<string, int> { [clone.Kind] = taken + 1 } });
            messages.Add(TakenField(after, now));
        }
        if (rewards.Count > 0)
        {
            var before = after;
            after = RewardSystem.Apply(data, after, rewards);
            messages.Add(ProgressionSystem.Popup(rewards));
            ExplorationSystem.AddRoleExp(data, messages, before, after);
            ProgressionSystem.AddStacks(messages, before, after, Reason);
        }
        else after = after with { }; // paid with nothing: still taken
        return new Outcome(after, $"reward of {clone.Id}, difficulty {node.Level}{(twice ? ", double" : "")}, {cost} stamina: {string.Join(", ", rewards.Select(r => $"{r.ItemId} x{r.Amount}"))}", messages);
    }
}
