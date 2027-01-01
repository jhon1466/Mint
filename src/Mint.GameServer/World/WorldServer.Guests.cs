using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>
/// The characters that live in a house of the player (F-355). The server of the game creates them (0xA10B640): the body of the
/// character in its home clothes, at one of the points of the house; the client talks with them by itself.
/// </summary>
public sealed partial class WorldServer
{
    /// <summary>Gap that the game leaves between a body and the floor.</summary>
    const double GuestGap = 2;

    /// <summary>Opens who is missing in the house and closes who left. They stay while the player does not go into another house.</summary>
    async Task ReceiveGuestsAsync(WorldSession session, PlayerProfile player)
    {
        if (_replicationOptions.GameData is not { } data || (session.Room.Length == 0 && session.Guests.Count == 0)) return;
        await session.GuestGate.WaitAsync();
        try
        {
            string room = session.Room.Length > 0 ? session.Room : session.Guests.Values.Select(g => g.Room).First();
            var living = HomeSystem.Of(player).Guests.Where(g => g.Room.Equals(room, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var (who, guest) in session.Guests.ToList())
                if (living.All(g => !g.Character.Equals(who, StringComparison.OrdinalIgnoreCase) || g.Index != guest.Index)) await CloseGuestAsync(session, who, guest.Channel);
            bool entering = session.GuestRoom != room;
            session.GuestRoom = room;
            foreach (var guest in living.Where(g => !session.Guests.ContainsKey(g.Character)))
                if (HomeSystem.Spot(data, guest, arriving: !entering) is { } at) await OpenGuestAsync(session, data.Homes.Guests[guest.Character], guest, at);
                else log($"[{session.Endpoint}] guest {guest.Character}: no place in {room}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { log($"[{session.Endpoint}] guests: {ex.Message}"); }
        finally { session.GuestGate.Release(); }
    }

    async Task OpenGuestAsync(WorldSession session, GuestInfo info, PlayerGuest guest, Place at)
    {
        string package = info.Body[..info.Body.LastIndexOf('.')], name = info.Body[(info.Body.LastIndexOf('.') + 1)..];
        int channel = session.AllocateChannel();
        ulong actor = session.AllocateDynamicGuid();
        double yaw = Math.Atan2(2 * (at.Qw * at.Qz + at.Qx * at.Qy), 1 - 2 * (at.Qy * at.Qy + at.Qz * at.Qz)) * 180 / Math.PI;
        var definition = new ActorSpawnDefinition(channel, session.BaseReliableSequence, actor, session.PlacedGuid(package), session.PlacedGuid($"{package}.Default__{name}"), 105,
            info.Body, $"{package}.Default__{name}", _replicationOptions.EntryLevel.Package, new ActorSpawnTransform(at.X, at.Y, at.Z + HomeSystem.HalfHeight(name) + GuestGap, 0, yaw, 0));
        session.SetChannelReliableSequence(channel, (session.BaseReliableSequence + 1) & 0x3FF);
        var o = session.Control.ReserveActorPacket();
        IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> fields =
        [
            (5u, w => w.WriteSerializeInt(1, 5)),  // RemoteRole = ROLE_SimulatedProxy
            (14u, w => w.WriteSerializeInt(3, 5)), // Role = ROLE_Authority
        ];
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorSpawnPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, definition,
            JitterClock(), o.FrameTime, mustBeMappedGuids: [definition.ArchetypeGuid], initialActorFields: fields), CancellationToken.None);
        session.Guests[guest.Character] = (guest.Room, guest.Index, channel);
        log($"[{session.Endpoint}] guest {guest.Character} in {guest.Room} ch={channel} at {at.X:0} {at.Y:0} {at.Z:0}");
    }

    async Task CloseGuestAsync(WorldSession session, string who, int channel)
    {
        session.Guests.Remove(who);
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorClosePacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            channel, session.NextReliableSequence(channel), JitterClock(), o.FrameTime), CancellationToken.None);
        log($"[{session.Endpoint}] guest {who} gone");
    }
}
