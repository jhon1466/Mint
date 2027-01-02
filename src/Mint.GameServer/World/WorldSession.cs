using System.Collections.Concurrent;
using System.Net;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;

namespace Mint.GameServer.World;

/// <summary>What one movement message says. <paramref name="Standing"/>: walking mode, not falling, gliding, climbing nor driving.</summary>
internal readonly record struct MoveReport(float Time, (double X, double Y, double Z)? Place, double Yaw, bool Standing);

/// <summary>A streamed level that the client may only hide once the server agrees.</summary>
internal sealed record LevelRequest(string Package, int Number, uint Transaction);

internal sealed record FormationPawnEntry(
    int ChannelIndex,
    ulong ActorGuid,
    string CharacterId,
    uint Solt,
    uint Serial);

/// <summary>
/// Per-client live world session state: tracks reliable sequence numbers per actor channel,
/// active/equipped pawn NetGUIDs, and rate-limited diagnostics for incoming C2S RPCs.
/// </summary>
internal sealed class WorldSession
{
    readonly object _seqLock = new();
    readonly Dictionary<int, int> _channelReliableSeq = new();
    readonly ConcurrentDictionary<(int Channel, bool IsActor, int Key), int> _seenC2SBunches = new();

    readonly Queue<byte[]> _input = new();
    bool _reading;

    /// <summary>Attends the packets of the client one at a time and in order, without holding up the network.</summary>
    public void Receive(byte[] packet, Func<byte[], Task> attend, Action<string> log)
    {
        lock (_input)
        {
            _input.Enqueue(packet);
            if (_reading) return;
            _reading = true;
        }
        _ = Task.Run(async () =>
        {
            while (true)
            {
                byte[]? next;
                lock (_input)
                    if (!_input.TryDequeue(out next)) { _reading = false; return; }
                try { await attend(next); }
                catch (Exception ex) { log($"[{Endpoint}] bad packet: {ex.GetType().Name}: {ex.Message}"); }
            }
        });
    }

