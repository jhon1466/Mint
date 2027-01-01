using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>The box that a boss of the world leaves (F-362). The server of the game creates it when the boss falls (0xA063F50).</summary>
public sealed partial class WorldServer
{
    /// <summary>Fields of AHTMonsterDropBoxActor after the sixteen of AActor and the two of its parents.</summary>
    const uint BoxBossHandle = 19, BoxTakenHandle = 20;
    /// <summary>Time for the box to play how it opens before it goes. The value is Mint's.</summary>
    const int BoxOpeningMs = 5000;

    internal sealed class OpenBox(BossBox info, int channel, ulong actor)
    {
        public BossBox Info { get; } = info;
        public int Channel { get; } = channel;
        public ulong Actor { get; } = actor;
        public int Taken;
    }

    async Task LeaveBoxAsync(WorldSession session, BossBox box)
    {
        if (session.BossBoxes.TryRemove(box.Id, out var old)) await CloseBoxAsync(session, old);
        string package = box.Body[..box.Body.LastIndexOf('.')], name = box.Body[(box.Body.LastIndexOf('.') + 1)..];
        int channel = session.AllocateChannel();
        ulong actor = session.AllocateDynamicGuid();
        var at = WorldReplicationOptions.ParseTransform(box.At.Transform);
        var definition = new ActorSpawnDefinition(channel, session.BaseReliableSequence, actor, session.PlacedGuid(package), session.PlacedGuid($"{package}.Default__{name}"), 105,
            box.Body, $"{package}.Default__{name}", _replicationOptions.EntryLevel.Package, at);
        session.SetChannelReliableSequence(channel, (session.BaseReliableSequence + 1) & 0x3FF);
        var o = session.Control.ReserveActorPacket();
        IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> fields =
        [
            (5u, w => w.WriteSerializeInt(1, 5)),  // RemoteRole = ROLE_SimulatedProxy
            (14u, w => w.WriteSerializeInt(3, 5)), // Role = ROLE_Authority
            (BoxBossHandle, w => WriteFName(w, box.Id)),
        ];
        var open = new OpenBox(box, channel, actor);
        session.BossBoxes[box.Id] = open;
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorSpawnPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, definition,
            JitterClock(), o.FrameTime, mustBeMappedGuids: [definition.ArchetypeGuid], initialActorFields: fields), CancellationToken.None);
        log($"[{session.Endpoint}] box of {box.Id} ch={channel}, {box.Seconds} s");
        _ = CloseLaterAsync(session, open, box.Seconds * 1000);
    }

    /// <summary>"Yes" in the window of a box. False: the message is not about one.</summary>
    async Task<bool> ClaimBoxAsync(WorldSession session, GameDataManager data, RpcReader args)
    {
        int start = args.Raw.Position;
        // This message has no parameters; those that have some belong to other systems.
        if (args.Left < 17 || !args.Raw.ReadBit() || args.Raw.ReadUInt16() != 0 || args.Raw.ReadInt32() != 0 || args.Raw.ReadInt32() != WorldBossSystem.ClaimType)
        {
            args.Raw.Position = start;
            return false;
        }
        args.Actor();
        if (session.BossBoxes.Values.FirstOrDefault(b => b.Actor == args.Target?.Guid) is not { } box || Interlocked.Exchange(ref box.Taken, 1) != 0)
        {
            log($"[{session.Endpoint}] box #{args.Target?.Guid} is not there");
            return true;
        }
        bool paid = false;
        await ApplyAsync(session, "boss box", player =>
        {
            var outcome = WorldBossSystem.Claim(data, player, box.Info, DateTimeOffset.UtcNow, Random.Shared);
            paid = outcome.Player is not null && !ReferenceEquals(outcome.Player, player);
            return outcome;
        });
        if (!paid) { Volatile.Write(ref box.Taken, 0); return true; }
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorPropertyPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            box.Channel, session.NextReliableSequence(box.Channel), [(BoxTakenHandle, w => w.WriteBit(true))], JitterClock(), o.FrameTime), CancellationToken.None);
        _ = CloseLaterAsync(session, box, BoxOpeningMs);
        return true;
    }

    async Task CloseLaterAsync(WorldSession session, OpenBox box, int ms)
    {
        try
        {
            await Task.Delay(ms);
            if (IsConnected(session) && session.BossBoxes.TryRemove(new KeyValuePair<string, OpenBox>(box.Info.Id, box))) await CloseBoxAsync(session, box);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException) { log($"[{session.Endpoint}] box of {box.Info.Id}: {ex.Message}"); }
    }

    async Task CloseBoxAsync(WorldSession session, OpenBox box)
    {
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorClosePacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            box.Channel, session.NextReliableSequence(box.Channel), JitterClock(), o.FrameTime), CancellationToken.None);
        log($"[{session.Endpoint}] box of {box.Info.Id} gone");
    }
}
