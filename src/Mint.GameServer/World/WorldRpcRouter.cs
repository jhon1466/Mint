using System.Text;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>
/// C2S UE5 Actor bunch parser and RPC dispatcher.
/// Decodes incoming client RPCs on Actor channels (ch3 PC, ch4 PS, ch5 Pawn) and routes them
/// to Mint systems (character switching, teleports, etc.) while keeping logs concise.
/// The character-change request is AHTPlayerCharacter::ServerChangeCharacter on the pawn
/// channel (ch5-10); the old ch3 fn=270 handler is only a legacy fallback.
/// </summary>
internal sealed class WorldRpcRouter(
    Action<string> log,
    Func<WorldSession, uint, uint, string, Task>? onSwitchCharacter = null,
    Func<WorldSession, Task>? onHeartbeat = null,
    Func<WorldSession, int, float, Task>? onMove = null,
    Func<WorldSession, ulong, IReadOnlyList<AbilitySystem.Call>, Task>? onAbilities = null,
    Func<WorldSession, ulong, IReadOnlyList<ushort>, Task>? onKeys = null,
    Func<WorldSession, double>? clock = null,
    Func<WorldSession, int, BitReader, int, Task>? onFormation = null,
    Func<WorldSession, int, int, RpcReader, Task<bool>>? onRequest = null,
    Func<WorldSession, IReadOnlyList<LevelRequest>, Task>? onLevels = null,
    Func<WorldSession, ulong, int, AbilitySystem.EffectRequest, Task>? onEffect = null,
    Func<WorldSession, ulong, byte[], int, int, Task>? onGauge = null,
    Func<WorldSession, ulong, bool, Task>? onVehicleCombat = null,
    Func<WorldSession, ulong, bool, int, Task>? onSelfieDrone = null,
    Func<WorldSession, ulong, Task>? onRoomPairEnd = null)
{
    const int MaxBunchPayloadBits = 8192, MaxPieceBits = 8192 * 16;
    public const int ServerHeartbeatFn = 512;
    public const int ClientHeartbeatResponseFn = 169;
    public const int ServerRequestTeleportToFn = 279;
    /// <summary>ACharacter::ServerMovePacked / ClientMoveResponsePacked fields on the pawn (engine class, same in 1.5.5 and 1.6.0).</summary>
    public const int ServerMovePackedFn = 42;
    const int ServerUpdateCameraFn = 87;
    public const int ClientMoveResponsePackedFn = 33;
    /// <summary>APlayerController::ServerUpdateLevelVisibility / ClientAckUpdateLevelVisibility.</summary>
    public const int ServerUpdateLevelVisibilityFn = 88, ClientAckUpdateLevelVisibilityFn = 18;

    public async Task DispatchPacketAsync(WorldSession session, byte[] packet)
    {
        if (packet.Length < 14) return;
        try
        {
            var r = new BitReader(packet);
            int totalBits = packet.Length * 8;
            // Find the trailing FlushNet/stateless terminator bits to avoid over-reading padding
            r.ReadBits(6); // connection prefix
            uint packed = r.ReadUInt32();
            int historyWords = (int)(packed & 0xF) + 1;
            for (int i = 0; i < historyWords; i++) r.ReadUInt32();

            if (r.ReadBit()) // packet info
            {
                ReadSerializeInt(r, 1024);
                // hasServerFrameTime: only the server appends the frame-time byte after this bit. Reading it
                // from client packets shifted every following bunch by 8 bits, so Mint silently missed nearly
                // all client RPCs, including the character change request and the moves (F-151).
                r.ReadBit();
            }

            // Loop over all bunches packed into this UDP packet
            while (r.Position + 16 < totalBits)
            {
                bool openClose = r.ReadBit();
                bool open = false, close = false;
                if (openClose)
                {
                    open = r.ReadBit();
                    close = r.ReadBit();
                    if (close) ReadSerializeInt(r, 16);
                }
                bool paused = r.ReadBit();
                bool reliable = r.ReadBit();
                int channel = (int)r.ReadPackedUInt32();
                bool hasExports = r.ReadBit();
                bool hasMustBeMapped = r.ReadBit();
                bool partial = r.ReadBit();
                int sequence = reliable ? (int)r.ReadBits(10) : -1;
                // First piece, last piece with exports, last piece: after the sequence (F-189, 334 official pieces).
                bool first = partial && r.ReadBit(), exportsEnd = partial && r.ReadBit(), last = partial && r.ReadBit();
                if (open || reliable)
                {
                    if (r.ReadBit()) r.ReadPackedUInt32();
                    else break;
                }

                int payloadBits = ReadSerializeInt(r, MaxBunchPayloadBits);
                if (payloadBits <= 0 || r.Position + payloadBits > totalBits)
                    break;
                int bunchEnd = r.Position + payloadBits;

                // The client repeats a reliable bunch until it is acknowledged: handling it twice would charge twice.
                if (reliable && !session.AcceptReliable(channel, sequence))
                {
                    r.Position = bunchEnd;
                    continue;
                }

                if (partial && reliable && !openClose && !paused)
                {
                    // Big calls (hits on several enemies) arrive in pieces, in order.
                    if (first) session.Pieces.Remove(channel);
                    if (first && !hasExports && !hasMustBeMapped) session.Pieces[channel] = new BitWriter();
                    if (session.Pieces.TryGetValue(channel, out var whole))
                    {
                        for (int i = 0; i < payloadBits; i++) whole.WriteBit(r.ReadBit());
                        if (whole.Position > MaxPieceBits) session.Pieces.Remove(channel);
                        else if (last)
                        {
                            session.Pieces.Remove(channel);
                            await HandlePayloadAsync(session, whole.ToRawBytes(), 0, whole.Position, channel, true);
                        }
                    }
                }
                else if (!hasExports && !hasMustBeMapped && !openClose && !paused && !partial && payloadBits > 4)
                    await HandlePayloadAsync(session, packet, r.Position, payloadBits, channel, reliable);

                // Advance to next bunch in this packet
                r.Position = bunchEnd;
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentOutOfRangeException)
        {
            Unread(session, "packet", ex, packet, 0, packet.Length * 8);
        }
    }

    /// <summary>One request on its own: if it cannot be read, those that come after it in the message are still answered.</summary>
    async Task<bool> RequestAsync(WorldSession session, int channel, int function, byte[] packet, int start, int bits)
    {
        try { return await onRequest!(session, channel, function, new RpcReader(new BitReader(packet) { Position = start }, bits) { NameOf = session.PlacedName }); }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentOutOfRangeException)
        {
            Unread(session, $"request ch={channel} fn={function}", ex, packet, start, bits);
            return true;
        }
    }

    /// <summary>What cannot be read is never dropped in silence (errores.md): the whole message goes to the log to repeat the case.</summary>
    void Unread(WorldSession session, string what, Exception ex, byte[] data, int start, int bits)
    {
        if (++session.UnreadLogged > 40) return;
        var copy = new BitWriter();
        var from = new BitReader(data) { Position = start };
        for (int i = 0; i < Math.Min(bits, 12_000) && from.Position < data.Length * 8; i++) copy.WriteBit(from.ReadBit());
        log($"[{session.Endpoint}] C2S unreadable {what}: {ex.Message} ({bits} bits) {Convert.ToHexString(copy.ToRawBytes())}");
    }

    /// <summary>Content blocks of one bunch.</summary>
    internal async Task HandlePayloadAsync(WorldSession session, byte[] packet, int start, int payloadBits, int channel, bool reliable)
    {
        var r = new BitReader(packet) { Position = start };
        int bunchEnd = start + payloadBits;
        if (channel == 0) return; // control messages of the connection: they are read elsewhere
        List<LevelRequest> levels = [];
        try
        {
                    while (r.Position + 4 < bunchEnd)
                    {
                    int blockStart = r.Position;
                    bool repLayout = r.ReadBit();
                    bool isActor = r.ReadBit();
                    if (!repLayout && !isActor)
                    {
                        // Subobject content block (inventory/appearance/formation requests target these).
                        // Log its shape once per payload size so a client request is never silent.
                        if (session.MarkC2SBunchSeen(channel, false, -payloadBits))
                            log($"[{session.Endpoint}] C2S subobject bunch ch={channel} bits={payloadBits} head={PeekHex(packet, r.Position, 16)}");
                        var (component, outer, name) = ReadObject(r);
                        ulong statePawn = name == TutorialSystem.StateComponentName ? outer
                            : session.StateComponents.FirstOrDefault(s => s.Value == component).Key;
                        int componentBits = (int)r.ReadPackedUInt32();
                        if (component == 0 || componentBits <= 0 || r.Position + componentBits > bunchEnd) break;
                        int componentEnd = r.Position + componentBits;
                        if (reliable && onAbilities is not null && session.Abilities.ContainsKey(component))
                            await onAbilities(session, component, AbilitySystem.ReadCalls(packet, r.Position, componentBits));
                        if (reliable && onGauge is not null && session.Gauges.ContainsKey(component)) await onGauge(session, component, packet, r.Position, componentBits);
                        if (reliable && statePawn != 0)
                        {
                            var states = AbilitySystem.ReadCalls(packet, r.Position, componentBits, TutorialSystem.StateFunctionCount);
                            foreach (var state in states.Where(s => s.Function is TutorialSystem.BreakStateToServerFn or TutorialSystem.EnterStateToServerFn))
                            {
                                var body = new BitReader(packet) { Position = state.Start };
                                int id = state.Bits >= 8 && body.ReadBit() ? (int)body.ReadBits(7) : -1;
                                bool entered = state.Function == TutorialSystem.EnterStateToServerFn;
                                bool selfie = id is TutorialSystem.SelfieNormalWalkState or TutorialSystem.SelfieWalkState or TutorialSystem.SelfieDroneState;
                                log($"[{session.Endpoint}] state {id} {(entered ? "enter" : "break")} pawn={statePawn}{(selfie ? " selfie" : "")}");
                                if (id == TutorialSystem.VehicleCombatState && onVehicleCombat is not null) await onVehicleCombat(session, statePawn, entered);
                                if (selfie && onSelfieDrone is not null) await onSelfieDrone(session, statePawn, entered, id);
                                if (!entered && id == TutorialSystem.RoomPairState && onRoomPairEnd is not null) await onRoomPairEnd(session, statePawn);
                                if (!entered && id == ExplorationSystem.CaseInteractState) session.SceneBroken(Environment.TickCount64);
                                if (!entered && id == TutorialSystem.LevelTransferState)
                                {
                                    session.Arrivals++;
                                    log($"[{session.Endpoint}] transfer finished");
                                }
                            }
                            double now = clock?.Invoke(session) ?? double.NaN;
                            ushort[] keys = [.. states.Select(s => AbilitySystem.StateKey(s, now)).OfType<ushort>().Distinct()];
                            if (keys.Length > 0 && onKeys is not null) await onKeys(session, statePawn, keys);
                            r.Position = componentEnd;
                        }
                        while ((component == PlayerComponent.Vehicle.Guid || name == PlayerComponent.Vehicle.Name) && reliable && onRequest is not null && r.Position + 8 < componentEnd)
                        {
                            int call = ReadSerializeInt(r, PlayerComponent.Vehicle.FunctionCount);
                            int callBits = (int)r.ReadPackedUInt32();
                            int next = r.Position + callBits;
                            if (next > componentEnd) break;
                            await onRequest(session, QuickBarSystem.VehicleChannel, call, new RpcReader(new BitReader(packet) { Position = r.Position }, callBits));
                            r.Position = next;
                        }
                        while (component == CharacterSystem.AchievementComponentGuid && reliable && onRequest is not null && r.Position + 8 < componentEnd)
                        {
                            int call = ReadSerializeInt(r, AchievementSystem.FunctionCount);
                            int callBits = (int)r.ReadPackedUInt32();
                            int next = r.Position + callBits;
                            if (next > componentEnd) break;
                            await onRequest(session, AchievementSystem.Channel, call, new RpcReader(new BitReader(packet) { Position = r.Position }, callBits));
                            r.Position = next;
                        }
                        r.Position = componentEnd;
                    }
                    else if (!repLayout && isActor)
                    {
                        int blockBits = (int)r.ReadPackedUInt32();
                        if (blockBits <= 4 || r.Position + blockBits > bunchEnd) break;
                        {
                            int functionCount = channel switch
                            {
                                3 => CharacterSystem.PlayerControllerFunctionCount,
                                4 => CharacterSystem.PlayerStateFunctionCount,
                                _ when session.FormationPawns.Any(p => p.ChannelIndex == channel) => CharacterSystem.PawnFunctionCount,
                                _ => 0,
                            };
                            if (functionCount == 0)
                            {
                                // Channels 5+: pawn and subobject actors. Their RPC table size is not
                                // known for this build, so log the raw shape once instead of guessing.
                                if (session.MarkC2SBunchSeen(channel, true, -payloadBits))
                                    log($"[{session.Endpoint}] C2S actor bunch ch={channel} bits={payloadBits} head={PeekHex(packet, r.Position, 16)}");

                            }
                            int blockEnd = r.Position + blockBits;
                            while (functionCount > 0 && r.Position + 8 < blockEnd) // a block can hold several calls
                            {
                                int fnIndex = ReadSerializeInt(r, functionCount);
                                int argBits = (int)r.ReadPackedUInt32();
                                int nextCall = r.Position + argBits;
                                if (nextCall > blockEnd) break;

                                if (channel == 4 && fnIndex == ServerHeartbeatFn && onHeartbeat is not null)
                                {
                                    await onHeartbeat(session);
                                }
                                else if (channel == 3 && fnIndex == ServerUpdateLevelVisibilityFn)
                                {
                                    if (reliable && ReadLevelRequest(new BitReader(packet) { Position = r.Position }, argBits) is { } level)
                                        levels.Add(level);
                                }
                                else if (channel == 3 && fnIndex == ServerUpdateCameraFn)
                                {
                                    if (ReadView(new BitReader(packet) { Position = r.Position }, argBits) is { } view) session.View = view;
                                }
                                else if (channel == 4 && onFormation is not null && FormationSystem.IsRequest(fnIndex))
                                {
                                    if (r.Position + argBits > bunchEnd) break;
                                    await onFormation(session, fnIndex, new BitReader(packet) { Position = r.Position }, argBits);
                                }
                                else if (reliable && (channel is 3 or 4 || fnIndex is AbilitySystem.PerfectDodgeFn or WeaponSystem.CheckEquipFn or WeaponSystem.TimeDilationFn) && onRequest is not null &&
                                    await RequestAsync(session, channel, fnIndex, packet, r.Position, argBits))
                                {
                                }
                                else if (channel >= 5)
                                {
                                    int argsStart = r.Position;
                                    if (argsStart + argBits > bunchEnd) break;
                                    if (fnIndex is AbilitySystem.ApplyEffectFn or AbilitySystem.RemoveEffectFn && reliable && session.FormationPawns.FirstOrDefault(p => p.ChannelIndex == channel) is { } owner)
                                    {
                                        // The effect goes before the key: with it the client drops the one that it predicted.
                                        if (onEffect is not null && AbilitySystem.ReadEffect(fnIndex, packet, argsStart, argBits) is { } request) await onEffect(session, owner.ActorGuid, fnIndex, request);
                                        if (onKeys is not null && fnIndex == AbilitySystem.ApplyEffectFn && AbilitySystem.EffectKey(packet, argsStart, argBits) is { } effectKey)
                                            await onKeys(session, owner.ActorGuid, [effectKey]);
                                    }
                                    else if (fnIndex == ServerMovePackedFn)
                                    {
                                        if (onMove is not null && TryReadMove(packet, argsStart, argBits, out var move))
                                            { session.Reported(move); await onMove(session, channel, move.Time); }
                                    }
                                    else if (fnIndex == GravityFn && ReadsDown(packet, argsStart, argBits) is { } down) session.OnWall = !down;
                                    else if (reliable && onSwitchCharacter is not null &&
                                        TryReadSwitchRequest(session, packet, argsStart, argBits, out var target))
                                    {
                                        log($"[{session.Endpoint}] C2S ServerChangeCharacter ch={channel} fn={fnIndex} -> {target.CharacterId} ({target.Solt}-{target.Serial})");
                                        await onSwitchCharacter(session, target.Solt, target.Serial, target.CharacterId);
                                    }
                                    else if (session.MarkC2SBunchSeen(channel, isActor, fnIndex))
                                    {
                                        log($"[{session.Endpoint}] C2S pawn RPC ch={channel} {RpcNames.Describe(5, fnIndex)} argBits={argBits} args={PeekHex(packet, r.Position, (argBits + 7) / 8)}");
                                    }
                                }
                                else if (reliable && session.MarkC2SBunchSeen(channel, isActor, fnIndex))
                                {
                                    log($"[{session.Endpoint}] C2S RPC ch={channel} {RpcNames.Describe(channel, fnIndex)} argBits={argBits} args={PeekHex(packet, r.Position, Math.Min(64, (argBits + 7) / 8))}");
                                }
                                r.Position = nextCall;
                            }
                            r.Position = blockEnd;
                        }
                    }
                    if (r.Position <= blockStart + 2) break; // subobject or property block: its size is not read here
                    }
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentOutOfRangeException)
        {
            // A malformed bunch must not stop the others of the same packet.
            Unread(session, $"bunch ch={channel}", ex, packet, start, payloadBits);
        }
        if (levels.Count > 0 && onLevels is not null) await onLevels(session, levels);
    }

    /// <summary>
    /// A reference to an object. The client names by path (guid 1, flags, owner, name, checksum) what has not been given a
    /// NetGUID yet, like the state component of the pawns: skipping that form lost everything behind it in the bunch (F-198).
    /// </summary>
    static (ulong Guid, ulong Outer, string? Name) ReadObject(BitReader r, int depth = 0)
    {
        ulong guid = r.ReadPackedUInt64();
        if (guid != 1) return (guid, 0, null);
        if (depth > 8) throw new InvalidDataException("Object path too deep.");
        byte flags = r.ReadByte();
        if ((flags & 1) == 0) return (guid, 0, null);
        ulong outer = ReadObject(r, depth + 1).Guid;
        int length = r.ReadInt32();
        if (length is <= 0 or > 512) throw new InvalidDataException($"Object name of {length} characters.");
        string name = Encoding.UTF8.GetString(r.ReadBytes(length), 0, length - 1);
        if ((flags & 4) != 0) r.ReadUInt32();
        return (guid, outer, name);
    }

    static string PeekHex(byte[] packet, int bitPosition, int maxBytes)
    {
        int availableBits = packet.Length * 8 - bitPosition;
        int bytes = Math.Min(maxBytes, Math.Max(0, availableBits / 8));
        if (bytes <= 0) return "";
        var peek = new BitReader(packet) { Position = bitPosition };
        return Convert.ToHexString(peek.ReadBytes(bytes));
    }

    static string ReadFName(BitReader r)
    {
        if (r.ReadBit()) // hardcoded
        {
            r.ReadPackedUInt32();
            return "";
        }
        int len = r.ReadInt32();
        if (len <= 0 || len > 256) return "";
        byte[] bytes = r.ReadBytes(len);
        r.ReadInt32(); // number
        return Encoding.UTF8.GetString(bytes, 0, Math.Max(0, bytes.Length - 1));
    }

    /// <summary>
    /// AHTPlayerCharacter::ServerChangeCharacter(FHTItemNetID, FName), sent on the current pawn's channel:
    /// [1][solt u32][serial u32][1][FName]. Seven requests in the official capture match this exactly.
    /// Both the item ID and the name must identify the same party member and the arguments must be fully
    /// consumed, so the match does not depend on the build's field number (188 in 1.5.5, 194 in 1.6.0).
    /// </summary>
    internal static bool TryReadSwitchRequest(WorldSession session, byte[] packet, int argsStart, int argBits,
        out FormationPawnEntry target)
    {
        target = null!;
        if (argBits < 131) return false; // 1 + 64 + 1 + the smallest FName (1 + 32 + 32)
        try
        {
            var r = new BitReader(packet) { Position = argsStart };
            if (!r.ReadBit()) return false;
            uint solt = r.ReadUInt32(), serial = r.ReadUInt32();
            var match = session.FormationPawns.FirstOrDefault(p => p.Solt == solt && p.Serial == serial);
            if (match is null || !r.ReadBit()) return false;
            string id = ReadFName(r);
            if (id != match.CharacterId || r.Position != argsStart + argBits) return false;
            target = match;
            return true;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>Pawn: Server_SetTargetGravityDirection. The client turns the character by itself; this only tells it.</summary>
    internal const int GravityFn = 185;

    /// <summary>[1][3 doubles][immediately]: whether the gravity is the usual one. Null if it cannot be read.</summary>
    internal static bool? ReadsDown(byte[] packet, int start, int bits)
    {
        if (bits < 193 || start + bits > packet.Length * 8) return null;
        var r = new BitReader(packet) { Position = start };
        if (!r.ReadBit()) return null;
        r.Position += 128;
        return BitConverter.UInt64BitsToDouble(r.ReadBits(32) | (ulong)r.ReadBits(32) << 32) < -0.99;
    }

    /// <summary>
    /// TimeStamp of ACharacter::ServerMovePacked: [1][packed NumBits][3 x (bit, u16 if set)][7 bits: size N and scale flag]
    /// [3 x N bits][float], then what TryReadMove describes. All 61,269 moves of the official tutorial read this way, and 14,926 of its 14,928
    /// acknowledgements carry the time of one of them (F-174).
    /// </summary>
    internal static bool TryReadMove(byte[] packet, int argsStart, int argBits, out MoveReport move)
    {
        move = default;
        int end = argsStart + argBits;
        if (end > packet.Length * 8) return false;
        var r = new BitReader(packet) { Position = argsStart };
        if (!r.ReadBit()) return false;
        uint moveBits = r.ReadPackedUInt32();
        if (r.Position + moveBits != end) return false;
        Span<int> turn = stackalloc int[3];
        for (int i = 0; i < 3; i++)
            if (r.ReadBit()) turn[i] = (int)r.ReadBits(16);
        if (Vector() is null || r.Position + 32 > end) return false; // unpacked vectors were never seen
        float timeStamp = BitConverter.UInt32BitsToSingle(r.ReadUInt32());
        if (!float.IsFinite(timeStamp) || timeStamp is < 0f or >= 1_000_000f) return false;
        // Then acceleration and location, view, flags and, only if they are not the usual ones, base, bone and movement mode
        // (F-204: 81,544 of 81,544 official movements; the reading of F-193 skipped the acceleration).
        double yaw = turn[1] * 360.0 / 65536;
        move = new(timeStamp, null, yaw, false);
        if (Vector() is null || Vector() is not { } at) return true;
        for (int i = 0; i < 3; i++)
            if (r.Position < end && r.ReadBit()) r.Position += 16;
        if (r.Position < end && r.ReadBit()) r.Position += 8;
        move = new(timeStamp, (at.X / 100, at.Y / 100, at.Z / 100), yaw, r.Position + 3 <= end && r.ReadBits(3) == 0);
        return true;

        (double X, double Y, double Z)? Vector()
        {
            if (r.Position + 7 > end) return null;
            int width = (int)r.ReadBits(7) & 63;
            if (width is 0 or > 40 || r.Position + 3 * width > end) return null;
            return (Axis(width), Axis(width), Axis(width));
        }
        double Axis(int width) { ulong v = r.ReadBits(width); return (v >> (width - 1) & 1) != 0 ? (long)(v | ulong.MaxValue << width) : (long)v; }
    }

    /// <summary>ServerUpdateCamera: [1][7 bits: size N and scale flag][3 x N bits][1][yaw << 16 | pitch], as the engine writes it.</summary>
    internal static (double X, double Y, double Z, double Pitch, double Yaw)? ReadView(BitReader r, int bits)
    {
        int end = r.Position + bits;
        if (bits < 8 || !r.ReadBit()) return null;
        int width = (int)r.ReadBits(7) & 63;
        if (width is 0 or > 40 || r.Position + 3 * width + 1 > end) return null;
        double Axis() { ulong v = r.ReadBits(width); return (v >> (width - 1) & 1) != 0 ? (long)(v | ulong.MaxValue << width) : (long)v; }
        double x = Axis(), y = Axis(), z = Axis();
        uint turn = r.ReadBit() && r.Position + 32 <= end ? r.ReadUInt32() : 0;
        return r.Position == end ? (x, y, z, (turn & 0xFFFF) * 360.0 / 65536, (turn >> 16) * 360.0 / 65536) : null;
    }

    /// <summary>
    /// FUpdateLevelVisibilityLevelInfo: [1][file = package][visible][skip flag][package][file if different][client transaction][packed id].
    /// Only requests to hide a level carry a transaction, and the official server answers those alone (F-174).
    /// </summary>
    static LevelRequest? ReadLevelRequest(BitReader r, int argBits)
    {
        int end = r.Position + argBits;
        if (!r.ReadBit()) return null;
        bool sameFile = r.ReadBit(), visible = r.ReadBit();
        r.ReadBit();
        var (package, number) = Name();
        if (!sameFile) Name();
        bool fromClient = r.ReadBit();
        uint transaction = r.ReadPackedUInt32();
        if (r.Position != end) throw new InvalidDataException("Level visibility request of unknown size.");
        return !visible && fromClient && transaction != 0 ? new LevelRequest(package, number, transaction) : null;

        (string, int) Name()
        {
            if (r.ReadBit()) throw new InvalidDataException("Hardcoded level name.");
            int length = r.ReadInt32();
            if (length is <= 0 or > 512 || r.Position + length * 8 + 32 > end) throw new InvalidDataException($"Level name length {length}.");
            return (Encoding.UTF8.GetString(r.ReadBytes(length), 0, length - 1), r.ReadInt32());
        }
    }

    /// <summary>[1][package][1][client transaction][packed id][can change visibility]: the official answer, bit by bit.</summary>
    internal static void WriteLevelAnswer(BitWriter w, LevelRequest level)
    {
        byte[] name = Encoding.UTF8.GetBytes(level.Package + "\0");
        w.WriteBit(true);
        w.WriteBit(false);
        w.WriteInt32(name.Length);
        w.WriteBytes(name);
        w.WriteInt32(level.Number);
        w.WriteBit(true);
        w.WriteBit(true);
        w.WritePackedUInt32(level.Transaction);
        w.WriteBit(true);
    }

    static int ReadSerializeInt(BitReader r, int max)
    {
        int value = 0, mask = 1;
        while (value + mask < max)
        {
            if (r.ReadBit()) value |= mask;
            mask <<= 1;
        }
        return value;
    }
}
