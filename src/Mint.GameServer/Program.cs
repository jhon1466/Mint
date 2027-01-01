// Mint.GameServer
//   serve [--port 30031] [--world 127.0.0.1:30130]   run the gate (TCP) and world (UDP, port taken from --world)
//   smoke [login.bin]                                 start on a free port, send a login (captured or synthetic) and decode replies
//   world-smoke [--offline]                           exercise control serialization; --offline never binds sockets
using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Google.FlatBuffers;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Gate;
using Mint.GameServer.Gm;
using Mint.GameServer.Systems;
using Mint.GameServer.World;
using Mint.Protocol.Gate;
using Mint.Protocol.World;

string Arg(string name, string def) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : def;
void Log(string s) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}");

int ReadSerializeInt(BitReader reader, int valueMax)
{
    int value = 0, mask = 1;
    while (value + mask < valueMax)
    {
        if (reader.ReadBit()) value |= mask;
        mask <<= 1;
    }
    return value;
}

int ReadDynamicSerializeInt(BitReader reader, int valueMax)
{
    int value = 0, mask = 1;
    while (value + mask < valueMax)
    {
        if (reader.ReadBit()) value |= mask;
        mask <<= 1;
    }
    return value;
}

string ReadFString(BitReader reader)
{
    int byteCount = reader.ReadInt32();
    if (byteCount <= 0 || byteCount > 4096) throw new InvalidDataException("invalid FString size in offline actor test");
    byte[] bytes = reader.ReadBytes(byteCount);
    return Encoding.UTF8.GetString(bytes, 0, bytes.Length - 1);
}

(ulong Guid, byte Flags, ulong OuterGuid, string Path, string OuterPath) ReadObjectExport(BitReader reader, ulong? guid = null, int depth = 0)
{
    if (depth > 8) throw new InvalidDataException("nested NetGUID export exceeded the offline test limit");
    ulong exportGuid = guid ?? reader.ReadPackedUInt64();
    byte flags = reader.ReadByte();
    ulong encodedOuterGuid = reader.ReadPackedUInt64();
    ulong outerGuid = 0;
    string outerPath = "";
    if (encodedOuterGuid != 0)
    {
        var outer = ReadObjectExport(reader, encodedOuterGuid, depth + 1);
        outerGuid = outer.Guid;
        outerPath = outer.Path;
    }
    return (exportGuid, flags, outerGuid, ReadFString(reader), outerPath);
}

bool CheckFaithfulLayout(string name, byte[] payload, int expectedPayloadLength, int expectedTable, int expectedVtable,
    int expectedObjectSize, int[] expectedSlotOffsets, IReadOnlyDictionary<int, int> expectedHeapTargets)
{
    uint root = BinaryPrimitives.ReadUInt32LittleEndian(payload);
    int table = (int)root;
    int vtable = table - BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(table));
    int vtableSize = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(vtable));
    int objectSize = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(vtable + 2));
    int slotCount = (vtableSize - 4) / 2;
    var actualSlots = Enumerable.Range(0, slotCount)
        .Select(i => (int)BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(vtable + 4 + i * 2)))
        .ToArray();
    bool ok = payload.Length == expectedPayloadLength && table == expectedTable && vtable == expectedVtable && objectSize == expectedObjectSize &&
              actualSlots.SequenceEqual(expectedSlotOffsets);
    foreach (var (slot, target) in expectedHeapTargets)
    {
        int field = table + actualSlots[slot];
        int actualTarget = field + (int)BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(field));
        ok &= actualTarget == target;
    }
    Log($"{(ok ? "PASS" : "FAIL")} {name} faithful layout: payload={payload.Length} table={table:x} vtable={vtable:x} vtsize={vtableSize} obj={objectSize} slots={slotCount}");
    return ok;
}

var mode = args.Length > 0 ? args[0] : "serve";
if (mode == "serve")
{
    var worldAddress = Arg("--world", "127.0.0.1:30130");
    var gameData = GameDataManager.Load(Log);
    var defaultGate = new GateOptions();
    string spawnTransform = gameData.TeleportPoints.TryGetValue(defaultGate.SpawnTeleportPoint, out var spawnTp)
        ? spawnTp.ToSpawnTransform()
        : defaultGate.SpawnTransform;
    string playerBlueprint = gameData.Characters.TryGetValue("1075", out var starterChar)
        ? starterChar.BlueprintPath
        : defaultGate.PlayerBlueprint;
    var gateOptions = defaultGate with
    {
        Port = int.Parse(Arg("--port", "30031")),
        WorldAddress = worldAddress,
        SpawnTransform = spawnTransform,
        PlayerBlueprint = playerBlueprint,
        GameData = gameData,
    };
    var replicationOptions = new WorldReplicationOptions
    {
        PlayerBlueprint = gateOptions.PlayerBlueprint,
        SpawnTransform = gateOptions.SpawnTransform,
        GameData = gameData,
    };
    var playerDb = new PlayerDatabase(gateOptions.SpawnTransform, gateOptions.PlayerBlueprint,
        skipTutorialForNewPlayers: !args.Contains("--new-account"),
        initialTeleportPoint: args.Contains("--new-account") ? "" : gateOptions.SpawnTeleportPoint, // the story opens them
        // --new-account: players created from now on start from zero instead of with everything unlocked.
        starter: args.Contains("--new-account") ? RewardSystem.DefaultStarter : null);
    replicationOptions.Database = playerDb;
    var server = new GateServer(gateOptions, Log, (uid, player) =>
    {
        replicationOptions.SetPlayerRoleId(player.EntityId);
        replicationOptions.SetPlayerUid(uid);
    }, playerDb);
    replicationOptions.AccountChanged = server.PublishAsync;
    replicationOptions.MenusOpened = server.OpenMenusAsync;
    replicationOptions.ChangeMap = server.TravelAsync;
    var world = new WorldServer(int.Parse(worldAddress.Split(':')[1]), Log, replicationOptions);
    server.Start();
    world.Start();
    await using var gm = await GmApi.StartFromEnvironmentAsync(gameData, playerDb, world, Log);
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    try { await Task.WhenAll(server.RunAsync(cts.Token), world.RunAsync(cts.Token)); } catch (OperationCanceledException) { }
    finally { playerDb.SaveUnsaved(); }
    return 0;
}

if (mode == "profile-check") // profile-check <official profile messages json>
    return ProfileSystem.RunCapture(GameDataManager.Load(), args[1], Log) ? 0 : 1;
if (mode == "combat-check") // combat-check <official rows json>
    return CombatSystem.RunCapture(args[1], Log) ? 0 : 1;
