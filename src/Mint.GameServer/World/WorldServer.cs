using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>
/// World server (UDP, UE5 NetDriver). Answers stateless-connect handshake variants
/// (Initial → Challenge, Response → Ack) and records a bounded sample of unknown client packets.
/// </summary>
public sealed partial class WorldServer(int port, Action<string> log, WorldReplicationOptions? replicationOptions = null)
{
    /// <summary>Server-side 32-bit id observed in every official server handshake packet.</summary>
    const uint ServerSideId = 0x3DF254F0;
    // Official packet sizes: challenge 52 bytes, ack 55 bytes.
    const int ChallengeSize = 52, AckSize = 55;

    readonly Stopwatch _uptime = Stopwatch.StartNew();
    readonly ConcurrentDictionary<IPEndPoint, (double Timestamp, byte[] Cookie, uint MagicValue)> _pending = new();
    readonly ConcurrentDictionary<IPEndPoint, byte[]> _connected = new();
    readonly ConcurrentDictionary<IPEndPoint, byte> _controlStarted = new();
    readonly ConcurrentDictionary<IPEndPoint, ControlSessionState> _controlStates = new();
    readonly ConcurrentDictionary<IPEndPoint, byte[]> _welcomeResponses = new();
    /// <summary>A map load can freeze the client for a long time (19 s seen); only much later it is taken for closed.</summary>
    const long ClientGoneMs = 10 * 60_000, ClientFrozenMs = 3000;
    readonly ConcurrentDictionary<IPEndPoint, CancellationTokenSource> _controlHeartbeats = new();
    readonly ConcurrentDictionary<IPEndPoint, byte> _worldSpawnStarted = new();
    readonly ConcurrentDictionary<IPEndPoint, WorldSession> _sessions = new();
    /// <summary>Client packets that arrive after the join and before its session exists.</summary>
    readonly ConcurrentDictionary<IPEndPoint, ConcurrentQueue<byte[]>> _earlyPackets = new();
    readonly WorldReplicationOptions _replicationOptions = replicationOptions ?? new();
    WorldRpcRouter? _rpcRouter;
    readonly ConcurrentDictionary<int, int> _samplesByLength = new();
    string? _diagnosticDirectory;
    UdpClient? _udp;

    public int Port => ((IPEndPoint)_udp!.Client.LocalEndPoint!).Port;
    public string DiagnosticDirectory => _diagnosticDirectory ?? throw new InvalidOperationException("world server has not started");

    public void Start()
    {
        // An installed server has no repository: the GM tool says where its diagnostics go.
        _diagnosticDirectory = Path.Combine(Environment.GetEnvironmentVariable("MINT_DIAGNOSTICS") is { Length: > 0 } folder
            ? folder : Path.Combine(FindRepositoryRoot(), "temp"), $"world-udp-{DateTime.Now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(_diagnosticDirectory);
        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
        // Ignore ICMP port-unreachable resets on Windows so one dead client can't stop the loop.
        const int SIO_UDP_CONNRESET = -1744830452;
        _udp.Client.IOControl(SIO_UDP_CONNRESET, [0, 0, 0, 0], null);
        _rpcRouter = new WorldRpcRouter(
            log,
            onSwitchCharacter: (session, solt, serial, charId) => CharacterSystem.HandleSwitchCharacterAsync(
                _udp, session, solt, serial, charId,
                () => (int)(_uptime.ElapsedMilliseconds & 0x3FF), log, CancellationToken.None,
                onSwitched: (leaving, entering) =>
                {
                    _replicationOptions.SaveActiveCharacter(entering);
                    if (leaving is not null) _ = RelayAsync(session, leaving, entering);
                    _ = ChangedInLessonAsync(session);
                    _ = FitStoryEffectsAsync(session);
                }),
            onHeartbeat: session => SendHeartbeatResponseAsync(session, CancellationToken.None),
            onMove: (session, channel, timeStamp) => CharacterSystem.AcknowledgeMoveAsync(_udp, session, channel, timeStamp,
                () => (int)(_uptime.ElapsedMilliseconds & 0x3FF), CancellationToken.None),
            onAbilities: HandleAbilitiesAsync,
            onKeys: ConfirmKeysAsync,
            clock: FightClock,
            onFormation: HandleFormationAsync,
            onRequest: HandleRequestAsync,
            onLevels: AnswerLevelsAsync,
            onEffect: HandleEffectAsync,
            onGauge: AskGaugeAsync,
    onVehicleCombat: HandleVehicleCombatAsync, onSelfieDrone: HandleSelfieDroneAsync, onRoomPairEnd: EndRoomPairAsync);
        log($"world listening on udp :{Port}");
    }

    static string FindRepositoryRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Mint.sln"))) return dir.FullName;
        return Environment.CurrentDirectory;
    }

    void StartHeartbeat(IPEndPoint endpoint, ControlSessionState state, CancellationToken serverToken)
    {
        var heartbeatToken = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        if (!_controlHeartbeats.TryAdd(endpoint, heartbeatToken))
        {
            heartbeatToken.Dispose();
            return;
        }
        _ = RunHeartbeatAsync(endpoint, state, heartbeatToken);
    }

    async Task RunHeartbeatAsync(IPEndPoint endpoint, ControlSessionState state, CancellationTokenSource heartbeatToken)
    {
        try
        {
            int ticks = 0;
            await Task.Delay(TimeSpan.FromMilliseconds(150), heartbeatToken.Token);
            while (state.SilentFor(Environment.TickCount64) < ClientGoneMs && state.TryReserveHeartbeatAck(out var outgoing))
            {
                int jitterClockMs = (int)(_uptime.ElapsedMilliseconds & 0x3FF);
                byte[] ack = ControlPacket.CreateAck(state.BasisPacket, outgoing.Sequence, outgoing.ClientAck,
                    outgoing.ClientHistory, outgoing.FrameTime, jitterClockMs);
                await _udp!.SendAsync(ack, endpoint, heartbeatToken.Token);
                // Retransmit any unacknowledged reliable S2C packets so UDP drops during map load never stall ch3/ch4/ch5.
                var retransmits = state.CollectRetransmits(Environment.TickCount64);
                foreach (var retryPkt in retransmits)
                    await _udp!.SendAsync(retryPkt, endpoint, heartbeatToken.Token);
                // Every ~3s (15 ticks * 200ms) while in world, proactively send AHTPlayerState::Client_HeartbeatResponse
                // (ch4 fn=166) so AHTPlayerState::OnHeartbeatTimeout never triggers "Conexión inestable".
                // Not while it is frozen: it could not read them.
                if (++ticks % 15 == 0 && state.SilentFor(Environment.TickCount64) < ClientFrozenMs && _sessions.TryGetValue(endpoint, out var liveSession) && liveSession.InitialSyncComplete)
                    await SendHeartbeatResponseAsync(liveSession, heartbeatToken.Token);
                await Task.Delay(TimeSpan.FromMilliseconds(200), heartbeatToken.Token);
            }
        }
        catch (OperationCanceledException) when (heartbeatToken.IsCancellationRequested) { }
        catch (SocketException ex)
        {
            log($"[{endpoint}] PacketNotify heartbeat stopped: {ex.SocketErrorCode}");
        }
        finally
        {
            state.StopHeartbeat(); // if the client returns, its next packet starts it again
            ((ICollection<KeyValuePair<IPEndPoint, CancellationTokenSource>>)_controlHeartbeats)
                .Remove(new(endpoint, heartbeatToken));
            heartbeatToken.Dispose();
        }
    }

