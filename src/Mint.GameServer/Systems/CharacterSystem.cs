using System.Net.Sockets;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Handles live party character switching (1/2/3/4). The client sends AHTPlayerCharacter::ServerChangeCharacter
/// on its current pawn's channel and marks itself IsSwitching (error 100032 for further presses, cleared by the
/// client after 2 s); the server answers with the possession RPCs and the pawn/PlayerState properties (F-151).
/// </summary>
internal static class CharacterSystem
{
    public const int PawnFunctionCount = 265;
    // Upper bound from the official 1.6.0 stream (F-174): field 18 is written in 8 bits, so the maximum is at most
    // 18 + 256 = 274, and Blueprint field 252 exists. Every value in that range gives the same bits for the fields
    // in use; the former 294 added a ninth bit to fields below 38.
    public const int PlayerControllerFunctionCount = 274;
    public const int PlayerStateFunctionCount = 907;
    public const int ClientCheckAllCharacterChangeFinishFn = 247;
    public const int ClientRestartFn = 42;
    public const int ClientSetCameraModeFn = 47;
    public const int ClientSetViewTargetFn = 53;

    // Constant argument bits copied from the official capture 28/11 (login and all 7 switches identical, F-130).
    const string CameraModeArgBits = "11001100101000000";        // FName CameraMode (after the param-present bit)
    const string ViewTargetTransitionBits =                      // FViewTargetTransitionParams defaults
        "100000000000000000000000000000000100000000000000000000000000000000100";

    // NetGUIDs Mint assigns in WorldReplicationOptions.CreateInitialActors.
    public const ulong PlayerControllerGuid = 2, PlayerStateGuid = 4, InventoryComponentGuid = 10, AchievementComponentGuid = 901;
    const int MoveAckIntervalMs = 100;

    /// <summary>
    /// Acknowledges the client's movement with ACharacter::ClientMoveResponsePacked:
    /// [1][packed NumBits=33][bAckGoodMove=1][float TimeStamp], unreliable, as in the official capture.
    /// Without it the client stops at 96 unacknowledged saved moves.
    /// </summary>
    public static async Task AcknowledgeMoveAsync(UdpClient udp, WorldSession session, int channel, float timeStamp,
        Func<int> getJitterClockMs, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        if (now - session.LastMoveAckMs < MoveAckIntervalMs) return;
        session.LastMoveAckMs = now;

        var state = session.Control;
        var o = state.ReserveActorPacket();
        var packet = ActorRpcPacket.Create(state.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            channelIndex: channel, reliableSequence: 0, functionIndex: WorldRpcRouter.ClientMoveResponsePackedFn,
            functionCount: PawnFunctionCount, writeArgs: w => WriteMoveAckArgs(w, timeStamp),
            jitterClockMs: getJitterClockMs(), frameTime: o.FrameTime, reliable: false);
        await udp.SendAsync(packet, session.Endpoint, ct);
    }

    internal static void WriteMoveAckArgs(BitWriter w, float timeStamp)
    {
        w.WritePackedUInt32(33);
        w.WriteBit(true);
        w.WriteUInt32(BitConverter.SingleToUInt32Bits(timeStamp));
    }

    static void WriteLiteralBits(BitWriter w, string bits)
    {
        foreach (char b in bits) w.WriteBit(b == '1');
    }

    public static void WriteViewTargetArgs(BitWriter w, ulong pawnGuid)
    {
        w.WritePackedUInt64(pawnGuid);
        WriteLiteralBits(w, ViewTargetTransitionBits);
    }

    public static void WriteCameraModeArgs(BitWriter w) => WriteLiteralBits(w, CameraModeArgBits);

    /// <summary>
    /// Official possession sequence for a pawn (ch3): ClientSetViewTarget(pawn, defaults),
    /// ClientSetCameraMode(constant) and ClientRestart(pawn). Sent at login and on every switch.
    /// </summary>
    public static async Task SendPossessionAsync(UdpClient udp, WorldSession session, ulong pawnGuid,
        Func<int> getJitterClockMs, CancellationToken ct)
    {
        var state = session.Control;
        async Task SendAsync(int fn, Action<BitWriter> args)
        {
            var o = state.ReserveActorPacket();
            int seq = session.NextReliableSequence(3);
            var pkt = ActorRpcPacket.Create(state.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                channelIndex: 3, reliableSequence: seq, functionIndex: fn, functionCount: PlayerControllerFunctionCount,
                writeArgs: args, jitterClockMs: getJitterClockMs(), frameTime: o.FrameTime);
            state.TrackReliablePacket(o.Sequence, pkt, Environment.TickCount64);
            await udp.SendAsync(pkt, session.Endpoint, ct);
        }
        await SendAsync(ClientSetViewTargetFn, w => WriteViewTargetArgs(w, pawnGuid));
        await SendAsync(ClientSetCameraModeFn, WriteCameraModeArgs);
        await SendAsync(ClientRestartFn, w => w.WritePackedUInt64(pawnGuid));
    }