if (mode == "ability-check") // ability-check <official samples json>
    return AbilitySystem.RunCapture(args[1], GameDataManager.Load(), Log) ? 0 : 1;
if (mode == "appearance-check") // appearance-check <official messages json>: outfits, gliders and vehicles
    return AppearanceCheck.Run(GameDataManager.Load(), args[1], Log) ? 0 : 1;
if (mode == "gacha-check") // gacha-check <official rolls json> [copy of a database] [uid...]: dice boards and Fork lotteries
    return GachaCheck.Run(GameDataManager.Load(), args[1], Log, args.ElementAtOrDefault(2), args.Skip(3).ToArray()) ? 0 : 1;
if (mode == "likeability-check") // likeability-check <official messages json> [copy of a database] [uid...]: affinity and phone chats
    return LikeabilityCheck.Run(GameDataManager.Load(), args[1], Log, args.ElementAtOrDefault(2), args.Skip(3).ToArray()) ? 0 : 1;
if (mode == "gm-check") // gm-check: what GM Tools runs on the player's PC before an update. gm-check full: the whole GM API
    return await (args.ElementAtOrDefault(1) == "full" ? GmCheck.RunAsync(GameDataManager.Load(), Log) : GmCheck.InstalledAsync(GameDataManager.Load(), Log)) ? 0 : 1;
if (mode == "role-check") // role-check [gate capture json]
    return await RoleCheck.RunAsync(GameDataManager.Load(), SyntheticLogin(), "1000001", args.Length > 1 ? args[1] : null, Log) ? 0 : 1;
if (mode == "activity-check") // activity-check [official messages json] [official event messages json]
{
    var activityData = GameDataManager.Load();
    if (args.Length > 4) EventCheck.Show(activityData, Log, args[3], args[4]); // a copy of an account
    return await ActivityCheck.RunAsync(activityData, Log, args.Length > 1 ? args[1] : null) & EventCheck.Run(activityData, Log, args.Length > 2 ? args[2] : null) ? 0 : 1;
}
if (mode == "story-check") // story-check [official story json] [transfers json] [login snapshots json]
{
    var storyData = GameDataManager.Load();
    return StoryCheck.Run(storyData, Log, args.Length > 1 ? args[1] : null) & StoryCheck.RunTransfers(storyData, Log, args.Length > 2 ? args[2] : null) & (args.Length < 4 || QuestSnapshot.RunCapture(args[3], Log)) & await WorldServer.RunStorySessionAsync(storyData, Log) ? 0 : 1;
}
if (mode == "teach-check") // teach-check [official effects, grants and gauges json]: lessons, effects and gauges
{
    var teachData = GameDataManager.Load();
    return TeachCheck.Run(teachData, Log, args.ElementAtOrDefault(1)) & await WorldServer.RunLessonCheckAsync(teachData, Log) ? 0 : 1;
}
if (mode == "home-check")
    return HomeCheck.Run(GameDataManager.Load(), Log) ? 0 : 1;
if (mode == "vision-check") // anomalies: tables, completion, rewards, records, advanced and the red door
    return await WorldServer.RunVisionCheckAsync(GameDataManager.Load(), Log) ? 0 : 1;
if (mode == "craft-check")
    return CraftCheck.Run(GameDataManager.Load(), Log) ? 0 : 1;
if (mode == "module-check") // module-check [official modules json]
    return ModuleCheck.Run(GameDataManager.Load(), Log, args.ElementAtOrDefault(1)) ? 0 : 1;
if (mode == "party-check") // live team changes against a loopback socket
    return (await Task.WhenAll(WorldServer.RunPartyCheckAsync(GameDataManager.Load(), Log), WorldServer.RunEntryCheckAsync(GameDataManager.Load(), Log))).All(ok => ok) ? 0 : 1;
if (mode == "upgrade-check") // upgrade-check [official messages file]
    return await WorldServer.RunUpgradeCheckAsync(GameDataManager.Load(), Log) &
        (args.Length < 2 || WorldServer.RunMessageCompare(args[1], Log)) ? 0 : 1;
