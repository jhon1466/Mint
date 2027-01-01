using Mint.GameServer.Systems;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.Protocol.Gate;

namespace Mint.GameServer.Gate;

public sealed record GateOptions
{
    public int Port { get; init; } = 30031;
    /// <summary>World (UDP, UE5 NetDriver) address sent in 0x45D.</summary>
    public string WorldAddress { get; init; } = "127.0.0.1:30130";
    public string AdvertisedIp { get; init; } = "127.0.0.1";
    public string ProtocolDate { get; init; } = "20200704";
    /// <summary>
    /// New players skip the prologue/tutorial (user decision 2026-10-24): no prologue quests are assigned and
    /// they start at <see cref="SpawnTeleportPoint"/> with it unlocked.
    /// </summary>
    public bool SkipTutorial { get; init; } = true;
    /// <summary>DT_TeleportPoint row used as first spawn: first Wertheimer tower of the central city (area 001).</summary>
    public string SpawnTeleportPoint { get; init; } = "WertheimerTower_001";
    /// <summary>ReliveLocation and yaw of <see cref="SpawnTeleportPoint"/> in DT_TeleportPoint (game data, map XL_map_bigworld_test).</summary>
    public string SpawnTransform { get; init; } = "-94186.600000,164739.610000,4185.551300|0.000000,-45.000000,0.000000|1.000000,1.000000,1.000000";
    public string PlayerBlueprint { get; init; } = "/Game/Blueprints/Character/Player/Player_075_Oneiroi.Player_075_Oneiroi_C";
    /// <summary>Loaded game DataTables from Data/Configs (optional for offline tests).</summary>
    public GameDataManager? GameData { get; init; }
    /// <summary>The official server answered with times in UTC and UTC-4.</summary>
    /// <summary>Zone that the client is told; that of this PC unless a test fixes another (F-349).</summary>
    public TimeSpan? ServerClockOffset { get; init; }
}