    public static async Task HandleSwitchCharacterAsync(
        UdpClient udp,
        WorldSession session,
        uint solt,
        uint serial,
        string characterId,
        Func<int> getJitterClockMs,
        Action<string> log,
        CancellationToken ct,
        Action<string?, string>? onSwitched = null)
    {
        var target = session.FormationPawns.FirstOrDefault(p =>
            (solt != 0 && p.Solt == solt && p.Serial == serial) ||
            (!string.IsNullOrWhiteSpace(characterId) && string.Equals(p.CharacterId, characterId, StringComparison.OrdinalIgnoreCase)));
        if (target is null || target.ActorGuid == session.ActivePawnGuid)
            return;

        var previous = session.FormationPawns.FirstOrDefault(p => p.ActorGuid == session.ActivePawnGuid);
        var state = session.Control;

        async Task SendPropertiesAsync(int channel, IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> fields)
        {
            var o = state.ReserveActorPacket();
            var packet = ActorPropertyPacket.Create(state.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                channelIndex: channel, reliableSequence: session.NextReliableSequence(channel), fields: fields,
                jitterClockMs: getJitterClockMs(), frameTime: o.FrameTime);
            state.TrackReliablePacket(o.Sequence, packet, Environment.TickCount64);
            await udp.SendAsync(packet, session.Endpoint, ct);
        }

        // Same fields the official server changes on each of the seven captured switches (F-151). bHidden is
        // Mint's own: its bench pawns are spawned hidden, so the visible one has to follow the switch.
        // 1) Possession: ViewTarget + CameraMode + ClientRestart.
        await SendPossessionAsync(udp, session, target.ActorGuid, getJitterClockMs, ct);

        // 2) Incoming pawn: damageable, owned by the player state/controller, controlled.
        await SendPropertiesAsync(target.ChannelIndex,
        [
            (2u, w => w.WriteBit(false)),                          // bHidden
            (4u, w => w.WriteBit(true)),                           // bCanBeDamaged
            (19u, w => w.WritePackedUInt64(PlayerStateGuid)),      // APawn::PlayerState
            (20u, w => w.WritePackedUInt64(PlayerControllerGuid)), // APawn::Controller
            (91u, w => w.WriteBit(true)),                          // bIsControlledCharacter
        ]);

        // The weapon is an actor of its own: it shows and hides with its owner (F-224).
        if (session.Weapons.TryGetValue(target.ActorGuid, out var drawn)) await SendPropertiesAsync(drawn.Channel, [(2u, w => w.WriteBit(false))]);
        if (previous is not null && session.Weapons.TryGetValue(previous.ActorGuid, out var kept)) await SendPropertiesAsync(kept.Channel, [(2u, w => w.WriteBit(true))]);

        // 3) AController::Pawn.
        await SendPropertiesAsync(3, [(18u, w => w.WritePackedUInt64(target.ActorGuid))]);

        // 4) Outgoing pawn: released.
        if (previous is not null)
        {
            await SendPropertiesAsync(previous.ChannelIndex,
            [
                (2u, w => w.WriteBit(true)),
                (4u, w => w.WriteBit(false)),
                (19u, w => w.WritePackedUInt64(0)),
                (20u, w => w.WritePackedUInt64(0)),
                (91u, w => w.WriteBit(false)),
            ]);
        }

        // 5) AHTPlayerState::CurrCharacterNetID (1.6.0 handles).
        await SendPropertiesAsync(4,
        [
            (82u, w => w.WriteUInt32(target.Solt)),
            (83u, w => w.WriteUInt32(target.Serial)),
        ]);

        session.ActivePawnGuid = target.ActorGuid;
        onSwitched?.Invoke(previous?.CharacterId, target.CharacterId);
        log($"[{session.Endpoint}] switched character -> {target.CharacterId} (NetID={target.Solt}-{target.Serial}, Pawn NetGUID={target.ActorGuid})");
    }
}