if (mode == "world-check") // stones, chests, teleports, loot and quests
{
    // world-check [official gate messages json]
    var checkData = GameDataManager.Load();
    bool worldOk = await WorldServer.RunWorldCheckAsync(checkData, Log);
    bool recordsOk = await RecordCheck.RunAsync(checkData, SyntheticLogin(), Heartbeat(1), Log);
    return worldOk & recordsOk & (args.Length < 2 || RecordCheck.RunCapture(args[1], Log)) ? 0 : 1;
}
if (mode == "db-check") // db-check <players.json>: tests the JSON-to-SQLite upgrade and account load on a copy
{
    ProgressCheck.Migrate(GameDataManager.Load(), args[1], Log);
    return 0;
}
if (mode == "c2s-check")
{
    // c2s-check <dir> <id:solt-serial,...>: what the router understands in a dumped client stream (format check).
    var formation = args[2].Split(',').Select((entry, i) =>
    {
        var fields = entry.Split(':', '-');
        return new FormationPawnEntry(5 + i, (ulong)(i + 1), fields[0], uint.Parse(fields[1]), uint.Parse(fields[2]));
    }).ToList();
    await ClientRpcCheck.RunCaptureAsync(args[1], formation, Log);
    return 0;
}
if (mode == "world-smoke")
{
    // 0) The standard LZ4 decoder reads the official 0x671 payload (format check only, no data reused).
    var official671 = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "captures", "20261024-092934", "flow286", "msgs", "s2c_0005.bin");
    if (File.Exists(official671))
    {
        var (entity, records) = GateReplies.ParsePlayerData(GateEnvelope.Parse(File.ReadAllBytes(official671)).Payload);
        Log($"{(entity != 0 && records.Length > 0 ? "PASS" : "FAIL")} official 0x671 decodes with standard LZ4: records={records.Length}B");
    }

    // Inventory RPC payload (client 1.6.0): decoded with the client's own rules.
    bool itemPayloadOk = ItemPayloadCheck.Run(GameDataManager.Load(), Log);
    if (!itemPayloadOk) return 1;
    if (!await ClientRpcCheck.RunSyntheticAsync(Log)) return 1;
    if (!FormationCheck.Run(Log)) return 1;
    if (!DeliveryCheck.Run(Log)) return 1;
    if (!ProgressCheck.Run(GameDataManager.Load(), Log)) return 1;
    if (!args.Contains("--offline") && !((await Task.WhenAll(WorldServer.RunPartyCheckAsync(GameDataManager.Load(), Log), WorldServer.RunEntryCheckAsync(GameDataManager.Load(), Log))).All(ok => ok))) return 1;

    // Bitset rows: bit n -> chunk n/64, bit n%64, and back.
    int[] bitsIn = [0, 63, 64, 9999, 10003];
    var bitRows = RecordBitset.ToRows(bitsIn);
    var bitsOut = RecordBitset.FromRows(bitRows.Select(r => ((int)r[0].Int, unchecked((ulong)r[1].Int)))).ToArray();
    Log($"{(bitsOut.SequenceEqual(bitsIn) && bitRows.Count == 3 ? "PASS" : "FAIL")} quest bitset round-trip ({bitRows.Count} chunks)");

    // 1) Validate the serializer with a synthetic challenge; do not replay captured packets.
    bool roundTrip = true;
    foreach (uint magic in new uint[] { 0x00, 0x10, 0x1C })
    {
        var challengeFixture = new HandshakePacket(HandshakeType.Challenge, 2, 0x3DF254F0, 0, false,
            1234.5, RandomNumberGenerator.GetBytes(HandshakePacket.CookieLength), MagicValue: magic);
        var challengeBytes = challengeFixture.Serialize(52);
        var parsed = HandshakePacket.Parse(challengeBytes);
        var again = HandshakePacket.Parse(parsed.Serialize(challengeBytes.Length));
        roundTrip &= again with { Cookie = [] } == parsed with { Cookie = [] } && again.Cookie.AsSpan().SequenceEqual(parsed.Cookie);
        Log($"{(roundTrip ? "PASS" : "FAIL")} synthetic challenge round-trip: magic={magic:x} type={parsed.Type} len={challengeBytes.Length}");
    }

    bool observedHeaders = true;
    for (byte count = 1; count <= 16; count++)
    {
        var marker = count % 3 switch { 0 => 0x00u, 1 => 0x14u, _ => 0x1Cu };
        var observedInitial = new HandshakePacket(HandshakeType.Initial, count, 0x2E6011B6, 0, false,
            0.0, new byte[HandshakePacket.CookieLength], MagicValue: marker);
        byte[] bytes = observedInitial.Serialize(48 + (count % 8));
        bool parsed = HandshakePacket.IsHandshake(bytes) && HandshakePacket.Parse(bytes) is { Type: HandshakeType.Initial } hs &&
                      hs.Count == count && hs.MagicValue == marker && hs.Timestamp == 0.0;
        observedHeaders &= parsed;
    }
    Log($"{(observedHeaders ? "PASS" : "FAIL")} client Initial header variants (16 counters, randomized tail padding)");

    // 2) Packet-notify/control-message serializer: build a fresh challenge for a synthetic Hello.
    var hello = new BitWriter();
    const int helloSeq = 0x1342, helloAck = 0x2E8F;
    hello.WriteBits(0x14, 6); // global travel count 0 + cached client ID 5 + bHandshake=false
    hello.WriteUInt32(((uint)helloSeq << 18) | ((uint)helloAck << 4));
    hello.WriteUInt32(0);
    hello.WriteBit(true);
    hello.WriteSerializeInt(1023, 1024);
    hello.WriteBit(true);
    hello.WriteBytes(new byte[8]);
    hello.WriteBytes(new byte[3]); // match the minimum complete normal-packet size accepted by WorldServer
    byte[] connectionCookie = new byte[20];
    connectionCookie[0] = 0x75;
    connectionCookie[1] = 0xE8; // official Ack seed: initial in sequence 0x2875 -> ChSequence 118
    byte[] helloPacket = hello.ToPacket();
    byte[] challengePacket = ControlPacket.CreateChallenge(helloPacket, connectionCookie);
    var challengeReader = new BitReader(challengePacket);
    uint challengePrefix = (uint)challengeReader.ReadBits(6);
    uint challengeHeader = challengeReader.ReadUInt32();
    challengeReader.Position = 38;
    uint historyWord = challengeReader.ReadUInt32();
    bool hasPacketInfo = challengeReader.ReadBit();
    int jitter = (int)challengeReader.ReadBits(10);
    bool hasServerFrameTime = challengeReader.ReadBit();
    byte serverFrameTime = challengeReader.ReadByte();
    bool openOrClose = challengeReader.ReadBit();
    bool replicationPaused = challengeReader.ReadBit();
    bool reliable = challengeReader.ReadBit();
    byte channelIndex = challengeReader.ReadByte();
    bool hasPackageMapExports = challengeReader.ReadBit();
    bool hasMustBeMappedGuids = challengeReader.ReadBit();
    bool partial = challengeReader.ReadBit();
    int channelSequence = (int)challengeReader.ReadBits(10);
    bool hardcodedChannelName = challengeReader.ReadBit();
    byte namePart0 = challengeReader.ReadByte();
    byte namePart1 = challengeReader.ReadByte();
    int channelName = (namePart0 >> 1) | ((namePart1 >> 1) << 7);
    int messageBits = (int)challengeReader.ReadBits(13);
    challengeReader.Position = 144;
    byte nmtType = challengeReader.ReadByte();
    int challengeStringLength = challengeReader.ReadInt32();
    byte[] challengeText = challengeReader.ReadBytes(8);
    bool challengeHeaderOk = challengePrefix == 0x14 &&
        ((challengeHeader >> 18) & 0x3FFF) == ((helloAck + 1) & 0x3FFF) &&
        ((challengeHeader >> 4) & 0x3FFF) == ((helloSeq - 1) & 0x3FFF) && challengePacket.Length == 33 &&
        historyWord == 0 && hasPacketInfo && jitter == 1023 && hasServerFrameTime && serverFrameTime == 49 &&
        !openOrClose && !replicationPaused && reliable && channelIndex == 0 &&
        !hasPackageMapExports && !hasMustBeMappedGuids && !partial && channelSequence == 118 &&
        hardcodedChannelName && channelName == 255 && messageBits == 112 && nmtType == 3 && challengeStringLength == 9 &&
        challengeText.All(b => (b is >= (byte)'0' and <= (byte)'9') || (b is >= (byte)'A' and <= (byte)'F'));
    Log($"{(challengeHeaderOk ? "PASS" : "FAIL")} generated NMT_Challenge: connection-prefix={challengePrefix:x} len={challengePacket.Length} channel={channelIndex}/{channelName} chseq={channelSequence} frame={serverFrameTime} payload=NMT_{nmtType}, FString={challengeStringLength}");

    var syntheticLogin = new BitWriter();
    syntheticLogin.WriteBits(0x14, 6);
    syntheticLogin.WriteUInt32(((uint)((helloSeq + 1) & 0x3FFF) << 18) | ((uint)((helloAck + 1) & 0x3FFF) << 4));
    syntheticLogin.WriteUInt32(0);
    syntheticLogin.WriteBit(true);
    syntheticLogin.WriteSerializeInt(1023, 1024);
    syntheticLogin.WriteBit(true);
    syntheticLogin.WriteBit(false);
    syntheticLogin.WriteBit(false);
    syntheticLogin.WriteBit(true);
    syntheticLogin.WritePackedUInt32(0);
    syntheticLogin.WriteBit(false);
    syntheticLogin.WriteBit(false);
    syntheticLogin.WriteBit(false);
    syntheticLogin.WriteBits(494, 10);
    syntheticLogin.WriteBit(true);
    syntheticLogin.WritePackedUInt32(255);
    syntheticLogin.WriteSerializeInt(200, 8192);
    syntheticLogin.WriteByte(5);
    syntheticLogin.WriteBytes(new byte[24]);
    byte[] loginPacket = syntheticLogin.ToPacket();
    byte[] welcomePacket = ControlPacket.CreateWelcome(loginPacket, connectionCookie, helloAck + 3, helloSeq, 1, 50);
    var welcomeReader = new BitReader(welcomePacket);
    uint welcomePrefix = (uint)welcomeReader.ReadBits(6);
    uint welcomeHeader = welcomeReader.ReadUInt32();
    welcomeReader.Position = 144;
    byte welcomeNmt = welcomeReader.ReadByte();
    var welcomePacketHeader = ControlPacket.ReadPacketHeader(welcomePacket);
    bool welcomeOptionsOk = welcomePacket.AsSpan().IndexOf(Encoding.ASCII.GetBytes(" -HybridMode=1 \0")) >= 0;
    bool welcomeOk = ControlPacket.IsLogin(loginPacket) && welcomePrefix == 0x14 && welcomeOptionsOk &&
        welcomePacket.Length == 149 &&
        ((welcomeHeader >> 18) & 0x3FFF) == ((helloAck + 3) & 0x3FFF) &&
        ((welcomeHeader >> 4) & 0x3FFF) == (helloSeq & 0x3FFF) &&
        welcomePacketHeader.FirstHistoryWord == 1 && welcomeNmt == 1;
    byte[] initialControlAck = ControlPacket.CreateAck(helloPacket, helloAck + 2, helloSeq, 1);
    var initialAckHeader = ControlPacket.ReadPacketHeader(initialControlAck);
    bool initialAckOk = initialControlAck.Length == 10 && initialAckHeader.Sequence == ((helloAck + 2) & 0x3FFF) &&
        initialAckHeader.Ack == helloSeq && initialAckHeader.FirstHistoryWord == 1;
    byte[] timedControlAck = ControlPacket.CreateAck(loginPacket, helloAck + 4, helloSeq + 1, 3, 50, 321);
    var timedAckHeader = ControlPacket.ReadPacketHeader(timedControlAck);
    var timedAckReader = new BitReader(timedControlAck) { Position = 70 };
    bool timedAckHasPacketInfo = timedAckReader.ReadBit();
    int timedAckJitterClock = (int)timedAckReader.ReadBits(10);
    bool timedAckHasFrameTime = timedAckReader.ReadBit();
    byte timedAckFrameTime = timedAckReader.ReadByte();
    bool timedAckOk = timedControlAck.Length == 12 && timedAckHeader.Sequence == ((helloAck + 4) & 0x3FFF) &&
        timedAckHeader.Ack == ((helloSeq + 1) & 0x3FFF) && timedAckHeader.FirstHistoryWord == 3 &&
        timedAckHasPacketInfo && timedAckJitterClock == 321 && timedAckHasFrameTime && timedAckFrameTime == 50;
    var sessionState = new ControlSessionState(helloAck + 3, helloSeq, 1, helloPacket);
    var welcomeState = sessionState.PeekNextServerPacket();
    sessionState.CommitWelcome();
    sessionState.ObserveClientPacket(helloSeq + 1); // Login is received but not acknowledged in Welcome.
    var clientWelcomeAck = sessionState.ReserveAck(helloSeq + 2);
    sessionState.StartHeartbeat();
    sessionState.ObserveHeartbeatInput(helloSeq + 3); // NMT_Netspeed arrives between heartbeat ticks.
    bool firstHeartbeatReserved = sessionState.TryReserveHeartbeatAck(out var firstHeartbeat);
    sessionState.ObserveHeartbeatInput(helloSeq + 4); // NMT_Join arrives after the first heartbeat.
    var firstActorState = sessionState.ReserveActorPacket(); // first world packet must ACK Join
    var secondActorState = sessionState.ReserveActorPacket();
    var thirdActorState = sessionState.ReserveActorPacket();
    bool secondHeartbeatReserved = sessionState.TryReserveHeartbeatAck(out var secondHeartbeat);
    byte[] firstHeartbeatPacket = ControlPacket.CreateAck(helloPacket, firstHeartbeat.Sequence,
        firstHeartbeat.ClientAck, firstHeartbeat.ClientHistory, firstHeartbeat.FrameTime);
    byte[] secondHeartbeatPacket = ControlPacket.CreateAck(helloPacket, secondHeartbeat.Sequence,
        secondHeartbeat.ClientAck, secondHeartbeat.ClientHistory, secondHeartbeat.FrameTime);
    var secondHeartbeatHeader = ControlPacket.ReadPacketHeader(secondHeartbeatPacket);
    bool sessionFlowOk = welcomeState.Sequence == helloAck + 3 && welcomeState.ClientAck == helloSeq &&
        welcomeState.ClientHistory == 1 && welcomeState.FrameTime == 50 &&
        clientWelcomeAck.Sequence == helloAck + 4 && clientWelcomeAck.ClientAck == helloSeq + 2 &&
        clientWelcomeAck.ClientHistory == 7 &&
        firstHeartbeatReserved && firstHeartbeat.Sequence == helloAck + 5 &&
        firstHeartbeat.ClientAck == helloSeq + 3 && firstHeartbeat.ClientHistory == 15 &&
        firstHeartbeat.FrameTime == 50 && firstHeartbeatPacket.Length == 12 && secondHeartbeatReserved &&
        secondHeartbeat.Sequence == helloAck + 9 && secondHeartbeat.ClientAck == helloSeq + 4 &&
        secondHeartbeat.ClientHistory == 31 && secondHeartbeat.FrameTime == 50 &&
        secondHeartbeatHeader.Ack == ((helloSeq + 4) & 0x3FFF) && secondHeartbeatHeader.FirstHistoryWord == 31 &&
        firstActorState.Sequence == helloAck + 6 && firstActorState.ClientAck == helloSeq + 4 && firstActorState.ClientHistory == 31 &&
        secondActorState.Sequence == helloAck + 7 && secondActorState.ClientAck == firstActorState.ClientAck &&
        secondActorState.ClientHistory == firstActorState.ClientHistory &&
        thirdActorState.Sequence == helloAck + 8 && thirdActorState.ClientAck == firstActorState.ClientAck &&
        thirdActorState.ClientHistory == firstActorState.ClientHistory;
    Log($"{(welcomeOk ? "PASS" : "FAIL")} generated stateful NMT_Welcome: seq={welcomePacketHeader.Sequence} ack={welcomePacketHeader.Ack} len={welcomePacket.Length} NMT={welcomeNmt}");
    Log($"{(initialAckOk ? "PASS" : "FAIL")} generated ACK-only: seq={initialAckHeader.Sequence} ack={initialAckHeader.Ack} len={initialControlAck.Length}");
    Log($"{(timedAckOk ? "PASS" : "FAIL")} generated timed ACK-only: seq={timedAckHeader.Sequence} ack={timedAckHeader.Ack} history={timedAckHeader.FirstHistoryWord} len={timedControlAck.Length}");
    Log($"{(sessionFlowOk ? "PASS" : "FAIL")} stateful Welcome ACK + Join ACK via Actor/heartbeat: first={firstHeartbeat.Sequence} ack={firstHeartbeat.ClientAck} history={firstHeartbeat.ClientHistory} ActorAck={firstActorState.ClientAck}/{firstActorState.ClientHistory} next={secondHeartbeat.Sequence} ack={secondHeartbeat.ClientAck}/{secondHeartbeat.ClientHistory}");

    var actors = new WorldReplicationOptions().CreateInitialActors();
    bool actorSpawnOk = actors.Count == 4;
    int actorPacketSequence = firstActorState.Sequence;
    foreach (var actor in actors)
    {
        IReadOnlyList<ulong> actorMustBeMapped = actor.ChannelIndex == 5 ? [actor.ArchetypeGuid] : [];
        byte[] actorPacket = ActorSpawnPacket.Create(helloPacket, actorPacketSequence++, firstActorState.ClientAck,
            firstActorState.ClientHistory, actor, 321, 50, actorMustBeMapped);
        var actorReader = new BitReader(actorPacket);
        uint prefix = (uint)actorReader.ReadBits(6);
        uint header = actorReader.ReadUInt32();
        uint history = actorReader.ReadUInt32();
        bool actorHasPacketInfo = actorReader.ReadBit();
        int actorJitter = ReadSerializeInt(actorReader, 1024);
        bool hasFrame = actorReader.ReadBit();
        byte frame = actorReader.ReadByte();
        bool openClose = actorReader.ReadBit();
        bool open = actorReader.ReadBit();
        bool close = actorReader.ReadBit();
        bool paused = actorReader.ReadBit();
        bool actorReliable = actorReader.ReadBit();
        uint channel = actorReader.ReadPackedUInt32();
        bool exports = actorReader.ReadBit();
        bool mapped = actorReader.ReadBit();
        bool actorPartial = actorReader.ReadBit();
        int actorChannelSequence = (int)actorReader.ReadBits(10);
        bool hardcodedName = actorReader.ReadBit();
        uint actorChannelName = actorReader.ReadPackedUInt32();
        int payloadBits = ReadSerializeInt(actorReader, 8192);
        bool validPayload = payloadBits <= actorReader.BitsLeft;
        var actorPayload = new BitReader(actorPacket, actorReader.Position + payloadBits) { Position = actorReader.Position };
        bool hasNetFieldExportLayout = actorPayload.ReadBit();
        int exportCount = actorPayload.ReadInt32();
        var exportsDecoded = new List<(ulong Guid, byte Flags, ulong OuterGuid, string Path, string OuterPath)>();
        for (int i = 0; i < exportCount && i < 8; i++)
        {
            exportsDecoded.Add(ReadObjectExport(actorPayload));
        }
        // Must-be-mapped GUIDs (the async-loaded player character marks its archetype; base classes do not).
        bool expectMustBeMapped = actor.ChannelIndex == 5;
        int mustBeMappedCount = mapped ? actorPayload.ReadUInt16() : 0;
        var mustBeMappedGuids = new List<ulong>();
        for (int i = 0; i < mustBeMappedCount && i < 8; i++) mustBeMappedGuids.Add(actorPayload.ReadPackedUInt64());
        ulong actorGuid = actorPayload.ReadPackedUInt64();
        ulong archetypeGuid = actorPayload.ReadPackedUInt64();
        ulong levelGuid = actorPayload.ReadPackedUInt64(); // null (0): actor belongs to the persistent level
        actorSpawnOk &= validPayload && prefix == 0x14 &&
            ((header >> 18) & 0x3FFF) == (uint)((actorPacketSequence - 1) & 0x3FFF) &&
            ((header >> 4) & 0x3FFF) == (uint)(firstActorState.ClientAck & 0x3FFF) && history == firstActorState.ClientHistory &&
            actorHasPacketInfo && actorJitter == 321 && hasFrame && frame == 50 && openClose && open && !close &&
            !paused && actorReliable && channel == actor.ChannelIndex && exports && mapped == expectMustBeMapped && !actorPartial &&
            actorChannelSequence == actor.ReliableSequence && hardcodedName && actorChannelName == 102 &&
            !hasNetFieldExportLayout && exportCount == 1 &&
            exportsDecoded[0] == (actor.ArchetypeGuid, (byte)1, actor.PackageGuid, actor.ArchetypePath[(actor.ArchetypePath.LastIndexOf('.') + 1)..], actor.ClassPath[..actor.ClassPath.LastIndexOf('.')]) &&
            (!expectMustBeMapped || (mustBeMappedCount == 1 && mustBeMappedGuids[0] == actor.ArchetypeGuid)) &&
            actorGuid == actor.ActorGuid && archetypeGuid == actor.ArchetypeGuid && levelGuid == 0;
    }
    Log($"{(actorSpawnOk ? "PASS" : "FAIL")} generated PlayerController/PlayerState/Pawn Actor opens from Mint asset paths ({actors.Count} packets; no sockets)");

    bool actorPropertiesOk = true;
    const ulong smokePlayerRoleId = 100_000_000_000UL;
    var propertyCases = new (int Channel, int Sequence, uint[] Handles, string StringValue, ulong UInt64Value)[]
    {
        (4, 119, [28, 30], "Mint", smokePlayerRoleId),
    };
    int propertyPacketSequence = actorPacketSequence;
    foreach (var test in propertyCases)
    {
        var caseFields = new List<(uint Handle, Action<BitWriter> WritePayload)>();
        for (int i = 0; i < test.Handles.Length; i++)
        {
            uint h = test.Handles[i];
            if (h == 28)
            {
                var name = System.Text.Encoding.UTF8.GetBytes(test.StringValue + "\0");
                caseFields.Add((h, w => { w.WriteInt32(name.Length); w.WriteBytes(name); }));
            }
            else if (h == 30) { ulong v = test.UInt64Value; caseFields.Add((h, w => w.WriteUInt64(v))); }
        }
        var propertyPacket = ActorPropertyPacket.Create(helloPacket, propertyPacketSequence++,
            firstActorState.ClientAck, firstActorState.ClientHistory, test.Channel, test.Sequence, caseFields, 321, 50);
        var propertyReader = new BitReader(propertyPacket);
        _ = propertyReader.ReadBits(6);
        uint propertyHeader = propertyReader.ReadUInt32();
        uint propertyHistory = propertyReader.ReadUInt32();
        bool hasInfo = propertyReader.ReadBit();
        int propertyJitter = ReadSerializeInt(propertyReader, 1024);
        bool propertyHasFrame = propertyReader.ReadBit();
        byte propertyFrame = propertyReader.ReadByte();
        bool propertyOpenClose = propertyReader.ReadBit();
        bool propertyPaused = propertyReader.ReadBit();
        bool propertyReliable = propertyReader.ReadBit();
        uint propertyChannel = propertyReader.ReadPackedUInt32();
        bool hasExports = propertyReader.ReadBit();
        bool hasMapped = propertyReader.ReadBit();
        bool propertyPartial = propertyReader.ReadBit();
        int propertyChannelSequence = (int)propertyReader.ReadBits(10);
        bool hasChannelName = propertyReader.ReadBit();
        uint propertyChannelName = propertyReader.ReadPackedUInt32();
        int bunchBits = ReadSerializeInt(propertyReader, 8192);
        var blockReader = new BitReader(propertyPacket, propertyReader.Position + bunchBits) { Position = propertyReader.Position };
        bool hasLayout = blockReader.ReadBit();
        bool isActorBlock = blockReader.ReadBit();
        int blockBits = (int)blockReader.ReadPackedUInt32();
        var repReader = new BitReader(propertyPacket, blockReader.Position + blockBits) { Position = blockReader.Position };
        // Official NTE RepLayout format: checksum marker false, then packed handle and native value.
        bool valuesOk = !repReader.ReadBit();
        for (int i = 0; i < test.Handles.Length; i++)
        {
            valuesOk &= repReader.ReadPackedUInt32() == test.Handles[i];
            if (test.Handles[i] == 28) valuesOk &= ReadFString(repReader) == test.StringValue;
            else if (test.Handles[i] == 30) valuesOk &= repReader.ReadBits(64) == test.UInt64Value;
        }
        valuesOk &= repReader.ReadPackedUInt32() == 0; // terminator
        actorPropertiesOk &= ((propertyHeader >> 18) & 0x3FFF) == (uint)((propertyPacketSequence - 1) & 0x3FFF) &&
            propertyHistory == firstActorState.ClientHistory && hasInfo && propertyJitter == 321 &&
            propertyHasFrame && propertyFrame == 50 && !propertyOpenClose && !propertyPaused && propertyReliable &&
            propertyChannel == test.Channel && !hasExports && !hasMapped && !propertyPartial && propertyChannelSequence == test.Sequence &&
            hasChannelName && propertyChannelName == 102 && hasLayout && isActorBlock && blockBits == repReader.Position - blockReader.Position && valuesOk;
    }
    Log($"{(actorPropertiesOk ? "PASS" : "FAIL")} generated RepLayout update: PlayerState identity (ch4 28/30; no sockets)");

    byte[] rpcPacket = ActorRpcPacket.Create(helloPacket, propertyPacketSequence,
        firstActorState.ClientAck, firstActorState.ClientHistory, channelIndex: 3,
        reliableSequence: 120, functionIndex: 42, functionCount: 182, pawnGuid: 6,
        jitterClockMs: 321, frameTime: 50);
    var rpcReader = new BitReader(rpcPacket);
    uint rpcPrefix = (uint)rpcReader.ReadBits(6);
    uint rpcHeader = rpcReader.ReadUInt32();
    uint rpcHistory = rpcReader.ReadUInt32();
    bool rpcHasInfo = rpcReader.ReadBit();
    int rpcJitter = ReadSerializeInt(rpcReader, 1024);
    bool rpcHasFrame = rpcReader.ReadBit();
    byte rpcFrame = rpcReader.ReadByte();
    bool rpcOpenClose = rpcReader.ReadBit();
    bool rpcPaused = rpcReader.ReadBit();
    bool rpcReliable = rpcReader.ReadBit();
    uint rpcChannel = rpcReader.ReadPackedUInt32();
    bool rpcExports = rpcReader.ReadBit();
    bool rpcMapped = rpcReader.ReadBit();
    bool rpcPartial = rpcReader.ReadBit();
    int rpcReliableSequence = (int)rpcReader.ReadBits(10);
    bool rpcHasChannelName = rpcReader.ReadBit();
    uint rpcChannelName = rpcReader.ReadPackedUInt32();
    int rpcBunchBits = ReadSerializeInt(rpcReader, 8192);
    var rpcBlock = new BitReader(rpcPacket, rpcReader.Position + rpcBunchBits) { Position = rpcReader.Position };
    bool rpcHasRepLayout = rpcBlock.ReadBit();
    bool rpcIsActor = rpcBlock.ReadBit();
    int rpcPayloadBits = (int)rpcBlock.ReadPackedUInt32();
    var rpcPayload = new BitReader(rpcPacket, rpcBlock.Position + rpcPayloadBits) { Position = rpcBlock.Position };
    int rpcFunctionIndex = ReadDynamicSerializeInt(rpcPayload, 182);
    int rpcArgumentBits = (int)rpcPayload.ReadPackedUInt32();
    int rpcArgumentStart = rpcPayload.Position;
    var rpcArgument = new BitReader(rpcPacket, rpcPayload.Position + rpcArgumentBits) { Position = rpcPayload.Position };
    bool rpcHasArgsBit = rpcArgument.ReadBit();
    ulong rpcPawnGuid = rpcArgument.ReadPackedUInt64();
    rpcPayload.Position = rpcArgument.Position;
    bool actorRpcOk = rpcPrefix == 0x14 && rpcHasInfo && rpcJitter == 321 && rpcHasFrame && rpcFrame == 50 &&
        !rpcOpenClose && !rpcPaused && rpcReliable && rpcChannel == 3 && !rpcExports && !rpcMapped && !rpcPartial &&
        rpcReliableSequence == 120 && rpcHasChannelName && rpcChannelName == 102 &&
        rpcHasRepLayout == false && rpcIsActor && rpcPayloadBits == rpcPayload.Position - rpcBlock.Position &&
        rpcFunctionIndex == 42 && rpcArgumentBits == rpcArgument.Position - rpcArgumentStart &&
        rpcHasArgsBit && rpcPawnGuid == 6 && rpcPayload.BitsLeft == 0 && rpcArgument.BitsLeft == 0 &&
        ((rpcHeader >> 18) & 0x3FFF) == (uint)(propertyPacketSequence & 0x3FFF) &&
        ((rpcHeader >> 4) & 0x3FFF) == (uint)(firstActorState.ClientAck & 0x3FFF) && rpcHistory == firstActorState.ClientHistory;
    Log($"{(actorRpcOk ? "PASS" : "FAIL")} generated PlayerController ClientRetryClientRestart RPC (field={rpcFunctionIndex}, argBits={rpcArgumentBits}, Pawn NetGUID={rpcPawnGuid}; no sockets)");

    bool offline = args.Contains("--offline", StringComparer.Ordinal);
    if (offline)
    {
        bool offlineOk = roundTrip && observedHeaders && challengeHeaderOk && welcomeOk && initialAckOk && timedAckOk && sessionFlowOk && actorSpawnOk && actorPropertiesOk && actorRpcOk;
        Log(offlineOk ? "WORLD PROTOCOL CHECK OK (offline; no sockets opened)" : "WORLD PROTOCOL CHECK FAILED");
        return offlineOk ? 0 : 1;
    }

    // 3) Send a generated client Initial, answer the challenge, expect an Ack.
    var world = new WorldServer(0, Log);
    world.Start();
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    _ = world.RunAsync(cts.Token);
    using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var server = new IPEndPoint(IPAddress.Loopback, world.Port);
    var diagnosticProbe = RandomNumberGenerator.GetBytes(19);
    diagnosticProbe[0] = 0; // generated non-handshake probe; only exercises bounded diagnostics
    await udp.SendAsync(diagnosticProbe, server);
    string? diagnosticFile = null;
    for (int i = 0; i < 20 && diagnosticFile is null; i++)
    {
        await Task.Delay(25);
        diagnosticFile = Directory.GetFiles(world.DiagnosticDirectory, "udp-*.bin").FirstOrDefault();
    }
    bool diagnosticOk = diagnosticFile is not null &&
                        (await File.ReadAllBytesAsync(diagnosticFile)).AsSpan().SequenceEqual(diagnosticProbe);
    Log($"{(diagnosticOk ? "PASS" : "FAIL")} bounded unknown-datagram capture");
    bool all = roundTrip && observedHeaders && diagnosticOk && challengeHeaderOk && welcomeOk && initialAckOk && timedAckOk && sessionFlowOk;
    foreach (uint magic in new uint[] { 0x10, 0x1C, 0x00 })
    {
        var initialPacket = new HandshakePacket(HandshakeType.Initial, 1, 0x2E6011B6, 0, false,
            -1.0, RandomNumberGenerator.GetBytes(HandshakePacket.CookieLength), MagicValue: magic);
        var initial = initialPacket.Serialize(magic == 0x10 ? 52 : 54);
        await udp.SendAsync(initial, server);
        var challenge = HandshakePacket.Parse((await udp.ReceiveAsync(cts.Token)).Buffer);
        bool okChallenge = challenge.Type == HandshakeType.Challenge && challenge.Timestamp > 0 && challenge.MagicValue == magic;
        Log($"{(okChallenge ? "PASS" : "FAIL")} challenge magic={challenge.MagicValue:x} ts={challenge.Timestamp:F3}");
        var response = new HandshakePacket(HandshakeType.Response, 2, initialPacket.SideId, 0, challenge.SecretId,
            challenge.Timestamp, challenge.Cookie, MagicValue: challenge.MagicValue);
        await udp.SendAsync(response.Serialize(55), server);
        var ack = HandshakePacket.Parse((await udp.ReceiveAsync(cts.Token)).Buffer);
        bool okAck = ack.Type == HandshakeType.Ack && ack.Timestamp == -1.0 && ack.MagicValue == magic &&
                     ack.Cookie.AsSpan().SequenceEqual(challenge.Cookie);
        Log($"{(okAck ? "PASS" : "FAIL")} ack magic={ack.MagicValue:x} ts={ack.Timestamp} secret={ack.SecretId}");
        all &= okChallenge && okAck;

        if (magic == 0x10)
        {
            await udp.SendAsync(helloPacket, server);
            byte[] receivedChallenge = (await udp.ReceiveAsync(cts.Token)).Buffer;
            byte[] receivedHelloAck = (await udp.ReceiveAsync(cts.Token)).Buffer;
            var receivedChallengeHeader = ControlPacket.ReadPacketHeader(receivedChallenge);
            var receivedHelloAckHeader = ControlPacket.ReadPacketHeader(receivedHelloAck);
            bool serverChallengeOk = receivedChallenge.Length == 33 && receivedChallengeHeader.Sequence == ((helloAck + 1) & 0x3FFF) &&
                receivedChallengeHeader.Ack == ((helloSeq - 1) & 0x3FFF);
            bool serverHelloAckOk = receivedHelloAck.Length == 10 && receivedHelloAckHeader.Sequence == ((helloAck + 2) & 0x3FFF) &&
                receivedHelloAckHeader.Ack == helloSeq && receivedHelloAckHeader.FirstHistoryWord == 1;
            byte[] expectedWorldWelcome = ControlPacket.CreateWelcome(loginPacket, challenge.Cookie, helloAck + 3, helloSeq, 1, 50);
            await udp.SendAsync(loginPacket, server);
            byte[] receivedWelcome = (await udp.ReceiveAsync(cts.Token)).Buffer;
            var receivedWelcomeHeader = ControlPacket.ReadPacketHeader(receivedWelcome);
            bool serverWelcomeOk = receivedWelcome.AsSpan().SequenceEqual(expectedWorldWelcome) &&
                receivedWelcomeHeader.Sequence == ((helloAck + 3) & 0x3FFF) && receivedWelcomeHeader.Ack == helloSeq;
            Log($"{(serverChallengeOk ? "PASS" : "FAIL")} world NMT_Challenge sequence");
            Log($"{(serverHelloAckOk ? "PASS" : "FAIL")} world Hello ACK-only sequence");
            Log($"{(serverWelcomeOk ? "PASS" : "FAIL")} world stateful NMT_Welcome sequence/history");
            all &= serverChallengeOk && serverHelloAckOk && serverWelcomeOk;
        }
    }
    Log(all ? "WORLD SMOKE OK" : "WORLD SMOKE FAILED");
    return all ? 0 : 1;
}

