using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>
/// The selfie drone, as the official server does it (F-293; two captures of 27/12, the same both times).
/// Server_ChangeToDrone: ClientRestart(drone), the drone appears where the client asks, the character lets go of
/// PlayerState and Controller, and the controller takes Pawn and SpawnedDrone. Server_RestoreFromDrone:
/// ClientRestart(character), the drone's channel closes at once, and the same fields go back.
/// It is HTGameData.DronePawnClass: /Game/Blueprints/Drone/HTDrone_BP.HTDrone_BP_C.
/// </summary>
public sealed partial class WorldServer
{
    const int ChangeToDroneFn = 164, RestoreFromDroneFn = 171;
    // RepLayout handles. SpawnedDrone is 30 on the controller: the official bunch carries the drone there.
    const uint PawnPlayerState = 19, PawnController = 20, ControllerPawn = 18, ControllerSpawnedDrone = 30;
    const string DronePackage = "/Game/Blueprints/Drone/HTDrone_BP";
    const string DroneClassPath = DronePackage + ".HTDrone_BP_C";
    const string DroneArchetypePath = DronePackage + ".Default__HTDrone_BP_C";

    /// <summary>The selfie states only are noted: the drone comes with Server_ChangeToDrone and leaves with Server_RestoreFromDrone.</summary>
    Task HandleSelfieDroneAsync(WorldSession session, ulong pawn, bool entered, int stateId)
    {
        log($"[{session.Endpoint}] selfie mode {(entered ? "entered" : "left")}{(stateId == TutorialSystem.SelfieDroneState ? " (drone)" : "")}");
        return Task.CompletedTask;
    }

    async Task OpenDroneAsync(WorldSession session, (double X, double Y, double Z) at, (double Pitch, double Yaw, double Roll) turn, CancellationToken ct)
    {
        if (_udp is null) return;
        if (session.Drone is not null)
        {
            log($"[{session.Endpoint}] drone refused: there is one already");
            return;
        }
        int channel = session.AllocateChannel();
        ulong actor = session.AllocateDynamicGuid();
        // Where the client asks, about 2 m above the character. Inside the character it pushes the whole party
        // away: they enter Falling, and the selfie screen closes itself (E-57).
        var definition = new ActorSpawnDefinition(channel, session.BaseReliableSequence, actor,
            session.PlacedGuid(DronePackage), session.PlacedGuid(DroneArchetypePath), 105,
            DroneClassPath, DroneArchetypePath, _replicationOptions.EntryLevel.Package,
            new ActorSpawnTransform(at.X, at.Y, at.Z, turn.Pitch, turn.Yaw, turn.Roll));
        session.SetChannelReliableSequence(channel, (session.BaseReliableSequence + 1) & 0x3FF);
        var o = session.Control.ReserveActorPacket();
        IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> fields =
        [
            (5u, w => w.WriteSerializeInt(2, 5)),                                  // RemoteRole = ROLE_AutonomousProxy
            (13u, w => w.WritePackedUInt64(CharacterSystem.PlayerControllerGuid)), // Owner
            (14u, w => w.WriteSerializeInt(3, 5)),                                 // Role = ROLE_Authority
            (15u, w => w.WritePackedUInt64(session.ActivePawnGuid)),               // Instigator = the character
            (PawnPlayerState, w => w.WritePackedUInt64(CharacterSystem.PlayerStateGuid)),
            (PawnController, w => w.WritePackedUInt64(CharacterSystem.PlayerControllerGuid)),
        ];
        byte[] packet = ActorSpawnPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            definition, JitterClock(), o.FrameTime, mustBeMappedGuids: [definition.ArchetypeGuid], initialActorFields: fields);
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, ct);
        session.Drone = (channel, actor);
        await PossessAsync(session, actor, ct);
        if (ActiveChannel(session) is { } character)
            await SendActorFieldsAsync(session, character,
                [(PawnPlayerState, w => w.WritePackedUInt64(0)), (PawnController, w => w.WritePackedUInt64(0))], ct);
        await SendActorFieldsAsync(session, 3,
            [(ControllerPawn, w => w.WritePackedUInt64(actor)), (ControllerSpawnedDrone, w => w.WritePackedUInt64(actor))], ct);
        log($"[{session.Endpoint}] drone opened ch={channel} actor={actor} at {at.X:0} {at.Y:0} {at.Z:0}");
    }

    async Task CloseDroneAsync(WorldSession session, CancellationToken ct)
    {
        if (_udp is null || session.Drone is not { } drone) return;
        session.Drone = null;
        await PossessAsync(session, session.ActivePawnGuid, ct);
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorClosePacket.Create(session.Control.BasisPacket,
            o.Sequence, o.ClientAck, o.ClientHistory, drone.Channel, session.NextReliableSequence(drone.Channel), JitterClock(), o.FrameTime), ct);
        if (ActiveChannel(session) is { } character)
            await SendActorFieldsAsync(session, character,
                [(PawnPlayerState, w => w.WritePackedUInt64(CharacterSystem.PlayerStateGuid)),
                 (PawnController, w => w.WritePackedUInt64(CharacterSystem.PlayerControllerGuid))], ct);
        await SendActorFieldsAsync(session, 3,
            [(ControllerPawn, w => w.WritePackedUInt64(session.ActivePawnGuid)), (ControllerSpawnedDrone, w => w.WritePackedUInt64(0))], ct);
        log($"[{session.Endpoint}] drone closed, back to character actor={session.ActivePawnGuid}");
    }

    static int? ActiveChannel(WorldSession session) =>
        session.FormationPawns.FirstOrDefault(p => p.ActorGuid == session.ActivePawnGuid)?.ChannelIndex;

    async Task PossessAsync(WorldSession session, ulong pawn, CancellationToken ct)
    {
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorRpcPacket.Create(session.Control.BasisPacket,
            o.Sequence, o.ClientAck, o.ClientHistory, channelIndex: 3, reliableSequence: session.NextReliableSequence(3),
            functionIndex: CharacterSystem.ClientRestartFn, functionCount: CharacterSystem.PlayerControllerFunctionCount,
            writeArgs: w => w.WritePackedUInt64(pawn), jitterClockMs: JitterClock(), frameTime: o.FrameTime), ct);
    }
}