    void StopHeartbeat(IPEndPoint endpoint)
    {
        if (!_controlHeartbeats.TryRemove(endpoint, out var heartbeatToken)) return;
        try { heartbeatToken.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    async Task SendInitialReplicationAsync(IPEndPoint endpoint, ControlSessionState state, CancellationToken ct)
    {
        try
        {
            // The official flow starts actor replication shortly after Join, while ACK-only
            // heartbeats continue in parallel. This short delay leaves room for the Join ACK.
            await Task.Delay(TimeSpan.FromMilliseconds(125), ct);
            if (!_controlStates.TryGetValue(endpoint, out var current) || !ReferenceEquals(current, state))
                return;

            // The reliable (channel) sequence is seeded from the handshake cookie: every channel opens at
            // FirstReliableSequence(cookie) and increments per channel (verified in the official capture:
            // control channel used base/base+1 for Challenge/Welcome and every actor channel opened at base).
            // It must be computed per session; a hard-coded value only matches the capture's own cookie.
            if (!_connected.TryGetValue(endpoint, out var cookie))
                return;
            int baseReliable = ControlPacket.FirstReliableSequence(cookie);
            var actors = _replicationOptions.CreateInitialActors()
                .Select(actor => actor with { ReliableSequence = baseReliable })
                .ToList();

            var pcActor = actors.Single(a => a.ChannelIndex == 3);
            var psActor = actors.Single(a => a.ChannelIndex == 4);
            var pawnActor = actors.Single(a => a.ChannelIndex == 5);
            string leaderId = _replicationOptions.GetOwnedCharacters() is [var leader, ..] ? leader.CharacterId : "";
            var leaderProgress = _replicationOptions.GetCharacterProgress(leaderId);
            string leaderForkId = _replicationOptions.GetFork(leaderId)?.ForkId ?? InventorySystem.DefaultForkId;
            var spawnPos = _replicationOptions.EntryPlace;

            foreach (var actor in actors)
            {
                var outgoing = state.ReserveActorPacket();
                // Mark the async-loaded Pawn archetype (ch5) must-be-mapped so UE5 async-loads its package;
                // PC, PlayerState, and GameState are already resident in memory when the map loads.
                IReadOnlyList<ulong> mustBeMapped = actor.ChannelIndex == 5 ? [actor.ArchetypeGuid] : [];
                IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> initialActorFields = actor.ChannelIndex switch
                {
                    3 =>
                    [
                        (5u, w => w.WriteSerializeInt(2, 5)), // RemoteRole = ROLE_AutonomousProxy (ENetRole max=5)
                        (14u, w => w.WriteSerializeInt(3, 5)), // Role = ROLE_Authority (ENetRole max=5)
                        (17u, w => w.WritePackedUInt64(psActor.ActorGuid)), // PlayerState
                        // Handle 20 = SpawnLocation (FVector3d, 3 doubles), verified bit-exact against official 263-bit PC open.
                        (20u, w => { w.WriteDouble(spawnPos.X); w.WriteDouble(spawnPos.Y); w.WriteDouble(spawnPos.Z); }),
                    ],
                    4 =>
                    [
                        (5u, w => w.WriteSerializeInt(1, 5)), // RemoteRole = ROLE_SimulatedProxy
                        (13u, w => w.WritePackedUInt64(pcActor.ActorGuid)), // Owner = PlayerController
                        (14u, w => w.WriteSerializeInt(3, 5)), // Role = ROLE_Authority
                        (18u, w => w.WriteUInt32(256)), // PlayerId
                    ],
                    5 =>
                    [
                        (5u, w => w.WriteSerializeInt(2, 5)), // RemoteRole = ROLE_AutonomousProxy
                        (13u, w => w.WritePackedUInt64(pcActor.ActorGuid)), // Owner = PlayerController
                        (14u, w => w.WriteSerializeInt(3, 5)), // Role = ROLE_Authority
                        (15u, w => w.WritePackedUInt64(pawnActor.ActorGuid)), // Instigator = self
                        // Verified in 1.5.5 HTGame.exe APawn PropPointers[]: 19=PlayerState, 20=Controller.
                        (19u, w => w.WritePackedUInt64(psActor.ActorGuid)), // APawn::PlayerState
                        (20u, w => w.WritePackedUInt64(pcActor.ActorGuid)), // APawn::Controller
                        (53u, w => w.WriteInt32(leaderProgress.Level)),     // AHTCharacter::CharacterLevel
                        (91u, w => w.WriteBit(true)),                       // AHTPlayerCharacter::bIsControlledCharacter
                        // Official s2c-015775.bin sends AHTPlayerCharacter identity/appearance/UniqueId INSIDE the
                        // bOpen=true spawn bunch so UniqueId=(1,1) (which has rep=None, no OnRep_) is already set
                        // BEFORE BeginPlay()/PostNetInit() registers the pawn's PawnItemNetID!
                        (94u, w => w.WriteBit(true)),                        // ServerReadyFlag
                        (AppearanceSystem.OutfitHandle, w => WriteFName(w, leaderProgress.Outfit ?? AppearanceSystem.DefaultOutfit)), .. (leaderProgress.Dye != -1 ? new (uint, Action<BitWriter>)[] { (AppearanceSystem.DyeHandle, w => w.WriteInt32(leaderProgress.Dye)) } : []), // FashionDyeData.FashionID
                        ..(AppearanceSystem.ActiveDecorations(leaderId, leaderProgress.Outfit, leaderProgress.Decorations) is { Count: > 0 } leaderDecs
                            ? new (uint, Action<BitWriter>)[] { (AppearanceSystem.DecorationHandle, w => AppearanceSystem.WritePawnDecorations(w, leaderDecs)) }
                            : []),
                        (100u, w => w.WriteUInt32(1)),                       // UniqueId.solt (1.6.0 handle)
                        (101u, w => w.WriteUInt32(1)),                       // UniqueId.serial
                        ..GlideOf(leaderProgress.Glide), // GlideFashionID
                        (103u, w => WriteFName(w, leaderForkId)),            // ForkId (equipped Fork, F-137)
                        (105u, w => w.WritePackedUInt64(psActor.ActorGuid)), // SavedPlayerState
                    ],
                    6 =>
                    [
                        (5u, w => w.WriteSerializeInt(1, 5)), // RemoteRole = ROLE_SimulatedProxy
                        (14u, w => w.WriteSerializeInt(3, 5)), // Role = ROLE_Authority
                        (19u, w => w.WriteBit(true)),         // AGameStateBase::bReplicatedHasBegunPlay
                        (ServerClockHandle, w => w.WriteDouble(ServerClock)),
                    ],
                    _ => []
                };
                string fieldLabel = actor.ChannelIndex switch { 3 => "5,14,17,20", 4 => "5,13,14,18", 5 => "5,13,14,15,19,20,94,95,99,100,101,104", 6 => "5,14,19", _ => "none" };
                _ = fieldLabel;
                int extraOpenBits = actor.ChannelIndex switch { 3 => 40, 4 => 1, _ => 0 };
                IReadOnlyList<(ulong ObjectGuid, ulong PackageGuid, string ObjectName, string PackagePath)> extraExports =
                    actor.ChannelIndex == 3 ? [(121ul, 119ul, "BP_HTHUD_C", "/Game/HUD/BP_HTHUD")] : [];
                var packet = ActorSpawnPacket.Create(state.BasisPacket, outgoing.Sequence,
                    outgoing.ClientAck, outgoing.ClientHistory, actor,
                    (int)(_uptime.ElapsedMilliseconds & 0x3FF), outgoing.FrameTime, mustBeMapped,
                    initialActorFields, extraOpenZeroBits: extraOpenBits, extraExports: extraExports);
                await SendReliableAsync(endpoint, state, outgoing.Sequence, packet, ct);
            }

            // Open static AWorldDataLayers actor on ch7 (verified in official capture ch10 seq=119 ActorGuid=311
            // and 1.5.5 HTGame.exe AWorldDataLayers PropPointers[]: 5=RemoteRole, 14=Role, 17=RepActiveDataLayerNames,
            // 19=RepEffectiveActiveDataLayerNames).
            var level = _replicationOptions.EntryLevel;
            bool city = _replicationOptions.EntryMap == QuestSystem.BigWorld;
            if (level.Partitioned)
            {
            var wdlOut = state.ReserveActorPacket();
            IReadOnlyList<(ulong Guid, ulong OuterGuid, string Path)> wdlExports =
            [
                (7ul, 0ul, level.Package),
                (5ul, 7ul, level.Package[(level.Package.LastIndexOf('/') + 1)..]),
                (3ul, 5ul, "PersistentLevel"),
                (311ul, 3ul, "WorldDataLayers"),
            ];
            string[] worldActiveLayers =
            [
                "DataLayer_32E40D604085853606D65AB77404869F",
                "DataLayer_968B9D944A243F065C303186E44B578D",
            ];
            IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> wdlFields =
            [
                (5u, w => w.WriteSerializeInt(1, 5)),  // RemoteRole = ROLE_SimulatedProxy
                (14u, w => w.WriteSerializeInt(3, 5)), // Role = ROLE_Authority
                // The two layers belong to the city; the official studio opened without any.
                .. city ? [(17u, w => WriteRepFNameArray(w, worldActiveLayers)), (19u, w => WriteRepFNameArray(w, worldActiveLayers))] : Array.Empty<(uint, Action<BitWriter>)>(),
            ];
            var wdlPacket = ActorSpawnPacket.CreateStatic(state.BasisPacket, wdlOut.Sequence,
                wdlOut.ClientAck, wdlOut.ClientHistory, channelIndex: 7, reliableSequence: baseReliable,
                staticActorGuid: 311ul, exports: wdlExports, initialActorFields: wdlFields,
                jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF), frameTime: wdlOut.FrameTime);
            await SendReliableAsync(endpoint, state, wdlOut.Sequence, wdlPacket, ct);
            }

            // Spawn bench party members (ch8..ch10) for the real 4-character formation from Data/Configs.
            var ownedCharacters = _replicationOptions.GetOwnedCharacters();
            var benchActors = _replicationOptions.CreateBenchFormationActors(baseReliable);
            var equippedPawnGuids = new List<ulong> { pawnActor.ActorGuid };
            foreach (var (benchActor, benchCharacterId, serial) in benchActors)
            {
                var benchOut = state.ReserveActorPacket();
                var benchFields = BenchPawnFields(benchActor.ActorGuid, serial, benchCharacterId);
                var benchPacket = ActorSpawnPacket.Create(state.BasisPacket, benchOut.Sequence,
                    benchOut.ClientAck, benchOut.ClientHistory, benchActor,
                    (int)(_uptime.ElapsedMilliseconds & 0x3FF), benchOut.FrameTime,
                    [benchActor.ArchetypeGuid], benchFields);
                await SendReliableAsync(endpoint, state, benchOut.Sequence, benchPacket, ct);
                equippedPawnGuids.Add(benchActor.ActorGuid);
            }

            // EquippedPlayers keeps the order of the party, whoever is being played.
            var party = _replicationOptions.GetPlayerProfile()?.Formation ?? [];
            if (_replicationOptions.GetTrial() is { } lentTeam) party = lentTeam.Party(party).ToList();
            equippedPawnGuids = equippedPawnGuids.Select((guid, i) => (guid, place: party.IndexOf(ownedCharacters[i].CharacterId)))
                .OrderBy(e => e.place < 0 ? int.MaxValue : e.place).Select(e => e.guid).ToList();

            // Send ClientSetHUD(BP_HTHUD_C) immediately on ch3 (verified fn=50 of 294 in 1.5.5 HTGame.exe).
            int pcReliableSeq = (pcActor.ReliableSequence + 1) & 0x3FF;
            var hudOut = state.ReserveActorPacket();
            var hudPacket = ActorRpcPacket.Create(state.BasisPacket, hudOut.Sequence,
                hudOut.ClientAck, hudOut.ClientHistory, pcActor.ChannelIndex,
                pcReliableSeq, functionIndex: 50, functionCount: CharacterSystem.PlayerControllerFunctionCount, pawnGuid: 121ul,
                jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF), frameTime: hudOut.FrameTime);
            await SendReliableAsync(endpoint, state, hudOut.Sequence, hudPacket, ct);
            pcReliableSeq = (pcReliableSeq + 1) & 0x3FF;

            // Open every referenced dynamic NetGUID before publishing object references.
            // Official 1.5.5 HT.log proves AHTPlayerState::OnRep_ServerReadyFlag MUST fire BEFORE
            // HTPlayerCharacter::BeginPlay so DelayServerReady=true is consumed and ClientServerReady flips to 0!
            // Send PlayerState identity + HasNamed + EquippedPlayers + CurrCharacterNetID + ServerReadyFlag
            // immediately while ch5 is still async-loading (~5.5s).
            foreach (var actor in actors)
            {
                if (actor.ChannelIndex != 4) continue;
                if (_replicationOptions.PlayerRoleId == 0)
                    throw new InvalidDataException("PlayerState role ID is unavailable; Gate login must populate the world profile before NMT_Join.");
                var outgoing = state.ReserveActorPacket();
                var roleId = _replicationOptions.PlayerRoleId;
                var account = _replicationOptions.GetPlayerProfile();
                string roleName = account?.Name ?? _replicationOptions.PlayerName;
                bool asciiName = roleName.All(char.IsAscii);
                var name = (asciiName ? System.Text.Encoding.UTF8 : System.Text.Encoding.Unicode).GetBytes(roleName + "\0");
                // The story asks for the name; until then the account has none.
                bool named = account is not { TutorialSkipped: false, Sandbox: false, Name: null };
                var claimedLevels = account is null ? [] : EventSystem.ClaimedLevels(account); // a new account has none: an empty list is the default and is not sent
                IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> fields =
                [
                    (29u, w => { w.WriteInt32(asciiName ? name.Length : -name.Length / 2); w.WriteBytes(name); }), // m_strRoleName (1.6.0 handle)
                    (31u, w => w.WriteUInt64(roleId)),                              // m_nRoleId
                    (37u, w => w.WriteBit(true)),                                   // ServerReadyFlag -> DelayServerReady=true BEFORE BeginPlay!
                    (40u, w => w.WriteBit(named)),                                   // HasNamed
                    (64u, w => w.WriteUInt32(BitConverter.SingleToUInt32Bits(StaminaSystem.Max))), // StrengthMax (official 130, F-137)
                    (65u, w => w.WriteUInt32(BitConverter.SingleToUInt32Bits(StaminaSystem.Max))), // StrengthCurrent
                    (72u, w => w.WriteInt32(account?.RoleLevel ?? 60)),                                // RoleLevel (int32)
                    (73u, w => w.WriteInt32((int)(account?.RoleExp ?? 0))),                                    // RoleExp (int32)
                    .. account?.Events is { SexChanged: > 0 and var changed } ? new (uint, Action<BitWriter>)[] { (74u, w => w.WriteUInt64((ulong)ServerTime.Local(changed))) } : [], // RoleSexChangedTime: the client counts the wait from it (E-142)
                    .. claimedLevels.Count == 0 ? new (uint, Action<BitWriter>)[0] : [(75u, w =>                                                      // AwardGetedLevels: account levels already claimed
                    {
                        w.WriteUInt16((ushort)claimedLevels.Count);
                        for (int i = 0; i < claimedLevels.Count; i++)
                        {
                            w.WritePackedUInt32((uint)(i + 1));
                            w.WriteInt32(claimedLevels[i]);
                        }
                        w.WritePackedUInt32(0);
                    })],
                    .. account?.Sex == 1 ? new (uint, Action<BitWriter>)[] { (77u, w => w.WriteBits(1, 2)) } : [], // RoleSex: only the male value is sent (F-170)
                    (78u, w =>                                                      // EquippedPlayers = active 4-member formation
                    {
                        w.WriteUInt16((ushort)equippedPawnGuids.Count);
                        for (int i = 0; i < equippedPawnGuids.Count; i++)
                        {
                            w.WritePackedUInt32((uint)(i + 1));
                            w.WritePackedUInt64(equippedPawnGuids[i]);
                        }
                        w.WritePackedUInt32(0);
                    }),
                    (82u, w => w.WriteUInt32(1)),                                   // CurrCharacterNetID.solt
                    (83u, w => w.WriteUInt32(1)),                                   // CurrCharacterNetID.serial
                    // Without a portrait the menu always shows the male protagonist (F-176).
                    .. account is not null && _replicationOptions.GameData is { } tables ? new (uint, Action<BitWriter>)[]
                    {
                        (ProfileSystem.AvatarHandle, w => WriteFName(w, ProfileSystem.Avatar(tables, account))),
                        (ProfileSystem.FrameHandle, w => WriteFName(w, ProfileSystem.Frame(tables, account))),
                        (ProfileSystem.BackgroundHandle, w => WriteFName(w, ProfileSystem.Background(tables, account))),
                    } : [],
                    .. account is not null && _replicationOptions.GameData is { } titles && ProfileSystem.Title(titles, account) is { } title
                        ? new (uint, Action<BitWriter>)[] { (ProfileSystem.TitleHandle, w => WriteFName(w, title)) } : [],
                ];
                var packet = ActorPropertyPacket.Create(state.BasisPacket, outgoing.Sequence,
                    outgoing.ClientAck, outgoing.ClientHistory, actor.ChannelIndex,
                    (actor.ReliableSequence + 1) & 0x3FF, fields,
                    (int)(_uptime.ElapsedMilliseconds & 0x3FF), outgoing.FrameTime);
                await SendReliableAsync(endpoint, state, outgoing.Sequence, packet, ct);
            }

            const int playerStateFunctionCount = 907;
            // PS actor open=base, PS identity properties=base+1; first PS RPC at base+2.
            int psNextSeq = (psActor.ReliableSequence + 2) & 0x3FF;

            // The hour that the player left: without it the client runs from 10:00 to the hour of the quests. It goes before them, as in the
            // official login: once a quest holds the hour the client drops this message (0x8E5F5C0, F-346).
            if (_replicationOptions.GetPlayerProfile() is { } sleeper)
            {
                var hour = QuestSystem.DayTime(sleeper, _replicationOptions.GameData);
                var hourBlock = ActorRpcPacket.Block(hour.Function, playerStateFunctionCount, w => hour.Args(new RpcWriter(w)));
                var o = state.ReserveActorPacket();
                await SendReliableAsync(endpoint, state, o.Sequence, ActorRpcPacket.CreatePart(state.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                    psActor.ChannelIndex, psNextSeq, hourBlock, 0, (int)(_uptime.ElapsedMilliseconds & 0x3FF), o.FrameTime), ct);
                psNextSeq = (psNextSeq + 1) & 0x3FF;
                log($"[{endpoint}] hour of the day told");
            }

            // Finished quests (394) and then those in progress: the snapshot (380), or the empty ClientReliableQuestInfo (393, six
            // default params) without any, as the official server does (F-217). They initialise UHTQuestComponent; without them the
            // client's QuestReady loading task never completes and the loading screen stays at 100 % (F-149).
            var (submittedQuests, chapterLines) = _replicationOptions.GetFinishedQuests();
            var submitted = QuestSnapshot.Submitted(submittedQuests);
            var submittedBlock = ActorRpcPacket.Block(submitted.Function, playerStateFunctionCount, w => submitted.Args(new RpcWriter(w)));
            for (int part = 0; part < ActorRpcPacket.Parts(submittedBlock); part++)
            {
                var o = state.ReserveActorPacket();
                await SendReliableAsync(endpoint, state, o.Sequence, ActorRpcPacket.CreatePart(state.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                    psActor.ChannelIndex, psNextSeq, submittedBlock, part, (int)(_uptime.ElapsedMilliseconds & 0x3FF), o.FrameTime), ct);
                psNextSeq = (psNextSeq + 1) & 0x3FF;
            }
            log($"[{endpoint}] finished quests told: {submittedQuests.Count} in {ActorRpcPacket.Parts(submittedBlock)} parts");
            if (chapterLines.Count > 0)
            {
                var chapters = QuestSnapshot.ChapterMessage(chapterLines);
                var chapterBlock = ActorRpcPacket.Block(chapters.Function, playerStateFunctionCount, w => chapters.Args(new RpcWriter(w)));
                for (int part = 0; part < ActorRpcPacket.Parts(chapterBlock); part++)
                {
                    var o = state.ReserveActorPacket();
                    await SendReliableAsync(endpoint, state, o.Sequence, ActorRpcPacket.CreatePart(state.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                        psActor.ChannelIndex, psNextSeq, chapterBlock, part, (int)(_uptime.ElapsedMilliseconds & 0x3FF), o.FrameTime), ct);
                    psNextSeq = (psNextSeq + 1) & 0x3FF;
                }
                log($"[{endpoint}] chapters told: {chapterLines.Count}");
            }

            StateRpc? snapshot = _replicationOptions is { GameData: { } tasks } && _replicationOptions.GetPlayerProfile() is { Sandbox: false } doing
                ? QuestSnapshot.Login(tasks, doing) : null;
            if (snapshot is not null)
            {
                var block = ActorRpcPacket.Block(snapshot.Function, playerStateFunctionCount, w => snapshot.Args(new RpcWriter(w)));
                for (int part = 0; part < ActorRpcPacket.Parts(block); part++)
                {
                    var o = state.ReserveActorPacket();
                    await SendReliableAsync(endpoint, state, o.Sequence, ActorRpcPacket.CreatePart(state.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                        psActor.ChannelIndex, psNextSeq, block, part, (int)(_uptime.ElapsedMilliseconds & 0x3FF), o.FrameTime), ct);
                    psNextSeq = (psNextSeq + 1) & 0x3FF;
                }
                log($"[{endpoint}] quests in progress told: {string.Join(", ", _replicationOptions.GetPlayerProfile()!.Quests!.Select(q => q.QuestId))}");
            }
            else
            {
                var questInfoOut = state.ReserveActorPacket();
                var questInfoPacket = ActorRpcPacket.Create(state.BasisPacket, questInfoOut.Sequence,
                    questInfoOut.ClientAck, questInfoOut.ClientHistory, psActor.ChannelIndex,
                    psNextSeq, functionIndex: 393, functionCount: playerStateFunctionCount,
                    writeArgs: null, jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF),
                    frameTime: questInfoOut.FrameTime, defaultParamCount: 6);
                await SendReliableAsync(endpoint, state, questInfoOut.Sequence, questInfoPacket, ct);
                psNextSeq = (psNextSeq + 1) & 0x3FF;
            }

            // The phone: chats that were waiting for the player to enter, before its contacts are sent (F-212).
            if (_replicationOptions is { GameData: { } phone, Database: { } accounts, PlayerUid: { } owner })
                accounts.Update(owner, p => StoreSystem.Refresh(phone, HomeSystem.Refresh(phone, NetFishingSystem.Refresh(phone, FishingSystem.Refresh(phone, LikeabilitySystem.Enter(phone, ModuleSystem.Repair(phone, p, Random.Shared), DateTimeOffset.Now), DateTimeOffset.UtcNow, Random.Shared),
                    DateTimeOffset.UtcNow, Random.Shared), DateTimeOffset.UtcNow).Player, DateTimeOffset.UtcNow, Random.Shared, login: true));

            // Unlocked outfits and gliders: without them the client shows as locked what the account owns (F-185).
            var properties = _replicationOptions is { GameData: { } looks } && _replicationOptions.GetPlayerProfile() is { } wearer
                ? AppearanceSystem.Login(looks, wearer) : new StateRpc(AppearanceSystem.PropertiesFn, w => w.EmptyArray());
            var propertyBlock = ActorRpcPacket.Block(properties.Function, playerStateFunctionCount, w => properties.Args(new RpcWriter(w)));
            for (int part = 0; part < ActorRpcPacket.Parts(propertyBlock); part++)
            {
                var o = state.ReserveActorPacket();
                await SendReliableAsync(endpoint, state, o.Sequence, ActorRpcPacket.CreatePart(state.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                    psActor.ChannelIndex, psNextSeq, propertyBlock, part, (int)(_uptime.ElapsedMilliseconds & 0x3FF), o.FrameTime), ct);
                psNextSeq = (psNextSeq + 1) & 0x3FF;
            }

            // Send AHTPlayerState::ClientDataLayerRPC (1.5.5 fn=265, verified against official capture ch4[16..17],
            // ch4[24..25], ch4[28..34], and HT-official-155.dec.log lines 2026..2037) to initialize Activity DataLayers
            // so HTPlayerController::OnCheckStreamingLevelLoadState passes GetHasInitActivityDataLayer!
            // 1) TailType=43 (0x2b): InitActivityDataLayer(int32(0), TArray<FName>(["DataLayer_6ABFD5074BF8ADC7C59E1990DE279E6A"]))
            var initDlOut = state.ReserveActorPacket();
            var initDlPacket = ActorRpcPacket.Create(state.BasisPacket, initDlOut.Sequence,
                initDlOut.ClientAck, initDlOut.ClientHistory, psActor.ChannelIndex,
                psNextSeq, functionIndex: 271, functionCount: playerStateFunctionCount,
                writeArgs: w => WriteDataLayerInitRpcMessage(w, 0, city ? ["DataLayer_6ABFD5074BF8ADC7C59E1990DE279E6A"] : [], 43),
                jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF),
                frameTime: initDlOut.FrameTime);
            await SendReliableAsync(endpoint, state, initDlOut.Sequence, initDlPacket, ct);
            psNextSeq = (psNextSeq + 1) & 0x3FF;