if (mode == "smoke")
{
    var worldReplicationOptions = new WorldReplicationOptions();
    var server = new GateServer(new GateOptions { Port = 0 }, Log,
        (_, player) => worldReplicationOptions.SetPlayerRoleId(player.EntityId));
    server.Start();
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    _ = server.RunAsync(cts.Token);

    byte[] login = args.Length > 1 ? File.ReadAllBytes(args[1]) : SyntheticLogin();
    using var tcp = new TcpClient();
    await tcp.ConnectAsync("127.0.0.1", server.Port);
    var s = tcp.GetStream();
    await GateFrame.WriteAsync(s, login);
    await GateFrame.WriteAsync(s, new GateEnvelope(GateMessageId.Heartbeat, null, Heartbeat(12345)).Serialize());

    var expected = new[] { GateMessageId.ServerInfo, GateMessageId.SessionHash, GateMessageId.EnterWorld, GateMessageId.HeartbeatReply, GateMessageId.PlayerData, GateMessageId.PlayerData, GateMessageId.HeartbeatReply };
    int failures = 0;
    var layout460 = GateReplies.ServerInfo("20200704", new string('I', 13), new byte[32], DateTime.UnixEpoch, TimeSpan.Zero);
    bool faithful460 = CheckFaithfulLayout("0x460", layout460, 168, 0x20, 0x06, 56,
        [8, 12, 16, 7, 20, 24, 28, 40, 48, 32, 36],
        new Dictionary<int, int> { [10] = 0x58, [1] = 0x60, [0] = 0x74, [9] = 0x84 });
    var layout45d = GateReplies.EnterWorld(new string('U', 10), new string('W', 17), new string('T', 98), new string('B', 73), 1, 2);
    bool faithful45d = CheckFaithfulLayout("0x45D", layout45d, 364, 0x28, 0x08, 68, // 1.6.0: the table is 4 bytes larger and the end is padded (role-check compares the official bytes)
        [48, 8, 12, 16, 20, 24, 28, 56, 32, 0, 36, 40, 7, 44],
        new Dictionary<int, int> { [3] = 0x6c, [8] = 0x7c, [4] = 0xcc, [6] = 0xe4, [5] = 0xec, [2] = 0x154, [1] = 0x15c });
    failures += faithful460 ? 0 : 1;
    failures += faithful45d ? 0 : 1;
    foreach (var want in expected)
    {
        var msg = await GateFrame.ReadAsync(s, cts.Token) ?? throw new EndOfStreamException();
        var env = GateEnvelope.Parse(msg);
        // 0x671 is LZ4-compressed: decompress before reading its table.
        var t = env.MessageId == GateMessageId.PlayerData ? default : FbTable.Root(env.Payload);
        string detail = env.MessageId switch
        {
            GateMessageId.ServerInfo => $"date={t.GetString(0)} ip={t.GetString(1)} key={t.GetVector(9)?.Length} utc={new DateTime(t.GetInt64(7)):u}",
            GateMessageId.SessionHash => $"hash={t.GetString(0)}",
            GateMessageId.EnterWorld => $"uid={t.GetString(1)} world={t.GetString(4)} bp={t.GetString(8)?.Split('.')[^1]} entity={t.GetUInt64(7)}",
            GateMessageId.HeartbeatReply => $"echo={t.GetUInt32(0)} utc={new DateTime(t.GetInt64(1)):u}",
            GateMessageId.PlayerData => $"entity={GateReplies.ParsePlayerData(env.Payload).EntityId} records={GateReplies.ParsePlayerData(env.Payload).Records.Length}B",
            _ => "",
        };
        if (env.MessageId == GateMessageId.EnterWorld)
        {
            ulong roleId = t.GetUInt64(7);
            bool synchronized = roleId != 0 && worldReplicationOptions.PlayerRoleId == roleId;
            if (!synchronized) failures++;
            detail += $" worldRoleIdSync={synchronized}";
        }
        bool ok = env.MessageId == want;
        if (!ok) failures++;
        Log($"{(ok ? "PASS" : "FAIL")} 0x{env.MessageId:x} extra={env.Extra?.ToString() ?? "-"} len={msg.Length} {detail}");
        File.WriteAllBytes(Path.Combine(Path.GetTempPath(), $"nte_smoke_s2c_{env.MessageId:x}.bin"), msg);
    }
    Log(failures == 0 ? "SMOKE OK" : $"SMOKE FAILED ({failures})");
    return failures == 0 ? 0 : 1;
}