/// <summary>Gate/login server (TCP). Implements the minimum observed sequence: login → 0x460, 0x7DA, 0x45D; heartbeats.</summary>
public sealed class GateServer(GateOptions options, Action<string> log, Action<string, PlayerProfile>? onPlayerLogin = null,
    PlayerDatabase? players = null)
{
    TcpListener? _listener;
    /// <summary>Server clock for 0x462 slot 0 (microseconds, u32 wrap) as the official server sends.</summary>
    readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    uint ServerMicros => (uint)(_clock.ElapsedTicks * 1_000_000 / System.Diagnostics.Stopwatch.Frequency);
    private readonly PlayerDatabase _players = players ?? new(options.SpawnTransform, options.PlayerBlueprint,
        skipTutorialForNewPlayers: options.SkipTutorial, initialTeleportPoint: options.SpawnTeleportPoint);
    public int Port => ((IPEndPoint)_listener!.LocalEndpoint).Port;

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Any, options.Port);
        _listener.Start();
        log($"player database={_players.DatabasePath}");
        log($"gate listening on :{Port}, world={options.WorldAddress}");
    }

    /// <summary>A logged-in client. The lock keeps heartbeats and live updates from mixing on the connection.</summary>
    sealed class Session(Stream stream)
    {
        public Stream Stream { get; } = stream;
        public SemaphoreSlim Lock { get; } = new(1, 1);
        public RecordSync? Records { get; set; }
        /// <summary>Account that is choosing its protagonist, and the hash of its session.</summary>
        public string? ChoosingUid { get; set; }
        public string Hash { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    /// <summary>The world has opened the menus of the player: from now on its red marks can be told (E-21).</summary>
    public async Task OpenMenusAsync(string uid, CancellationToken ct)
    {
        if (_sessions.TryGetValue(uid, out var session) && session.Records is { } records) records.MenusOpen = true;
        await PublishAsync(uid, ct);
    }

    /// <summary>Sends the client the record rows that its account changed (teleports, chests, map, guide).</summary>
    public async Task PublishAsync(string uid, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(uid, out var session)) return;
        await session.Lock.WaitAsync(ct);
        try
        {
            // Read inside the lock: with two changes at once, the last message always carries the newest state.
            var messages = session.Records?.Update(_players.GetOrCreatePlayer(uid), options.GameData) ?? [];
            foreach (var message in messages) await GateFrame.WriteAsync(session.Stream, message.Serialize(), ct);
            if (messages.Count > 0) log($"uid={uid} {messages.Count} live record changes sent");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { log($"uid={uid} live records not sent: {ex.Message}"); }
        finally { session.Lock.Release(); }
    }

    /// <summary>Sends the client to the map saved in its account: the same messages as on login, without a place (F-205).</summary>
    public async Task TravelAsync(string uid, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(uid, out var session)) { log($"uid={uid} cannot change map: no gate connection"); return; }
        await session.Lock.WaitAsync(ct);
        try
        {
            foreach (var message in Enter(uid, "TagOthers", null, (_, player) => session.Records = new RecordSync(player, options.GameData), changingMap: true))
                await GateFrame.WriteAsync(session.Stream, message.Serialize(), ct);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { log($"uid={uid} map change not sent: {ex.Message}"); }
        finally { session.Lock.Release(); }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var client = await _listener!.AcceptTcpClientAsync(ct);
            _ = Task.Run(() => HandleAsync(client, ct), ct);
        }
    }

    async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        var peer = client.Client.RemoteEndPoint;
        log($"[{peer}] connected");
        using (client)
        await using (var stream = client.GetStream())
        {
            var session = new Session(stream);
            string? sessionUid = null;
            try
            {
                while (await GateFrame.ReadAsync(stream, ct) is { } message)
                {
                    var env = GateEnvelope.Parse(message);
                    await session.Lock.WaitAsync(ct);
                    try
                    {
                        foreach (var reply in Handle(env, peer, session, (uid, player) =>
                                 {
                                     session.Records = new RecordSync(player, options.GameData);
                                     _sessions[sessionUid = uid] = session;
                                 }))
                            await GateFrame.WriteAsync(stream, reply.Serialize(), ct);
                    }
                    finally { session.Lock.Release(); }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"[{peer}] {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (sessionUid is not null) _sessions.TryRemove(new KeyValuePair<string, Session>(sessionUid, session));
            }
        }
        log($"[{peer}] disconnected");
    }

    /// <summary>Blueprint of the party leader, the pawn the world spawns for the player.</summary>
    string LeaderBlueprint(PlayerProfile player) =>
        (player.ActiveCharacterId is { } played && player.Formation?.Contains(played) == true ? played : player.Formation?.FirstOrDefault()) is { } id
            && options.GameData?.Characters.TryGetValue(id, out var leader) == true
            ? leader.BlueprintPath : player.Blueprint;

    /// <summary>0x45D and what follows it in the official order: time, then the player data the client waits for.</summary>
    IEnumerable<GateEnvelope> Enter(string uid, string saveInfo, EndPoint? peer, Action<string, PlayerProfile> onRecords, bool changingMap = false)
    {
        var now = DateTime.UtcNow;
        var player = _players.GetOrCreatePlayer(uid);
        if (options.GameData is { } story && !player.TutorialSkipped && !player.Sandbox)
            player = _players.Update(uid, p => QuestSystem.BeginStory(story, p));
        if (!changingMap && options.GameData is { } dungeons && CloneSystem.Of(player).Inside.Length > 0) player = _players.Update(uid, p => CloneSystem.Out(dungeons, p));
        if (!changingMap && TeachSystem.Of(player).Inside.Length > 0) player = _players.Update(uid, TeachSystem.Out);
        if (options.GameData is { } abyss && AbyssSystem.Of(player).Inside) player = _players.Update(uid, p => AbyssSystem.Out(abyss, p));
        if (options.GameData is { } feats && !ReferenceEquals(AchievementSystem.CatchUp(feats, player), player)) player = _players.Update(uid, p => AchievementSystem.CatchUp(feats, p));
        if (options.SkipTutorial && player.Sandbox)
        {
            if (options.GameData is { BigWorldTeleports.Count: > 0 } gd)
                foreach (var tp in gd.BigWorldTeleports) player = _players.UnlockTeleport(uid, tp.Id);
            else if (!string.IsNullOrWhiteSpace(options.SpawnTeleportPoint))
                player = _players.UnlockTeleport(uid, options.SpawnTeleportPoint);
        }
        onPlayerLogin?.Invoke(uid, player);
        var world = options.WorldAddress;
        log($"[{peer}] enter uid={uid} map={QuestSystem.MapOf(player)} entity={player.EntityId} obj={player.ObjId} teleports={player.Teleports?.Count ?? 0} world={world}");
        yield return new(GateMessageId.EnterWorld, 0,
            GateReplies.EnterWorld(uid, world, changingMap ? "" : QuestSystem.Entry(options.GameData, player, options.SpawnTransform),
                LeaderBlueprint(player), player.EntityId, player.ObjId, saveInfo, changingMap));
        yield return new(GateMessageId.HeartbeatReply, null, GateReplies.HeartbeatReply(ServerMicros, now, options.ServerClockOffset ?? ServerTime.Offset(now)));
        onRecords(uid, player);
        yield return new(GateMessageId.PlayerData, 0, GateReplies.PlayerData(player.EntityId, PlayerRecords.BuildMain(player, unlockedFogBlocks: PlayerRecords.UnlockedFog(player, options.GameData), data: options.GameData)));
        yield return new(GateMessageId.PlayerData, 0, GateReplies.PlayerData(player.EntityId, PlayerRecords.BuildExtra(player)));
    }

    IEnumerable<GateEnvelope> Handle(GateEnvelope env, EndPoint? peer, Session session, Action<string, PlayerProfile> onRecords)
    {
        var now = DateTime.UtcNow;
        switch (env.MessageId)
        {
            case GateMessageId.LoginRequest:
            {
                var req = LoginRequest.Parse(env.Payload);
                var uid = string.IsNullOrWhiteSpace(req.Uid) ? "0" : req.Uid;
                yield return new(GateMessageId.ServerInfo, null,
                    GateReplies.ServerInfo(options.ProtocolDate, options.AdvertisedIp, RandomNumberGenerator.GetBytes(32), now, options.ServerClockOffset ?? ServerTime.Offset(now)));
                yield return new(GateMessageId.SessionHash, null, GateReplies.SessionHash(session.Hash));
                if (options.GameData is { Protagonists.Count: 2 } && _players.MustChooseRole(uid))
                {
                    session.ChoosingUid = uid;
                    log($"[{peer}] login uid={uid}: choosing protagonist");
                    yield return new(GateMessageId.RoleList, null, RoleList.Empty(uid));
                    break;
                }
                log($"[{peer}] login uid={uid} app={req.AppId} region={req.Region} lang={req.Language}");
                foreach (var reply in Enter(uid, "TagOthers", peer, onRecords)) yield return reply;
                break;
            }
            case GateMessageId.CreateRole:
            {
                var role = CreateRoleRequest.Parse(env.Payload);
                // One choice per account: a repeated click or another account's id does nothing.
                if (session.ChoosingUid is not { } uid || role.Uid != uid || role.Sex is not (0 or 1) || !_players.MustChooseRole(uid))
                {
                    log($"[{peer}] role creation refused (uid={role.Uid}, sex={role.Sex})");
                    break;
                }
                session.ChoosingUid = null;
                var created = _players.Update(uid, p => AccountSystem.ChooseRole(options.GameData!, p, role.Sex));
                log($"[{peer}] uid={uid} chose protagonist {options.GameData!.Protagonists[role.Sex]}");
                yield return new(GateMessageId.RoleList, null, RoleList.Single(uid, session.Hash, created.EntityId, role.Sex));
                foreach (var reply in Enter(uid, RoleList.SaveInfo(role.Sex), peer, onRecords)) yield return reply;
                break;
            }
            case GateMessageId.Heartbeat:
                yield return new(GateMessageId.HeartbeatReply, null,
                    GateReplies.HeartbeatReply(ServerMicros, now, options.ServerClockOffset ?? ServerTime.Offset(now)));
                break;
            default:
                log($"[{peer}] unhandled msg 0x{env.MessageId:x} ({env.Payload.Length} bytes)");
                break;
        }
    }
}
