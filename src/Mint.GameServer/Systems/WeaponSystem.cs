using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// The weapon in the hand of a character is an actor of the server, attached to the pawn (F-224): without it nobody has a sword.
/// </summary>
internal static class WeaponSystem
{
    public const int CheckEquipFn = 80, TimeDilationFn = 53;
    public const uint CurrentWeaponHandle = 56, HoldStateHandle = 57, TimeDilationHandle = 17;
    public const string Folder = "/Game/Blueprints/Weapon/Player/";
    internal sealed record Weapon(int Channel, ulong ActorGuid);

    /// <summary>Fields of the opening, equal bit by bit to the official ones.</summary>
    public static IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> Fields(ulong pawn, ulong mesh, bool hidden) =>
    [
        .. hidden ? [(2u, w => w.WriteBit(true))] : Array.Empty<(uint, Action<BitWriter>)>(),
        (5u, w => w.WriteSerializeInt(1, 5)),        // RemoteRole = ROLE_SimulatedProxy
        (6u, w => w.WritePackedUInt64(pawn)),        // AttachParent
        (8u, w => { w.WriteBits(72, 7); for (int i = 0; i < 3; i++) w.WriteBits(100, 8); }), // RelativeScale3D = 1, in hundredths
        (11u, w => w.WritePackedUInt64(mesh)),       // AttachComponent
        (13u, w => w.WritePackedUInt64(pawn)),       // Owner
        (14u, w => w.WriteSerializeInt(3, 5)),       // Role = ROLE_Authority
        (18u, w => w.WritePackedUInt64(pawn)),       // OwnerCharacter
    ];

    /// <summary>ServerCheckEquipWeapon: in the hand (2) or put away (0).</summary>
    public static uint HoldState(bool equip) => equip ? 2u : 0u;
}