            // 2) TailType=39 (0x27): AddLocalActiveDataLayerNames for initial active DataLayers
            // An account in the story gets the layers of its own quests instead of those of an advanced account (F-164).
            var story = _replicationOptions.GetPlayerProfile() is { Sandbox: false, TutorialSkipped: false } storyPlayer ? storyPlayer : null;
            string[] initialActiveDataLayers = !city ? [] : story is not null
                ? ["DataLayer_DD1E45594A2C537C6EC21F946ADC6000", "DataLayer_A703FAFC4BC38615B7590786E5974422"] :
            [
                "DataLayer_DD1E45594A2C537C6EC21F946ADC6000",
                "DataLayer_A703FAFC4BC38615B7590786E5974422",
                "DataLayer_6402F08B460E8D0BA3AB56B5D08B8954",
                "DataLayer_5E30BA4B4F65A95D9DB520BFA64F207A",
                "DataLayer_7C7A759E4CFC0ECCC6CA2FB838834BE0",
                "DataLayer_6242C33245AB323B6515BDA133481150",
                "DataLayer_01151CFD42E938F44C8B68B808D892C5",
            ];
            foreach (string dlName in initialActiveDataLayers)
            {
                var addDlOut = state.ReserveActorPacket();
                var addDlPacket = ActorRpcPacket.Create(state.BasisPacket, addDlOut.Sequence,
                    addDlOut.ClientAck, addDlOut.ClientHistory, psActor.ChannelIndex,
                    psNextSeq, functionIndex: 271, functionCount: playerStateFunctionCount,
                    writeArgs: w => WriteDataLayerSingleFNameRpcMessage(w, dlName, 39),
                    jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF),
                    frameTime: addDlOut.FrameTime);
                await SendReliableAsync(endpoint, state, addDlOut.Sequence, addDlPacket, ct);
                psNextSeq = (psNextSeq + 1) & 0x3FF;
                await Task.Delay(3, ct);
            }

            // 3) TailType=42 (0x2a): RemoveLocalLoadedDataLayerName for unloaded DataLayers
            string[] initialRemovedLoadedDataLayers = !city ? [] : story is not null
                ? ["DataLayer_6ABFD5074BF8ADC7C59E1990DE279E6A", "DataLayer_843EE3904E1E56A4F9B8BFB67668019A", "DataLayer_9CBF229B49CD89BC8CA25B9DC5B237DC"] :
            [
                "DataLayer_6ABFD5074BF8ADC7C59E1990DE279E6A",
                "DataLayer_B0DF8D7E40A99A79E62553849DCB60E2",
                "DataLayer_21F715874FBE70F24D562DAE342F79A7",
                "DataLayer_B715F0B1462BCA8BD4B4F6920187E2C7",
                "DataLayer_AF131D1C4B06D12B93E2E992DAF06C1D",
                "DataLayer_843EE3904E1E56A4F9B8BFB67668019A",
                "DataLayer_CBA0788D42C9B15A803F2F8B6015A7B7",
                "DataLayer_65F50C194E20AAF448A5569F0BEC6144",
            ];
            foreach (string dlName in initialRemovedLoadedDataLayers)
            {
                var remDlOut = state.ReserveActorPacket();
                var remDlPacket = ActorRpcPacket.Create(state.BasisPacket, remDlOut.Sequence,
                    remDlOut.ClientAck, remDlOut.ClientHistory, psActor.ChannelIndex,
                    psNextSeq, functionIndex: 271, functionCount: playerStateFunctionCount,
                    writeArgs: w => WriteDataLayerSingleFNameRpcMessage(w, dlName, 42),
                    jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF),
                    frameTime: remDlOut.FrameTime);
                await SendReliableAsync(endpoint, state, remDlOut.Sequence, remDlPacket, ct);
                psNextSeq = (psNextSeq + 1) & 0x3FF;
                await Task.Delay(3, ct);
            }

            await Task.Delay(5, ct);
            var initDoneOut = state.ReserveActorPacket();
            var initDonePacket = ActorRpcPacket.Create(state.BasisPacket, initDoneOut.Sequence,
                initDoneOut.ClientAck, initDoneOut.ClientHistory, psActor.ChannelIndex,
                psNextSeq, functionIndex: 170, functionCount: playerStateFunctionCount,
                writeArgs: null, jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF),
                frameTime: initDoneOut.FrameTime, defaultParamCount: 0);
            await SendReliableAsync(endpoint, state, initDoneOut.Sequence, initDonePacket, ct);
            psNextSeq = (psNextSeq + 1) & 0x3FF;

            // Teams, current party and active team index (UHTInventoryComponent on ch4, NetGUID=10).
            var formations = _replicationOptions.GetFormations();
            int formationCount = Math.Min(formations.Formations[formations.Active].Characters.Count, 4);
            var session = new WorldSession(endpoint, state, _replicationOptions.PlayerRoleId)
            {
                Map = _replicationOptions.EntryMap,
                Roster = ownedCharacters,
                Trial = _replicationOptions.GetTrial(),
                BaseReliableSequence = baseReliable,
                Formations = formations,
                ActivePawnGuid = pawnActor.ActorGuid,
                EquippedPawnGuids = equippedPawnGuids,
            };
            session.Energy.Load((_replicationOptions.GetPlayerProfile()?.Characters ?? []).Select(c => KeyValuePair.Create(c.CharacterId, c.Energy)));
            session.SetChannelReliableSequence(psActor.ChannelIndex, psNextSeq);
            await SendPartyItemsAsync(session, ct, exportComponent: true); // the party goes before the teams, as in the official entry
            await SendFormationsAsync(session, ct);
            await SendFormationIndexAsync(session, -1, ct);
            psNextSeq = session.NextReliableSequence(psActor.ChannelIndex);

            // Fase 2: Enable all feature switches (SwitchID 0..127 -> Client_SyncSwitches fn=190) immediately.
            // The 93 FunctionUnlock RPCs and force-guide completion are sent after the 6.5s map-load wait
            // so ch4 never drops UDP packets while the client main thread freezes loading XL_map_bigworld_test.
            psNextSeq = await FunctionUnlockSystem.SendSyncSwitchesAsync(
                _udp!, endpoint, state, psActor.ChannelIndex, psNextSeq,
                () => (int)(_uptime.ElapsedMilliseconds & 0x3FF), ct);
            var functionIds = _replicationOptions.GetUnlockedFunctions();
            // An account that plays the story sees the guides it has not finished; the official one starts with none.
            IReadOnlyList<string> guideIds = _replicationOptions.GetPlayerProfile() is { TutorialSkipped: false, Sandbox: false } storyAccount
                ? storyAccount.FinishedGuides ?? [] : _replicationOptions.GameData?.GuideIds ?? [];

            var formationPawns = new List<FormationPawnEntry>
            {
                new(pawnActor.ChannelIndex, pawnActor.ActorGuid, ownedCharacters[0].CharacterId, 1u, 1u),
            };
            foreach (var (benchActor, charId, serial) in benchActors)
                formationPawns.Add(new(benchActor.ChannelIndex, benchActor.ActorGuid, charId, 1u, serial));

            session.FormationPawns = formationPawns;
            session.SetChannelReliableSequence(pcActor.ChannelIndex, pcReliableSeq);
            session.SetChannelReliableSequence(psActor.ChannelIndex, psNextSeq);
            session.SetChannelReliableSequence(pawnActor.ChannelIndex, (pawnActor.ReliableSequence + 1) & 0x3FF);
            session.SetChannelReliableSequence(GameStateChannel, (session.BaseReliableSequence + 1) & 0x3FF);
            foreach (var (benchActor, _, _) in benchActors)
                session.SetChannelReliableSequence(benchActor.ChannelIndex, (benchActor.ReliableSequence + 1) & 0x3FF);
            _sessions[endpoint] = session;
            // The client already asks to hide levels while the first actors are being sent.
            await ReadEarlyPacketsAsync(session);
            await SendOutgoingAsync(session, PlaceState(session), ct);
            if (_replicationOptions is { GameData: { } homes } && _replicationOptions.GetPlayerProfile() is { } tenant && HomeSystem.Of(tenant).Houses.Count > 0) await SendOutgoingAsync(session, [HomeSystem.Rooms(homes, tenant)], ct);

            log($"[{endpoint}] world initial state sent ({5 + benchActors.Count} actors, {1 + initialActiveDataLayers.Length + initialRemovedLoadedDataLayers.Length} DataLayer RPCs, {ownedCharacters.Count} chars, {formationCount}-char formation, {functionIds.Count} functions)");

            // ch4 (player state with its inventory component) and the controlled pawn must be loaded before the inventory
            // and possession RPCs refer to them. The client says when: a fixed time kept it on the loading screen (E-103).
            var waiting = System.Diagnostics.Stopwatch.StartNew();
            if (await Task.WhenAny(session.CharacterLoaded.Task, Task.Delay(EntryDelay, ct)) == session.CharacterLoaded.Task)
                await Task.Delay(200, ct);
            ct.ThrowIfCancellationRequested();
            log($"[{endpoint}] character {(session.CharacterLoaded.Task.IsCompleted ? "loaded" : "not announced")} after {waiting.Elapsed.TotalSeconds:0.0} s");
            if (!_controlStates.TryGetValue(endpoint, out var stillCurrent) || !ReferenceEquals(stillCurrent, state))
                return;

            // The session answers the player since it was registered: from here on every number of a channel comes from it (E-41).
            await FunctionUnlockSystem.SendGuidesAsync(
                _udp!, endpoint, state, psActor.ChannelIndex, () => session.NextReliableSequence(psActor.ChannelIndex), guideIds,
                _replicationOptions.GetPlayerProfile()?.Events?.Guides ?? [], () => (int)(_uptime.ElapsedMilliseconds & 0x3FF), ct);

            await InventorySystem.SendInitialCharacterInventoryAsync(
                _udp!, endpoint, state, pcActor.ChannelIndex, parts => session.NextReliableSequence(pcActor.ChannelIndex, parts),
                inventoryComponentGuid: CharacterSystem.InventoryComponentGuid, ownedCharacters, formationPawns.Count,
                () => (int)(_uptime.ElapsedMilliseconds & 0x3FF), ct,
                _replicationOptions.GameData?.CharacterAbilities,
                _replicationOptions.GetCharacterProgress,
                _replicationOptions.GetPlayerProfile()?.Forks,
                _replicationOptions.GameData is { } itemTables ? _replicationOptions.GetPlayerProfile()?.Items?.Where(i => !CosmeticSystem.Hidden(itemTables, i.ItemId)).ToList() : null,
                _replicationOptions.GetPlayerProfile()?.Modules);

            // Replicate subobject "AttributeSet" (100% bit-exact verified in official 1.5.5 capture pkt#57/76/111/133)
            // and "AbilitySystemComponent" (handles 6=OwnerActor, 7=AvatarActor, 15=SpawnedAttributes, 18..24 stats,
            // plus Custom Delta Property field=7 ActivatableAbilities granting real GA_* Melee/Evade/Skill/Ultra/Appear/QTE/PerfectEvade
            // verified 100% bit-exact in official 1.5.5 capture pkt#57 & pkt#76) on all 4 formation pawns.
            foreach (var entry in session.FormationPawns)
            {
                await SendPawnAttributesAsync(session, entry, ct);
                await OpenWeaponAsync(session, entry, ct);
            }

            // Send AHTPlayerState::Client_InitialRPCsFinished (ch4 fn=167) right after AttributeSet &
            // AbilitySystemComponent (matching official 1.5.5 S2C pkt#457) so WaitServerReadyRPC always flips to 0.
            var postInitDoneOut = state.ReserveActorPacket();
            var postInitDonePacket = ActorRpcPacket.Create(state.BasisPacket, postInitDoneOut.Sequence,
                postInitDoneOut.ClientAck, postInitDoneOut.ClientHistory, psActor.ChannelIndex,
                session.NextReliableSequence(psActor.ChannelIndex), functionIndex: 170, functionCount: playerStateFunctionCount,
                writeArgs: null, jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF),
                frameTime: postInitDoneOut.FrameTime, defaultParamCount: 0);
            await SendReliableAsync(endpoint, state, postInitDoneOut.Sequence, postInitDonePacket, ct);

            // The main screen writes this text only when it is made: after the unlocks it came too late (F-308).
            await SendStateRpcAsync(session, NoticeSystem.Beside(), ct);
            await SendOutgoingAsync(session, [AppearanceSystem.Menus(_replicationOptions.GetUnlockedFunctions())], ct);

            // Official login possession (capture 28/11, F-130): ClientSetViewTarget(pawn) and
            // ClientSetCameraMode before ClientRestart. Mint never sent these two.
            foreach (var (fn, args) in new (int, Action<BitWriter>)[]
            {
                (CharacterSystem.ClientSetViewTargetFn, w => CharacterSystem.WriteViewTargetArgs(w, pawnActor.ActorGuid)),
                (CharacterSystem.ClientSetCameraModeFn, CharacterSystem.WriteCameraModeArgs),
            })
            {
                var o = state.ReserveActorPacket();
                var pkt = ActorRpcPacket.Create(state.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                    pcActor.ChannelIndex, session.NextReliableSequence(pcActor.ChannelIndex), functionIndex: fn, functionCount: CharacterSystem.PlayerControllerFunctionCount, writeArgs: args,
                    jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF), frameTime: o.FrameTime);
                await SendReliableAsync(endpoint, state, o.Sequence, pkt, ct);
            }

            var restartOutgoing = state.ReserveActorPacket();
            var restartPacket = ActorRpcPacket.Create(state.BasisPacket, restartOutgoing.Sequence,
                restartOutgoing.ClientAck, restartOutgoing.ClientHistory, pcActor.ChannelIndex,
                session.NextReliableSequence(pcActor.ChannelIndex), functionIndex: 42, functionCount: CharacterSystem.PlayerControllerFunctionCount, pawnGuid: pawnActor.ActorGuid,
                jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF), frameTime: restartOutgoing.FrameTime);
            await SendReliableAsync(endpoint, state, restartOutgoing.Sequence, restartPacket, ct);

            var restart2Outgoing = state.ReserveActorPacket();
            var restart2Packet = ActorRpcPacket.Create(state.BasisPacket, restart2Outgoing.Sequence,
                restart2Outgoing.ClientAck, restart2Outgoing.ClientHistory, pcActor.ChannelIndex,
                session.NextReliableSequence(pcActor.ChannelIndex), functionIndex: 43, functionCount: CharacterSystem.PlayerControllerFunctionCount, pawnGuid: pawnActor.ActorGuid,
                jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF), frameTime: restart2Outgoing.FrameTime);
            await SendReliableAsync(endpoint, state, restart2Outgoing.Sequence, restart2Packet, ct);

            // The official login does not send ClientFunctionUnlock: what is open goes in FunctionUnlockArray (E-141); the forced
            // 93-packet unlock burst is intentionally omitted (see comment at the end of this method).
            session.InitialSyncComplete = true;
            await ReadEarlyPacketsAsync(session);
            _earlyPackets.TryRemove(endpoint, out _);
            await AnswerLevelsAsync(session, []);
            if (city) _ = RefreshStreetItemsAsync(session);
            _ = SendClockAsync(session);
            await FitBornEffectsAsync(session);
            await FitStoryEffectsAsync(session);
            await SendHeartbeatResponseAsync(session, ct);
            log($"[{endpoint}] character inventory ({ownedCharacters.Count} chars), abilities & possession sent (Pawn NetGUID={pawnActor.ActorGuid})");

            // Official capture does not send ClientCheckAllCharacterChangeFinish (ch4 fn=241) at login;
            // the former 0/6s/OnClientInWorld confirms were speculative and are removed for the 1.6.0 client.
            _ = Task.Run(async () =>
            {
                try
                {
                    // Like the official server (ClientRetryClientRestart x2 at login), re-send the possession
                    // retry for the current pawn once the client is past map loading. This replaces the old
                    // switch-to-another-character-and-back cycle (F-129): same readiness effect, no visible switch.
                    await Task.Delay(10000, ct);
                    if (session.Drone is not null || session.Spectator is not null) return;
                    await CharacterSystem.SendPossessionAsync(_udp!, session, session.ActivePawnGuid,
                        () => (int)(_uptime.ElapsedMilliseconds & 0x3FF), ct);
                    log($"[{endpoint}] official possession re-sent for active pawn (fn=53/47/42, Pawn NetGUID={session.ActivePawnGuid})");
                }
                catch (Exception) { }
            }, CancellationToken.None);

            await SendQuestsAsync(session, ct);
            // The red marks go once the menus they belong to are open: the client drops those it gets before (E-21).
            if (_replicationOptions is { MenusOpened: { } menusOpened, PlayerUid: { } marked }) await menusOpened(marked, ct);
            await ApplyAsync(session, "arrival", p => _replicationOptions.GameData is { } tables ? QuestSystem.Arrive(tables, p, Random.Shared) : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is SocketException or InvalidDataException or ArgumentException or FormatException)
        {
            _worldSpawnStarted.TryRemove(endpoint, out _);
            log($"[{endpoint}] initial Actor replication failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>GameplayAttributeSet values of a character, in ascending order.</summary>
    /// <param name="all">Also those that weapon and modules do not change now: they could have changed them before.</param>
    static List<(uint Handle, Action<BitWriter> WritePayload)> AttributeFields(CharacterStats stats, bool all = false)
    {
        var attributeFields = new List<(uint Handle, Action<BitWriter> WritePayload)>();
        // 1.6.0 handles by attribute name (F-149); 1.5.5 used 37/41/99/173/183/193/195/199 from ChargeGet on.
        (uint Handle, float Value)[] own =
        [
            (1, stats.BaseHp),   // HPMaxBase
            (21, stats.BaseAtk), // AtkBase, with the weapon
            (49, stats.ChargeMax),
            (201, stats.BaseDef),
            (275, 1f),    // UnbalAccrueEfficiencyBase
            (285, 100f),  // UnbalReduceNatur
            (295, 10f),   // TenacityRecoverSpeed
            (297, 3f),    // TenacityResetTime
            (301, 100f),  // SatietyMax
        ];
        foreach (var (handle, value) in own.Concat(AttributeSystem.Shared.Select(a => (a.Handle, Value: a.Own + stats.Added.GetValueOrDefault(a.Name)))
            .Where(a => all || a.Value != 0)).OrderBy(a => a.Item1))
        {
            uint bits = BitConverter.SingleToUInt32Bits(value);
            attributeFields.Add((handle, w => w.WriteUInt32(bits)));      // BaseValue
            attributeFields.Add((handle + 1, w => w.WriteUInt32(bits)));  // CurrentValue
        }
        return attributeFields;
    }

    /// <summary>UniqueId of the carried Fork in HTCharacterAttributeSet.</summary>
    static IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> ForkFields(uint serial) =>
    [
        (8u, w => w.WriteUInt32(serial == 0 ? 0 : InventorySystem.ForkSolt)),
        (9u, w => w.WriteUInt32(serial)),
    ];

    /// <summary>AbilitySystemComponent values that the character panel reads (F-136), at full charge.</summary>
    const uint HealthHandle = 18; // HPCurrent
    static IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> PanelFields(CharacterStats stats, float health, float energy) =>
        new (uint Handle, float Value)[]
        {
            (HealthHandle, health),
            (19, stats.Hp),  // MaxHP
            (20, stats.Hp),  // MaxHPTemp
            (21, 0f),        // SatietyCurrent: with an empty stomach. At SatietyMax the client lets nobody eat (E-144)
            (23, stats.Atk), // Atk
            (AbilitySystem.EnergyHandle, energy), // ChargeCurrent
        }.Select(f => (f.Handle, (Action<BitWriter>)(w => w.WriteUInt32(BitConverter.SingleToUInt32Bits(f.Value))))).ToList();

    /// <summary>What the character has in its ring gauge, if anything.</summary>
    IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> RingField(WorldSession session, string characterId) =>
        session.Ring.Of(characterId, AbilitySystem.RingMax) is > 0 and var value && _replicationOptions.GameData?.Abilities.Element(characterId) is > 0 and int element
            ? [(AbilitySystem.RingHandle + (uint)element - 1, w => w.WriteUInt32(BitConverter.SingleToUInt32Bits(value)))] : [];

    /// <summary>Bytes of names that fit next to the abilities themselves.</summary>
    const int LastNames = 560;

    /// <summary>Attributes, equipped Fork and abilities of one party pawn (same subobjects as the official server).</summary>
    async Task SendPawnAttributesAsync(WorldSession session, FormationPawnEntry entry, CancellationToken ct)
    {
        var endpoint = session.Endpoint;
        var state = session.Control;
        ulong attrGuid = session.AllocateDynamicGuid();
        ulong ascGuid = session.AllocateDynamicGuid();
        ulong htAttrGuid = session.AllocateDynamicGuid();
        session.PawnSubobjects[entry.ActorGuid] = (attrGuid, ascGuid, htAttrGuid);
        var pawnAbilities = GetCharacterAbilitySpecs(entry.CharacterId);
        var exportsFirstHalf = new List<(ulong ObjectGuid, ulong PackageGuid, string ObjectName, string PackagePath)>();
        var exportsMiddle = new List<(ulong ObjectGuid, ulong PackageGuid, string ObjectName, string PackagePath)>();
        var exportsSecondHalf = new List<(ulong ObjectGuid, ulong PackageGuid, string ObjectName, string PackagePath)>();
        var abilityGuids = new List<(ulong CdoGuid, int InputId)>();
        // Up to 13 abilities: each packet of the pawn carries a part of their names, or the last one would not fit (E-135).
        int last = pawnAbilities.Count;
        for (int bytes = 0; last > 4 && (bytes += pawnAbilities[last - 1].PackagePath.Length + pawnAbilities[last - 1].ObjectName.Length + 24) <= LastNames;) last--;
        for (int i = 0; i < pawnAbilities.Count; i++)
        {
            ulong cdoGuid = session.AllocateStaticGuid();
            ulong pkgGuid = session.AllocateStaticGuid();
            var (pkgPath, objName, inputId) = pawnAbilities[i];
            abilityGuids.Add((cdoGuid, inputId));
            if (i < 4)
                exportsFirstHalf.Add((cdoGuid, pkgGuid, objName, pkgPath));
            else if (i < last)
                exportsMiddle.Add((cdoGuid, pkgGuid, objName, pkgPath));
            else
                exportsSecondHalf.Add((cdoGuid, pkgGuid, objName, pkgPath));
        }

        // GameplayAttributeSet (usmap): handle -> property, each a GameplayAttributeData
        // (BaseValue + CurrentValue, two floats = 64 bits). Handles must be ascending.
        // The 1.5.5 GameplayAttributeSet handles (HPMaxBase=0, AtkBase=12, ...) no longer match this
        // build: the client logs "non custom delta property value HPMaxBase ... Error reading payload"
        // and drops the block (F-133). The official server sends no values here (the client computes
        // them from level + Fork), so only the subobject export is sent (SpawnedAttributes references it).
        // This build's GameplayAttributeSet RepLayout (official capture 28/11, F-134): every attribute is
        // two float handles (BaseValue, CurrentValue). Values = character base + level + breakthrough rows
        // (F-153) plus the constants the official sends.
        var stats = _replicationOptions.GetCharacterStats(entry.CharacterId);
        var attributeFields = AttributeFields(stats);

        var attrOut = state.ReserveActorPacket();
        int chSeq = session.NextReliableSequence(entry.ChannelIndex);
        var attrPacket = ActorPropertyPacket.CreateSubobject(
            state.BasisPacket, attrOut.Sequence, attrOut.ClientAck, attrOut.ClientHistory,
            channelIndex: entry.ChannelIndex, reliableSequence: chSeq,
            subobjectGuid: attrGuid, outerActorGuid: entry.ActorGuid,
            subobjectName: "AttributeSet",
            fields: attributeFields,
            jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF), frameTime: attrOut.FrameTime,
            extraExports: exportsFirstHalf);
        await SendReliableAsync(endpoint, state, attrOut.Sequence, attrPacket, ct);

        // HTCharacterAttributeSet (class HTPlayerAttributeSet): the official server replicates only
        // handles 8/9 = UniqueId (solt, serial) of the equipped Fork (89-bit block, F-123/F-132).
        // The client computes HP/ATK/DEF from it; without it the party pawns show Mint's fake values.
        uint forkSerial = _replicationOptions.GetCharacterProgress(entry.CharacterId).ForkSerial ?? entry.Serial;
        var htAttrOut = state.ReserveActorPacket();
        int htAttrSeq = session.NextReliableSequence(entry.ChannelIndex);
        var htAttrPacket = ActorPropertyPacket.CreateSubobject(
            state.BasisPacket, htAttrOut.Sequence, htAttrOut.ClientAck, htAttrOut.ClientHistory,
            channelIndex: entry.ChannelIndex, reliableSequence: htAttrSeq,
            subobjectGuid: htAttrGuid, outerActorGuid: entry.ActorGuid,
            subobjectName: "HTCharacterAttributeSet",
            fields: ForkFields(forkSerial),
            jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF), frameTime: htAttrOut.FrameTime,
            extraExports: exportsMiddle);
        await SendReliableAsync(endpoint, state, htAttrOut.Sequence, htAttrPacket, ct);

        int baseHandle = session.AllocateAbilityHandles(abilityGuids.Count);
        session.Abilities[ascGuid] = new AbilitySystem.State(entry.CharacterId, entry.ActorGuid, baseHandle,
            [.. pawnAbilities.Select((a, i) => new AbilitySystem.Granted(a.PackagePath[(a.PackagePath.LastIndexOf('/') + 1)..], a.InputId, abilityGuids[i].CdoGuid))]);
        if (pawnAbilities.Any(a => a.PackagePath.EndsWith("/" + AbilitySystem.SkillUses.Skill, StringComparison.OrdinalIgnoreCase)))
            session.Abilities[ascGuid].Uses = new AbilitySystem.SkillUses();
        ulong pawnGuidForAbilities = entry.ActorGuid;
        var ascOut = state.ReserveActorPacket();
        int ascSeq = session.NextReliableSequence(entry.ChannelIndex);
        var ascPacket = ActorPropertyPacket.CreateSubobject(
            state.BasisPacket, ascOut.Sequence, ascOut.ClientAck, ascOut.ClientHistory,
            channelIndex: entry.ChannelIndex, reliableSequence: ascSeq,
            subobjectGuid: ascGuid, outerActorGuid: entry.ActorGuid,
            subobjectName: "AbilitySystemComponent",
            fields:
            [
                (6u, w => w.WritePackedUInt64(pawnGuidForAbilities)),  // OwnerActor
                (7u, w => w.WritePackedUInt64(pawnGuidForAbilities)),  // AvatarActor
                (15u, w =>                                             // SpawnedAttributes = [AttributeSet]
                {
                    w.WriteUInt16(1);
                    w.WritePackedUInt32(1);
                    w.WritePackedUInt64(attrGuid);
                    w.WritePackedUInt32(0);
                }),
                .. PanelFields(stats, session.Battle.HealthOf(entry.CharacterId, stats.Hp), session.Energy.Of(entry.CharacterId, stats.ChargeMax)),
                .. RingField(session, entry.CharacterId),
            ],
            jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF), frameTime: ascOut.FrameTime,
            extraExports: exportsSecondHalf,
            writeAfterRepLayout: w => WriteActivatableAbilitiesDelta(w, pawnGuidForAbilities, abilityGuids, baseHandle));
        await SendReliableAsync(endpoint, state, ascOut.Sequence, ascPacket, ct);
        await OpenGaugeAsync(session, entry);
        // The client has no uses of its own until the server tells them: it could not even spend the first (F-306).
        if (session.Abilities[ascGuid].Uses is { } full) await SendPawnRpcAsync(session, entry, AbilitySystem.SkillUses.Fn, full.Message(UseSeconds, null));
    }

    /// <summary>Initial properties of an off-field party pawn, sent inside its open bunch.</summary>
    IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> BenchPawnFields(ulong actorGuid, uint serial, string characterId) =>
    [
        (2u, w => w.WriteBit(true)),                           // AActor::bHidden (off-field party member)
        (5u, w => w.WriteSerializeInt(2, 5)),                  // RemoteRole = ROLE_AutonomousProxy
        (13u, w => w.WritePackedUInt64(CharacterSystem.PlayerControllerGuid)),    // Owner = PlayerController
        (14u, w => w.WriteSerializeInt(3, 5)),                 // Role = ROLE_Authority
        (15u, w => w.WritePackedUInt64(actorGuid)), // Instigator = self
        (19u, w => w.WritePackedUInt64(CharacterSystem.PlayerStateGuid)),    // APawn::PlayerState
        (53u, w => w.WriteInt32(_replicationOptions.GetCharacterProgress(characterId).Level)), // AHTCharacter::CharacterLevel
        (91u, w => w.WriteBit(false)),                         // AHTPlayerCharacter::bIsControlledCharacter = false
        (94u, w => w.WriteBit(true)),                          // ServerReadyFlag
        (AppearanceSystem.OutfitHandle, w => WriteFName(w, _replicationOptions.GetCharacterProgress(characterId).Outfit ?? AppearanceSystem.DefaultOutfit)), .. (_replicationOptions.GetCharacterProgress(characterId).Dye is not -1 and var dye ? new (uint, Action<BitWriter>)[] { (AppearanceSystem.DyeHandle, w => w.WriteInt32(dye)) } : []), // FashionDyeData.FashionID
        ..(AppearanceSystem.ActiveDecorations(characterId, _replicationOptions.GetCharacterProgress(characterId).Outfit, _replicationOptions.GetCharacterProgress(characterId).Decorations) is { Count: > 0 } memberDecs
            ? new (uint, Action<BitWriter>)[] { (AppearanceSystem.DecorationHandle, w => AppearanceSystem.WritePawnDecorations(w, memberDecs)) }
            : []),
        (100u, w => w.WriteUInt32(1)),                         // UniqueId.solt (1.6.0 handle)
        (101u, w => w.WriteUInt32(serial)),                    // UniqueId.serial
        ..GlideOf(_replicationOptions.GetCharacterProgress(characterId).Glide), // GlideFashionID
        (103u, w => WriteFName(w, _replicationOptions.GetFork(characterId)?.ForkId ?? InventorySystem.DefaultForkId)), // ForkId (equipped Fork, F-137)
        (105u, w => w.WritePackedUInt64(CharacterSystem.PlayerStateGuid)),   // SavedPlayerState
    ];

    /// <summary>The glider is only named when the character wears one that is not the default, as the official server does (F-314).</summary>
    internal static (uint, Action<BitWriter>)[] GlideOf(string? glide) => glide is null ? [] : [(AppearanceSystem.GlideHandle, w => WriteFName(w, glide))];

    async Task SendReliableAsync(IPEndPoint endpoint, ControlSessionState state, int packetSeq, byte[] packet, CancellationToken ct)
    {
        state.TrackReliablePacket(packetSeq, packet, Environment.TickCount64);
        await _udp!.SendAsync(packet, endpoint, ct);
    }

    async Task ReadEarlyPacketsAsync(WorldSession session)
    {
        while (_earlyPackets.TryGetValue(session.Endpoint, out var early) && early.TryDequeue(out var packet))
            if (_rpcRouter is not null) await _rpcRouter.DispatchPacketAsync(session, packet);
    }

    /// <summary>
    /// Lets the client hide levels that it no longer needs. Without the answer they stay forever, the map never counts
    /// as loaded and every transfer of the story ends in a black screen (F-174).
    /// </summary>
    async Task AnswerLevelsAsync(WorldSession session, IReadOnlyList<LevelRequest> arrived)
    {
        const int maxBits = 7000; // one packet, as the official server does
        if (session.TakeLevelRequests(arrived) is not { } levels) return;
        for (int next = 0; next < levels.Count;)
        {
            var calls = new List<Action<BitWriter>>();
            for (int bits = 0; next < levels.Count; next++)
            {
                var level = levels[next];
                bits += 100 + System.Text.Encoding.UTF8.GetByteCount(level.Package) * 8;
                if (calls.Count > 0 && bits > maxBits) break;
                calls.Add(w => WorldRpcRouter.WriteLevelAnswer(w, level));
            }
            var o = session.Control.ReserveActorPacket();
            var packet = ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                3, session.NextReliableSequence(3), WorldRpcRouter.ClientAckUpdateLevelVisibilityFn, CharacterSystem.PlayerControllerFunctionCount,
                calls[0], JitterClock(), o.FrameTime, firstPresenceBit: false, moreCalls: calls.Skip(1).ToList());
            await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, CancellationToken.None);
        }
        if (session.MarkC2SBunchSeen(3, true, WorldRpcRouter.ServerUpdateLevelVisibilityFn))
            log($"[{session.Endpoint}] answering level visibility requests ({levels.Count} in the first group)");
    }

    async Task SendHeartbeatResponseAsync(WorldSession session, CancellationToken ct)
    {
        if (!session.InitialSyncComplete)
            return;
        var outPkt = session.Control.ReserveActorPacket();
        int psSeq = session.NextReliableSequence(4);
        var pkt = ActorRpcPacket.Create(
            session.Control.BasisPacket, outPkt.Sequence, outPkt.ClientAck, outPkt.ClientHistory,
            channelIndex: 4, reliableSequence: psSeq,
            functionIndex: WorldRpcRouter.ClientHeartbeatResponseFn,
            functionCount: CharacterSystem.PlayerStateFunctionCount,
            writeArgs: null, jitterClockMs: (int)(_uptime.ElapsedMilliseconds & 0x3FF),
            frameTime: outPkt.FrameTime, defaultParamCount: 0);
        await SendReliableAsync(session.Endpoint, session.Control, outPkt.Sequence, pkt, ct);
        if (session.MarkC2SBunchSeen(4, true, WorldRpcRouter.ClientHeartbeatResponseFn))
            log($"[{session.Endpoint}] Client_HeartbeatResponse active (ch4 fn={WorldRpcRouter.ClientHeartbeatResponseFn}, seq={psSeq})");
    }

    /// <summary>Writes an FGameplayAttributeData: BaseValue + CurrentValue (two floats).</summary>
    static void WriteAttr(BitWriter w, float value)
    {
        w.WriteUInt32(BitConverter.SingleToUInt32Bits(value)); // BaseValue
        w.WriteUInt32(BitConverter.SingleToUInt32Bits(value)); // CurrentValue
    }

    List<(string PackagePath, string ObjectName, int InputId)> GetCharacterAbilitySpecs(string characterId)
    {
        const string root = "/Game/Blueprints/Abilities/Player";
        var specs = new List<(string, string, int)>();
        if (_replicationOptions.GameData?.AbilityAssets.TryGetValue(characterId, out var assets) != true || assets is null)
        {
            log($"no ability assets known for character {characterId}");
            return specs;
        }
        foreach (string granted in assets.Granted ?? [])
        {
            int cut = granted.IndexOf('|');
            string package = granted[..cut];
            specs.Add(($"{root}/{package}", $"Default__{package[(package.LastIndexOf('/') + 1)..]}_C", int.Parse(granted[(cut + 1)..], CultureInfo.InvariantCulture)));
        }
        return specs;
    }

    static void WriteActivatableAbilitiesDelta(
        BitWriter w,
        ulong pawnGuid,
        IReadOnlyList<(ulong CdoGuid, int InputId)> abilities,
        int baseHandle)
    {
        if (abilities.Count == 0) return;

        WriteAbilityChange(w, pawnGuid, [.. abilities.Select((a, i) => (i + 1, baseHandle + i, a.CdoGuid, a.InputId))], abilities.Count, 0, []);
    }

    internal static void WriteAbilityChange(BitWriter w, ulong pawnGuid, IReadOnlyList<(int Id, int Handle, ulong CdoGuid, int InputId)> abilities, int version, int previous, IReadOnlyList<int> gone)
    {
        // Verified 100% bit-exact against official 1.5.5 capture pkt#57 (2185 bits for 8 items) & pkt#76 (2443 bits for 9 items):
        // CustomDelta field_index=7 (7-bit SerializeInt(128)) = UAbilitySystemComponent::ActivatableAbilities (FFastArraySerializer).
        var delta = new BitWriter();
        delta.WriteBit(true);                // bHasDelta = true
        delta.WriteInt32(version);           // ArrayReplicationKey
        delta.WriteInt32(previous);          // BaseReplicationKey
        delta.WriteInt32(gone.Count);        // NumDeleted
        delta.WriteInt32(abilities.Count);   // NumChanged
        foreach (int id in gone) delta.WriteInt32(id);

        for (int i = 0; i < abilities.Count; i++)
        {
            var (id, handle, cdoGuid, inputId) = abilities[i];
            delta.WriteInt32(id);               // FFastArraySerializerItem::ReplicationID
            delta.WriteBit(true);                  // bHasProperties
            delta.WritePackedUInt32(1);            // handle 1: FGameplayAbilitySpecHandle::Handle
            delta.WriteInt32(handle);
            delta.WritePackedUInt32(2);            // handle 2: Ability (Default__GA_*_C CDO NetGUID)
            delta.WritePackedUInt64(cdoGuid);
            delta.WritePackedUInt32(3);            // handle 3: Level
            delta.WriteInt32(10);
            delta.WritePackedUInt32(4);            // handle 4: InputID (0=Melee, 1=Evade, 2=Skill, 3=Ultra, 255=Other)
            delta.WriteInt32(inputId);
            delta.WritePackedUInt32(5);            // handle 5: SourceObject (Pawn ActorGuid)
            delta.WritePackedUInt64(pawnGuid);
            delta.WritePackedUInt32(6);            // handle 6: Flags/ReplicationKey (29 in official capture)
            delta.WriteInt32(29);
            delta.WritePackedUInt32(0);            // End of FGameplayAbilitySpec RepLayout
            delta.WriteBit(false);                 // bHasCustomDelta = false
        }

        w.WriteSerializeInt(7, 128);
        w.WritePackedUInt32((uint)delta.Position);
        w.WriteBitsFrom(delta.ToRawBytes(), delta.Position);
    }

    /// <summary>ActivatableAbilities given by an effect, or taken with it: the official ones carry no more than this (F-264).</summary>
    internal static void WriteAbilityGrant(BitWriter w, ulong pawnGuid, IReadOnlyList<(int Id, int Handle, ulong CdoGuid, int InputId, int Level)> abilities, int version, int previous, IReadOnlyList<int> gone)
    {
        var delta = new BitWriter();
        delta.WriteBit(true);
        delta.WriteInt32(version);
        delta.WriteInt32(previous);
        delta.WriteInt32(gone.Count);
        delta.WriteInt32(abilities.Count);
        foreach (int id in gone) delta.WriteInt32(id);
        foreach (var (id, handle, cdo, input, level) in abilities)
        {
            delta.WriteInt32(id);
            delta.WriteBit(true);
            delta.WritePackedUInt32(1); delta.WriteInt32(handle);
            delta.WritePackedUInt32(2); delta.WritePackedUInt64(cdo);
            delta.WritePackedUInt32(3); delta.WriteInt32(level);
            delta.WritePackedUInt32(4); delta.WriteInt32(input);
            delta.WritePackedUInt32(5); delta.WritePackedUInt64(pawnGuid);
            delta.WritePackedUInt32(6); delta.WriteBit(true);
            delta.WritePackedUInt32(0);
        }
        w.WriteSerializeInt(7, 128);
        w.WritePackedUInt32((uint)delta.Position);
        w.WriteBitsFrom(delta.ToRawBytes(), delta.Position);
    }

    static void WriteFName(BitWriter w, string name) => RpcWriter.RawName(w, name);

    static void WriteRepFNameArray(BitWriter w, IReadOnlyList<string> names)
    {
        w.WriteUInt16((ushort)names.Count);
        for (int i = 0; i < names.Count; i++)
        {
            w.WritePackedUInt32((uint)(i + 1));
            WriteFName(w, names[i]);
        }
        w.WritePackedUInt32(0);
    }

    static void WriteDataLayerSingleFNameRpcMessage(BitWriter w, string dataLayerName, int tailType)
    {
        // FHottaRpcMessage with 1 FName argument (verified 100% bit-for-bit against official capture ch4[16], ch4[24..25], ch4[28..34], ch4[57..61]):
        // uint16 NumArgs = 1, uint8 ArgType = 0x0f (FName), int32 ByteLen (strLen + 4), [int32 StrLen, byte[], int32 Number=0], int32 TailType
        byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(dataLayerName + "\0");
        w.WriteUInt16(1);
        w.WriteByte(0x0f);
        w.WriteInt32(nameBytes.Length + 4);
        w.WriteInt32(nameBytes.Length);
        w.WriteBytes(nameBytes);
        w.WriteInt32(0);
        w.WriteInt32(tailType);
    }

    static void WriteDataLayerInitRpcMessage(BitWriter w, int firstArg, IReadOnlyList<string> dataLayerNames, int tailType)
    {
        // FHottaRpcMessage with (int32, TArray<FName>) (verified 100% bit-for-bit against official capture ch4[17], 713 bits, 0 diffs):
        // uint16 NumArgs = 2
        // Arg 0: uint8 ArgType = 0x01 (int32), int32 ByteLen = 4, int32 Value
        // Arg 1: 1 bit (0) + uint8 ArgType = 0x12 (TArray), FString("FName"), int32(0), int32 ByteLen, int32 Count, [int32 StrLen, byte[], int32 Number=0]...
        // int32 TailType
        w.WriteUInt16((ushort)(dataLayerNames.Count == 0 ? 1 : 2)); // without layers the second argument is not there (F-205)
        w.WriteByte(0x01);
        w.WriteInt32(4);
        w.WriteInt32(firstArg);
        if (dataLayerNames.Count == 0) { w.WriteInt32(0); w.WriteInt32(tailType); return; }

        w.WriteBit(false);
        w.WriteByte(0x12);
        byte[] typeBytes = System.Text.Encoding.UTF8.GetBytes("FName\0");
        w.WriteInt32(typeBytes.Length);
        w.WriteBytes(typeBytes);

        var arrayPayload = new BitWriter();
        arrayPayload.WriteInt32(dataLayerNames.Count);
        foreach (string name in dataLayerNames)
        {
            byte[] nb = System.Text.Encoding.UTF8.GetBytes(name + "\0");
            arrayPayload.WriteInt32(nb.Length);
            arrayPayload.WriteBytes(nb);
        }
        byte[] arrayBytes = arrayPayload.ToRawBytes();
        w.WriteInt32(0);
        w.WriteInt32(arrayBytes.Length);
        w.WriteBytes(arrayBytes);
        w.WriteInt32(0);
        w.WriteInt32(tailType);
    }

    static void WriteHottaProperty(BitWriter w, string name, byte[] data)
    {
        // UE5 custom FName: bIsHardcoded=false, FString(name), int32 Number=0
        w.WriteBit(false);
        byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(name + "\0");
        w.WriteInt32(nameBytes.Length);
        w.WriteBytes(nameBytes);
        w.WriteInt32(0);
        w.WriteUInt32((uint)data.Length);
        w.WriteBytes(data);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await _udp!.ReceiveAsync(ct);
                try { await HandleAsync(result.Buffer, result.RemoteEndPoint, ct); }
                catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException) { log($"[{result.RemoteEndPoint}] bad packet: {ex.Message}"); }
            }
        }
        finally
        {
            foreach (var endpoint in _controlHeartbeats.Keys) StopHeartbeat(endpoint);
            _worldSpawnStarted.Clear();
        }
    }

    async Task HandleAsync(byte[] packet, IPEndPoint from, CancellationToken ct)
    {
        if (!HandshakePacket.IsHandshake(packet))
        {
            if (packet.Length >= 20 && _connected.TryGetValue(from, out var connectionCookie) && _controlStarted.TryAdd(from, 0))
            {
                var helloHeader = ControlPacket.ReadPacketHeader(packet);
                byte[] challenge = ControlPacket.CreateChallenge(packet, connectionCookie);
                int ackSequence = (helloHeader.Ack + 2) & 0x3FFF;
                byte[] helloAck = ControlPacket.CreateAck(packet, ackSequence, helloHeader.Sequence, 1);
                _controlStates[from] = new ControlSessionState((helloHeader.Ack + 3) & 0x3FFF,
                    helloHeader.Sequence, 1, packet);
                await File.WriteAllBytesAsync(Path.Combine(_diagnosticDirectory!, "control-hello.bin"), packet);
                await File.WriteAllBytesAsync(Path.Combine(_diagnosticDirectory!, "control-challenge.bin"), challenge);
                await _udp!.SendAsync(challenge, from);
                await _udp.SendAsync(helloAck, from);
                log($"[{from}] UE NMT_Hello -> NMT_Challenge");
                return;
            }

            if (packet.Length >= 80 && _connected.TryGetValue(from, out connectionCookie) &&
                _controlStates.TryGetValue(from, out var controlState) && ControlPacket.IsLogin(packet))
            {
                var loginHeader = ControlPacket.ReadPacketHeader(packet);
                bool cached = _welcomeResponses.ContainsKey(from);
                var outgoing = controlState.PeekNextServerPacket();
                byte[] welcome = _welcomeResponses.GetOrAdd(from, _ => ControlPacket.CreateWelcome(packet, connectionCookie,
                    outgoing.Sequence, outgoing.ClientAck, outgoing.ClientHistory, outgoing.FrameTime, _replicationOptions.EntryLevel.Package));
                if (!cached)
                    controlState.CommitWelcome();
                controlState.ObserveClientPacket(loginHeader.Sequence);
                await File.WriteAllBytesAsync(Path.Combine(_diagnosticDirectory!, "control-welcome.bin"), welcome);
                await _udp!.SendAsync(welcome, from);
                if (!cached)
                    log($"[{from}] UE NMT_Login -> NMT_Welcome ({_replicationOptions.EntryMap})");
                return;
            }

            string diagnosis = ControlPacket.DiagnoseControlPacket(packet);
            if (_controlStates.TryGetValue(from, out var activeControl) && packet.Length >= 6)
            {
                var incomingHeader = ControlPacket.ReadPacketHeader(packet);
                long silent = activeControl.ObserveClientAck(incomingHeader.Ack, ControlPacket.ReadHistory(packet), Environment.TickCount64);
                if (silent > 5000 && activeControl.HeartbeatActive)
                    log($"[{from}] client back after {silent / 1000.0:0.0} s without a word; {activeControl.PendingReliable} messages to confirm");
                if (activeControl.WelcomeSent && activeControl.HeartbeatActive)
                {
                    // Netspeed, Join and keepalive input update the receive window; the
                    // 200 ms server heartbeat carries the next ACK as in the official flow.
                    activeControl.ObserveHeartbeatInput(incomingHeader.Sequence);
                    if (diagnosis.StartsWith("NMT_Join ", StringComparison.Ordinal) &&
                        _worldSpawnStarted.TryAdd(from, 0))
                    {
                        log($"[{from}] UE NMT_Join -> starting world replication");
                        _sessions.TryRemove(from, out _);
                        _earlyPackets[from] = new();
                        _ = SendInitialReplicationAsync(from, activeControl, ct);
                    }
                    else if (_sessions.TryGetValue(from, out var liveSession) && _rpcRouter is not null)
                    {
                        liveSession.LastInputMs = Environment.TickCount64;
                        // Not here: while an answer saves the account, the confirmations behind it would wait to be read (E-102).
                        liveSession.Receive(packet, p => _rpcRouter.DispatchPacketAsync(liveSession, p), log);
                    }
                    else if (_earlyPackets.TryGetValue(from, out var early) && early.Count < 4096)
                        early.Enqueue(packet);
                }
                else
                {
                    var outgoingAck = activeControl.ReserveAck(incomingHeader.Sequence);
                    byte[] ack = ControlPacket.CreateAck(packet, outgoingAck.Sequence, outgoingAck.ClientAck,
                        outgoingAck.ClientHistory);
                    await _udp!.SendAsync(ack, from);

                    if (activeControl.WelcomeSent && !activeControl.HeartbeatActive)
                    {
                        activeControl.StartHeartbeat();
                        StartHeartbeat(from, activeControl, ct);
                    }
                }
            }

            // Silently keep a bounded diagnostic sample for each size without flooding the console log.
            int sample = _samplesByLength.AddOrUpdate(packet.Length, 1, (_, old) => old + 1);
            if (sample <= 2 && _samplesByLength.Count <= 64)
            {
                string path = Path.Combine(_diagnosticDirectory!, $"udp-len{packet.Length}-{sample:D2}.bin");
                await File.WriteAllBytesAsync(path, packet);
            }
            return;
        }
        var hs = HandshakePacket.Parse(packet);
        switch (hs.Type)
        {
            case HandshakeType.Initial:
            {
                StopHeartbeat(from);
                _connected.TryRemove(from, out _);
                _controlStarted.TryRemove(from, out _);
                _controlStates.TryRemove(from, out _);
                _welcomeResponses.TryRemove(from, out _);
                _worldSpawnStarted.TryRemove(from, out _);
                _sessions.TryRemove(from, out _);
                double ts = _uptime.Elapsed.TotalSeconds + 1000; // any positive server time works for the client
                var cookie = RandomNumberGenerator.GetBytes(HandshakePacket.CookieLength);
                _pending[from] = (ts, cookie, hs.MagicValue);
                var reply = new HandshakePacket(HandshakeType.Challenge, hs.Count, ServerSideId, 0, false, ts, cookie, MagicValue: hs.MagicValue);
                await _udp!.SendAsync(reply.Serialize(ChallengeSize), from);
                break;
            }
            case HandshakeType.Response:
            {
                if (!_pending.TryRemove(from, out var p) || !p.Cookie.AsSpan().SequenceEqual(hs.Cookie) || p.Timestamp != hs.Timestamp)
                {
                    log($"[{from}] handshake Response with unknown cookie/timestamp, ignored");
                    return;
                }
                _connected[from] = hs.Cookie;
                var ack = new HandshakePacket(HandshakeType.Ack, hs.Count, ServerSideId, 0, true, -1.0, hs.Cookie, MagicValue: p.MagicValue);
                await _udp!.SendAsync(ack.Serialize(AckSize), from);
                log($"[{from}] world handshake OK (connected)");
                break;
            }
            default:
                log($"[{from}] handshake {hs.Type} restart={hs.Restart} (not handled)");
                break;
        }
    }
}