    public IPEndPoint Endpoint { get; }
    public ControlSessionState Control { get; }
    public ulong RoleId { get; }
    public ulong ActivePawnGuid { get; set; }
    /// <summary>Level of this connection: a change of map opens a new one.</summary>
    public string Map { get; init; } = QuestSystem.BigWorld;
    /// <summary>Layers that the story has turned on (loaded or active).</summary>
    public ConcurrentDictionary<string, bool> Layers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<ulong> EquippedPawnGuids { get; set; } = [];
    public IReadOnlyList<FormationPawnEntry> FormationPawns { get; set; } = [];
    internal sealed record Scene(long StartedMs, float Seconds);
    /// <summary>Objects that are being opened, by actor.</summary>
    internal ConcurrentDictionary<string, Scene> Scenes { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The character left the scene half way (a blow, a step): it stays shut. At once means that the scene did not begin, and near the end that it is over.</summary>
    internal void SceneBroken(long nowMs)
    {
        foreach (var (actor, scene) in Scenes)
            if (nowMs - scene.StartedMs is var ms && ms > 700 && ms < scene.Seconds * 1000 - 1000) Scenes.TryRemove(actor, out _);
    }
    public volatile bool InitialSyncComplete;
    /// <summary>Done when the client has loaded the character that it controls.</summary>
    public TaskCompletionSource CharacterLoaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    static int _created;
    /// <summary>Order of creation: a client that reconnects leaves its old session behind (F-187).</summary>
    public int Order { get; } = Interlocked.Increment(ref _created);
    /// <summary>When the client last sent something (Environment.TickCount64).</summary>
    public long LastInputMs { get; set; } = Environment.TickCount64;
    /// <summary>Messages that could not be read and were written to the log; limited, so that they never fill it.</summary>
    public int UnreadLogged { get; set; }
    public string? LastRefusal { get; set; }
    /// <summary>Ravens taken in this session.</summary>
    public HashSet<string> TakenStones { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Actor channel and NetGUID of the selfie drone, from Server_ChangeToDrone to Server_RestoreFromDrone.</summary>
    public (int Channel, ulong ActorGuid)? Drone { get; set; }
    /// <summary>The free camera of the decoration screen: Server_ChangeToSpectator opens it and, while it is there, closes it.</summary>
    public (int Channel, ulong ActorGuid)? Spectator { get; set; }
    public bool CameraLeft { get; set; }

    /// <summary>Lesson that this connection is following.</summary>
    public TeachSystem.Run? Watched { get; set; }
    /// <summary>Clock of the fight: it stops with the game (F-222).</summary>
    public HybridClock Clock { get; } = new();
    /// <summary>Weapon actor of each pawn.</summary>
    public ConcurrentDictionary<ulong, WeaponSystem.Weapon> Weapons { get; } = new();
    public BalanceSystem.State Balance { get; } = new();
    public StaminaSystem.State Stamina { get; } = new();
    /// <summary>When each used item is ready again, in the clock of the fight.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, double> ItemReady { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Abilities of each pawn, by its ability component.</summary>
    public ConcurrentDictionary<ulong, AbilitySystem.State> Abilities { get; } = new();
    public AbilitySystem.Energy Energy { get; } = new();
    public TaxiSystem.Ride Taxi { get; set; } = new();
    /// <summary>House whose room the client says it is in.</summary>
    public string Room { get; set; } = "";
    public OrderSystem.Job Delivery { get; set; } = new();
    public FishingSystem.Line Fishing { get; set; } = new();
    public NetFishingSystem.Round? NetFishing { get; set; }
    public ClawSystem.Try? Claw { get; set; }
    /// <summary>The game of the park that is being played, or the last one (F-315).</summary>
    public PukalandSystem.Game? Pukaland { get; set; }
    /// <summary>Character that wears what the park lends, its effects and whether it holds the weapon.</summary>
    public (ulong Pawn, IReadOnlyList<string> Effects, bool Armed) ParkLent { get; set; } = (0, [], false);
    public byte[]? ParkToken { get; set; }
    public SemaphoreSlim ParkGate { get; } = new(1, 1);
    /// <summary>Character that holds the water gun or the spray of a house, and the effect that gave it.</summary>
    public (ulong Pawn, string Effect)? RoomTool { get; set; }
    /// <summary>Vehicle that the player drives.</summary>
    public string? Vehicle { get; set; }
    /// <summary>Round of the store run by hand.</summary>
    public StoreOnlineSystem.Game? Store { get; set; }
    /// <summary>Race that is being run (F-252).</summary>
    public RacingSystem.Race? Race { get; set; }
    /// <summary>Transfers that the client said it finished.</summary>
    public int Arrivals { get; set; }
    /// <summary>The client already knows in this map which loan it plays with: telling it again during the game could change the character.</summary>
    public bool LoanTold { get; set; }
    /// <summary>Where the camera is and looks, if the client told.</summary>
    public (double X, double Y, double Z, double Pitch, double Yaw)? View { get; set; }
    /// <summary>Ring gauge of each character: full, the next change of character is a relay (F-211).</summary>
    public AbilitySystem.Energy Ring { get; } = new();
    public (string Leaving, string Entering)? Relay { get; set; }
    /// <summary>Last place that the client reported, in map units. Two reports in a row must agree: a few moves are not understood.</summary>
    public (double X, double Y, double Z)? Position { get; private set; }
    (double X, double Y, double Z)? _reported;
    /// <summary>The saved height is that of the feet; the pawn is placed by its centre (F-204, official login of 27/12).</summary>
    public const double FeetToCentre = 79.98;
    (double X, double Y, double Z, double Yaw)? _ground;
    bool _groundChanged, _stood, _elsewhere;
    ((double X, double Y, double Z) Place, float Time)? _flat;

    /// <summary>The player walks on a wall (Nanally): that place is not ground, and he could not enter there again.</summary>
    public bool OnWall { get; set; }

    public void Reported(MoveReport move)
    {
        Reported(move.Place);
        if (OnWall) { _stood = false; _flat = null; return; }
        if (move.Place is not { } p || Position != move.Place) { _stood = false; _flat = null; return; }
        // On a vehicle nobody "stands": a fast second without going up or down counts too. Falling, gliding and climbing do not.
        bool riding = false;
        if (_flat is not { } from || move.Time < from.Time || Math.Abs(p.Z - from.Place.Z) > 60) _flat = (p, move.Time);
        else if (move.Time - from.Time >= 1)
        {
            riding = Math.Abs(p.X - from.Place.X) + Math.Abs(p.Y - from.Place.Y) > 300 * (move.Time - from.Time);
            _flat = (p, move.Time);
        }
        if ((move.Standing && _stood || riding) && !_elsewhere)
        {
            _groundChanged |= _ground is not { } g || Math.Abs(p.X - g.X) + Math.Abs(p.Y - g.Y) + Math.Abs(p.Z - g.Z) > 50;
            if (_groundChanged) _ground = (p.X, p.Y, p.Z, move.Yaw);
        }
        _stood = move.Standing;
    }

    /// <summary>The server moves the player: the last place on the ground is no longer valid. On a change of map this connection ends.</summary>
    public void Transferred(bool leaving) { _elsewhere = leaving; OnWall = false; _ground = null; _groundChanged = _stood = false; _flat = null; }

    /// <returns>The last place on the ground, or null if it has not changed since the last time.</returns>
    public string? TakeGround()
    {
        if (!_groundChanged || _ground is not { } g) return null;
        _groundChanged = false;
        return FormattableString.Invariant($"{g.X:F6},{g.Y:F6},{g.Z - FeetToCentre:F6}|0.000000,{g.Yaw:F6},0.000000|1.000000,1.000000,1.000000");
    }

    public void Reported((double X, double Y, double Z)? place)
    {
        if (place is not { } p) return;
        if (_reported is { } last && Math.Abs(p.X - last.X) + Math.Abs(p.Y - last.Y) + Math.Abs(p.Z - last.Z) < 3000) Position = p;
        _reported = p;
    }
    /// <summary>NetGUIDs given to placed actors (and to the objects that hold them) by path.</summary>
    readonly Dictionary<string, ulong> _placed = new(StringComparer.Ordinal);
    readonly HashSet<(int Channel, ulong Guid)> _exported = [];
    public ulong PlacedGuid(string path)
    {
        lock (_placed)
        {
            if (!_placed.TryGetValue(path, out ulong guid)) _placed[path] = guid = AllocateStaticGuid();
            return guid;
        }
    }
    public string? PlacedName(ulong guid) { lock (_placed) return _placed.FirstOrDefault(p => p.Value == guid).Key?.Split('.')[^1]; }
    /// <summary>True the first time an actor is named on a channel: the path goes with that message.</summary>
    public bool MustExport(int channel, ulong guid) { lock (_placed) return _exported.Add((channel, guid)); }

    /// <summary>When the client's movement was last acknowledged (Environment.TickCount64).</summary>
    public long LastMoveAckMs { get; set; } = long.MinValue / 2;

    /// <summary>Characters as numbered at login: item serial = index + 1, stable for the whole session.</summary>
    public IReadOnlyList<CharacterConfig> Roster { get; set; } = [];
    /// <summary>Changes of the lent team and of the roster: several tasks answer the client at once, and a character lost here has no serial.</summary>
    public object StoryLock { get; } = new();
    /// <summary>Lent characters that the client gave back: they keep their serial, but it has to get them again if the player wins them.</summary>
    public HashSet<string> Returned { get; } = [];
    /// <summary>Quests whose effects were already begun; null until the first look, when the short ones are already over.</summary>
    public HashSet<string>? EffectQuests { get; set; }
    /// <summary>Adds characters at the end, so that nobody changes serial. Returns those that were not there.</summary>
    public List<CharacterConfig> Meet(IEnumerable<CharacterConfig> characters)
    {
        lock (StoryLock)
        {
            var found = characters.Where(c => Roster.All(r => r.CharacterId != c.CharacterId)).DistinctBy(c => c.CharacterId).ToList();
            if (found.Count > 0) Roster = [.. Roster, .. found];
            return found;
        }
    }
    /// <summary>Team that the story lends right now.</summary>
    public TrialTeam? Trial { get; set; }
    /// <summary>Level of the abyss in progress: its teams take the place of the active one.</summary>
    public AbyssSystem.Run? Abyss { get; set; }
    /// <summary>Gameplay opened with 634 of the anomalies and its activation id (F-273).</summary>
    public VisionSystem.GameplayState? VisionGameplay { get; set; }
    /// <summary>Doors that the client has asked for.</summary>
    public GameplayVisits Visits { get; } = new();
    /// <summary>Boxes that the bosses of the world have left.</summary>
    internal ConcurrentDictionary<string, WorldServer.OpenBox> BossBoxes { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Selfie stick state and the last photo capture of this session (F-292).</summary>
    public PhotoSystem.State Photo { get; set; } = PhotoSystem.State.Empty;
    /// <summary>The abyss changed the team; true: it also starts again with full health. Done after the answer is sent.</summary>
    public bool? AbyssTeamChange { get; set; }
    public CombatSystem.Battle Battle { get; } = new();
    /// <summary>Timed objectives already running, by quest and objective.</summary>
    public HashSet<string> Timers { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Reliable bunches received in pieces, by channel.</summary>
    public Dictionary<int, Mint.Protocol.World.BitWriter> Pieces { get; } = [];

    /// <summary>Characters in the world: the team lent by the story, or else the active team.</summary>
    public IReadOnlyList<string> Party
    {
        get
        {
            IReadOnlyList<string> team = Formations.Formations[Formations.Active].Characters;
            return Abyss?.Party ?? Trial?.Party(team) ?? team;
        }
    }
    /// <summary>First reliable sequence of every channel of this connection (from the handshake cookie).</summary>
    public int BaseReliableSequence { get; init; }
    public FormationSystem.State Formations { get; set; } = new([], 0);
    /// <summary>Serialises party changes: each one waits for the client to load the new pawns.</summary>
    public SemaphoreSlim PartyGate { get; } = new(1, 1);
    /// <summary>Transfers that wait for the characters of a team change (E-61).</summary>
    internal List<TransferOrder> HeldTransfers { get; } = [];

    public string? CharacterOf(uint solt, uint serial) =>
        solt == 1 && serial >= 1 && serial <= Roster.Count ? Roster[(int)serial - 1].CharacterId : null;

    public uint SerialOf(string characterId)
    {
        for (int i = 0; i < Roster.Count; i++)
            if (Roster[i].CharacterId == characterId) return (uint)(i + 1);
        throw new ArgumentException($"Character {characterId} is not in the session roster.", nameof(characterId));
    }

    // NetGUIDs and channels for objects created after the initial actors. Dynamic NetGUIDs are even, static ones odd.
    ulong _nextDynamicGuid = 1000, _nextStaticGuid = 1001;
    int _nextChannel = 11, _nextAbilityHandle = 100;
    public ulong AllocateDynamicGuid() { lock (_seqLock) { var guid = _nextDynamicGuid; _nextDynamicGuid += 2; return guid; } }
    public ulong AllocateStaticGuid() { lock (_seqLock) { var guid = _nextStaticGuid; _nextStaticGuid += 2; return guid; } }
    public int AllocateChannel() { lock (_seqLock) return _nextChannel++; }
    public int AllocateAbilityHandles(int count) { lock (_seqLock) { int first = _nextAbilityHandle; _nextAbilityHandle += count; return first; } }

    public WorldSession(IPEndPoint endpoint, ControlSessionState control, ulong roleId)
    {
        Endpoint = endpoint;
        Control = control;
        RoleId = roleId;
    }

    public void SetChannelReliableSequence(int channelIndex, int nextSeq)
    {
        lock (_seqLock)
            _channelReliableSeq[channelIndex] = nextSeq & 0x3FF;
    }

    public int NextReliableSequence(int channelIndex, int count = 1)
    {
        lock (_seqLock)
        {
            int seq = _channelReliableSeq.GetValueOrDefault(channelIndex, 0);
            _channelReliableSeq[channelIndex] = (seq + count) & 0x3FF;
            return seq;
        }
    }

    readonly Dictionary<int, Queue<int>> _recentReliable = [];
    /// <summary>False if this reliable bunch was already handled (sequences are 10 bits; the last 256 are remembered).</summary>
    public bool AcceptReliable(int channel, int sequence)
    {
        lock (_seqLock)
        {
            if (!_recentReliable.TryGetValue(channel, out var recent)) _recentReliable[channel] = recent = new();
            if (recent.Contains(sequence)) return false;
            recent.Enqueue(sequence);
            if (recent.Count > 256) recent.Dequeue();
            return true;
        }
    }

    /// <summary>NetGUIDs of the attribute subobjects of each party pawn (key: pawn), to update them later.</summary>
    public ConcurrentDictionary<ulong, (ulong Attributes, ulong AbilitySystem, ulong CharacterAttributes)> PawnSubobjects { get; } = new();
    /// <summary>Own gauge of each pawn, by its object (F-266).</summary>
    public ConcurrentDictionary<ulong, (ulong Pawn, Gauge Gauge)> Gauges { get; } = new();
    /// <summary>Who has taken part in a blow, as the client names it: the characters by their number and the enemies by their key.</summary>
    internal ConcurrentDictionary<string, CombatSystem.NetCharacter> Fighters { get; } = new();
    /// <summary>Until when, in seconds of the fight clock, the team is fighting.</summary>
    /// <summary>Whether the effects were told that there is a fight, and who was playing then.</summary>
    public bool InFight { get; set; }
    public ulong ReactedPawn { get; set; }
    public double FightUntil { get; set; } = double.MinValue;
    /// <summary>One sender of gauges at a time: the last value sent has to be the newest.</summary>
    public SemaphoreSlim GaugeGate { get; } = new(1, 1);

    /// <summary>NetGUID given to the state component of each pawn that has received a state order (key: pawn).</summary>
    public ConcurrentDictionary<ulong, ulong> StateComponents { get; } = new();

    readonly List<LevelRequest> _waitingLevels = [];
    /// <summary>Keeps the requests that arrive while the login sequence still owns the controller channel; null if they must wait.</summary>
    public IReadOnlyList<LevelRequest>? TakeLevelRequests(IReadOnlyList<LevelRequest> arrived)
    {
        lock (_waitingLevels)
        {
            _waitingLevels.AddRange(arrived);
            if (!InitialSyncComplete || _waitingLevels.Count == 0) return null;
            LevelRequest[] ready = [.. _waitingLevels];
            _waitingLevels.Clear();
            return ready;
        }
    }

    /// <summary>Returns true only the first time a given C2S RPC/bunch key is observed on this session.</summary>
    public bool MarkC2SBunchSeen(int channel, bool isActor, int key) =>
        _seenC2SBunches.AddOrUpdate((channel, isActor, key), 1, (_, n) => n + 1) == 1;
}
