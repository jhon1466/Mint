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
    const int ChangeToDroneFn = 164, RestoreFromDroneFn = 171, ChangeToSpectatorFn = 165, ChangeSpectatorTransformFn = 163;
    // RepLayout handles. SpawnedDrone is 30 on the controller: the official bunch carries the drone there.
    const uint PawnPlayerState = 19, PawnController = 20, ControllerPawn = 18, ControllerSpawnedDrone = 30, ControllerSpectator = 28;
    const string DronePackage = "/Game/Blueprints/Drone/HTDrone_BP";
    const string SpectatorPackage = "/Game/Blueprints/Share/Character/Player/BP_SpectatorPawn"; // HTGameData.SpectatorPawnClass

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
        session.Drone = await OpenCameraAsync(session, DronePackage, ControllerSpawnedDrone, at, turn, ct);
        log($"[{session.Endpoint}] drone opened ch={session.Drone?.Channel} actor={session.Drone?.ActorGuid} at {at.X:0} {at.Y:0} {at.Z:0}");
    }

    async Task CloseDroneAsync(WorldSession session, CancellationToken ct)
    {
        if (_udp is null || session.Drone is not { } drone) return;
        session.Drone = null;
        await CloseCameraAsync(session, drone.Channel, ControllerSpawnedDrone, ct);
        log($"[{session.Endpoint}] drone closed, back to character actor={session.ActivePawnGuid}");
    }

    /// <summary>
    /// The decoration screen of a house. One request for both ways: the client sends it with its character marked as decorating
    /// when it has no CurrentSpectatorPawn, and as back when it has one (HTGame.exe 0x9F96020). Without the answer the character
    /// stays marked and can neither touch the furniture nor walk (E-138). Same steps as the drone.
    /// </summary>
    async Task ToggleSpectatorAsync(WorldSession session, (double X, double Y, double Z) at, (double Pitch, double Yaw, double Roll) turn, CancellationToken ct)
    {
        if (_udp is null) return;
        if (session.Spectator is not null) { await CloseSpectatorAsync(session, ct); return; }
        if (session.Drone is not null) await CloseDroneAsync(session, ct);
        session.Spectator = await OpenCameraAsync(session, SpectatorPackage, ControllerSpectator, at, turn, ct);
        log($"[{session.Endpoint}] decoration camera opened ch={session.Spectator?.Channel} at {at.X:0} {at.Y:0} {at.Z:0}");
    }

    async Task CloseSpectatorAsync(WorldSession session, CancellationToken ct)
    {
        if (_udp is null || session.Spectator is not { } camera) return;
        session.Spectator = null;
        await CloseCameraAsync(session, camera.Channel, ControllerSpectator, ct);
        log($"[{session.Endpoint}] decoration camera closed, back to character actor={session.ActivePawnGuid}");
    }

    /// <summary>A pawn that is only a camera: it appears where the client asks and the player takes it instead of the character.</summary>
    /// <param name="field">Property of the controller that names it.</param>
    async Task<(int Channel, ulong ActorGuid)> OpenCameraAsync(WorldSession session, string package, uint field,
        (double X, double Y, double Z) at, (double Pitch, double Yaw, double Roll) turn, CancellationToken ct)
    {
        string name = package[(package.LastIndexOf('/') + 1)..], classPath = $"{package}.{name}_C", archetype = $"{package}.Default__{name}_C";
        int channel = session.AllocateChannel();
        ulong actor = session.AllocateDynamicGuid();
        // Where the client asks, about 2 m above the character. Inside the character it pushes the whole party
        // away: they enter Falling, and the selfie screen closes itself (E-57).
        var definition = new ActorSpawnDefinition(channel, session.BaseReliableSequence, actor,
            session.PlacedGuid(package), session.PlacedGuid(archetype), 105,
            classPath, archetype, _replicationOptions.EntryLevel.Package,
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
        await PossessAsync(session, actor, ct);
        if (ActiveChannel(session) is { } character)
            await SendActorFieldsAsync(session, character,
                [(PawnPlayerState, w => w.WritePackedUInt64(0)), (PawnController, w => w.WritePackedUInt64(0))], ct);
        await SendActorFieldsAsync(session, 3,
            [(ControllerPawn, w => w.WritePackedUInt64(actor)), (field, w => w.WritePackedUInt64(actor))], ct);
        return (channel, actor);
    }

    async Task CloseCameraAsync(WorldSession session, int channel, uint field, CancellationToken ct)
    {
        await PossessAsync(session, session.ActivePawnGuid, ct);
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorClosePacket.Create(session.Control.BasisPacket,
            o.Sequence, o.ClientAck, o.ClientHistory, channel, session.NextReliableSequence(channel), JitterClock(), o.FrameTime), ct);
        if (ActiveChannel(session) is { } character)
            await SendActorFieldsAsync(session, character,
                [(PawnPlayerState, w => w.WritePackedUInt64(CharacterSystem.PlayerStateGuid)),
                 (PawnController, w => w.WritePackedUInt64(CharacterSystem.PlayerControllerGuid))], ct);
        await SendActorFieldsAsync(session, 3,
            [(ControllerPawn, w => w.WritePackedUInt64(session.ActivePawnGuid)), (field, w => w.WritePackedUInt64(0))], ct);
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