Console.Error.WriteLine("usage: Mint.GameServer serve|smoke");
return 2;

static byte[] Heartbeat(uint value)
{
    var b = new FlatBufferBuilder(32);
    b.StartTable(1);
    b.AddUint(0, value, 0);
    b.Finish(b.EndTable());
    return b.SizedByteArray();
}

static byte[] SyntheticLogin()
{
    var b = new FlatBufferBuilder(256);
    var token = b.CreateString("00000000000000000000000000000000_000000000000");
    var lang = b.CreateString("es");
    var region = b.CreateString("EC");
    var app = b.CreateString("3000001");
    var dev = b.CreateString("00000000-0000-0000-0000-000000000000");
    var uid = b.CreateString("1000001");
    var date = b.CreateString("20191124");
    b.StartTable(18);
    b.AddOffset(0, date.Value, 0);
    b.AddOffset(1, uid.Value, 0);
    b.AddOffset(2, dev.Value, 0);
    b.AddUint(3, 2, 0);
    b.AddOffset(5, app.Value, 0);
    b.AddOffset(6, region.Value, 0);
    b.AddOffset(8, lang.Value, 0);
    b.AddOffset(10, token.Value, 0);
    b.AddOffset(11, token.Value, 0);
    b.Finish(b.EndTable());
    return new GateEnvelope(GateMessageId.LoginRequest, null, b.SizedByteArray()).Serialize();
}
