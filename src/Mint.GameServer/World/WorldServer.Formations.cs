using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>Team changes while the player is in the world: storage, client state and party pawns (F-152).</summary>
public sealed partial class WorldServer
{
    const int PlayerStateChannel = 4;
    const int InventoryFunctionCount = 12;
    /// <summary>Time the client gets to load a new pawn's blueprint before it is referenced.</summary>
    TimeSpan _pawnLoadDelay = TimeSpan.FromSeconds(2);
    /// <summary>ServerRequestActorItems: the client sends it when the character that it controls begins to exist (F-336).</summary>
    const int CharacterLoadedFn = 213;
    /// <summary>The longest wait for <see cref="CharacterLoadedFn"/>: after it the entry goes on without the notice.</summary>
    internal TimeSpan EntryDelay { get; init; } = TimeSpan.FromMilliseconds(6500);

    int JitterClock() => (int)(_uptime.ElapsedMilliseconds & 0x3FF);

    async Task HandleFormationAsync(WorldSession session, int function, BitReader args, int argBits)
    {
        var previous = session.Formations;
        var next = FormationSystem.Apply(previous, function, args, argBits, session.CharacterOf, out string description);
        if (next is null || !_replicationOptions.SaveFormations(next))
        {
            log($"[{session.Endpoint}] formation request rejected ({description})");
            await SendFormationsAsync(session, CancellationToken.None);
            return;
        }
        await ShowFormationsAsync(session, previous, next, description);
    }

    /// <summary>Teams already stored: the client gets them, and its pawns if the active team is another.</summary>
    async Task ShowFormationsAsync(WorldSession session, FormationSystem.State previous, FormationSystem.State next, string description)
    {
        session.Formations = next;
        log($"[{session.Endpoint}] formation saved: {description}; active team {next.Active} [{string.Join(", ", next.Formations[next.Active].Characters)}]");
        await SendFormationsAsync(session, CancellationToken.None);
        if (next.Active != previous.Active)
            await SendFormationIndexAsync(session, previous.Active, CancellationToken.None);
        if (!next.Formations[next.Active].Characters.SequenceEqual(previous.Formations[previous.Active].Characters))
        {
            await SendPartyItemsAsync(session, CancellationToken.None);
            _ = ApplyPartyAsync(session); // waits for the client to load pawns: must not block the receive loop
        }
    }

    /// <summary>Makes the pawns in the world match the active team, whatever changes were requested meanwhile.</summary>
    async Task ApplyPartyAsync(WorldSession session)
    {
        var ct = CancellationToken.None;
        await session.PartyGate.WaitAsync(ct);
        try
        {
            var wanted = session.Party.Select(session.SerialOf).ToList();
            var current = session.FormationPawns;
            if (current.Select(p => p.Serial).SequenceEqual(wanted)) return;

            var added = new List<FormationPawnEntry>();
            foreach (uint serial in wanted.Where(s => current.All(p => p.Serial != s)))
                added.Add(await SpawnPartyPawnAsync(session, serial, ct));
            if (added.Count > 0)
            {
                await Task.Delay(_pawnLoadDelay, ct);
                foreach (var pawn in added)
                {
                    await SendPawnAttributesAsync(session, pawn, ct);
                    await OpenWeaponAsync(session, pawn, ct);
                }
            }

            var all = current.Concat(added).ToList();
            var party = wanted.Select(serial => all.First(p => p.Serial == serial)).ToList();
            var removed = current.Where(p => !wanted.Contains(p.Serial)).ToList();

            foreach (var pawn in added) await SendEquippedAsync(session, pawn, equipped: true, ct);
            await SendEquippedPlayersAsync(session, party, ct);

            // Leave a removed pawn before destroying it; the switch needs both pawns to be known.
            session.FormationPawns = party.Concat(removed).ToList();
            if (removed.Any(p => p.ActorGuid == session.ActivePawnGuid) || (session.Trial is not null && party[0].ActorGuid != session.ActivePawnGuid))
            {
                await CharacterSystem.HandleSwitchCharacterAsync(_udp!, session, party[0].Solt, party[0].Serial,
                    party[0].CharacterId, JitterClock, log, ct, (_, id) => _replicationOptions.SaveActiveCharacter(id));
            }
            session.FormationPawns = party;
            session.EquippedPawnGuids = party.Select(p => p.ActorGuid).ToList();

            foreach (var pawn in removed)
            {
                await SendEquippedAsync(session, pawn, equipped: false, ct);
                await ClosePawnAsync(session, pawn, ct);
            }
            await SendPlayerStateRpcAsync(session, CharacterSystem.ClientCheckAllCharacterChangeFinishFn, null, ct);
            await FitBornEffectsAsync(session);
            await FitStoryEffectsAsync(session);
            log($"[{session.Endpoint}] party in the world: [{string.Join(", ", party.Select(p => p.CharacterId))}] (+{added.Count} -{removed.Count})");
        }
        catch (Exception ex)
        {
            log($"[{session.Endpoint}] party change failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            session.PartyGate.Release();
        }
        await SendHeldTransfersAsync(session, ct);
    }

    async Task<FormationPawnEntry> SpawnPartyPawnAsync(WorldSession session, uint serial, CancellationToken ct)
    {
        var character = session.Roster[(int)serial - 1];
        int channel = session.AllocateChannel();
        var actor = _replicationOptions.CreatePartyActor(character, channel, session.BaseReliableSequence,
            session.AllocateDynamicGuid(), session.AllocateStaticGuid(), session.AllocateStaticGuid());
        session.SetChannelReliableSequence(channel, (session.BaseReliableSequence + 1) & 0x3FF);
        var o = session.Control.ReserveActorPacket();
        var packet = ActorSpawnPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, actor,
            JitterClock(), o.FrameTime, [actor.ArchetypeGuid], BenchPawnFields(actor.ActorGuid, serial, character.CharacterId));
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, ct);
        return new FormationPawnEntry(channel, actor.ActorGuid, character.CharacterId, 1u, serial);
    }

    async Task ClosePawnAsync(WorldSession session, FormationPawnEntry pawn, CancellationToken ct)
    {
        await CloseWeaponAsync(session, pawn, ct);
        var o = session.Control.ReserveActorPacket();
        var packet = ActorClosePacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            pawn.ChannelIndex, session.NextReliableSequence(pawn.ChannelIndex), JitterClock(), o.FrameTime);
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, ct);
    }

    Task SendEquippedAsync(WorldSession session, FormationPawnEntry pawn, bool equipped, CancellationToken ct) =>
        InventorySystem.SendPartyChangeAsync(_udp!, session, CharacterSystem.InventoryComponentGuid, pawn.CharacterId, equipped,
            _replicationOptions.GameData?.CharacterAbilities.GetValueOrDefault(pawn.CharacterId) ?? [],
            _replicationOptions.GetCharacterProgress(pawn.CharacterId), JitterClock, ct);

    /// <summary>AHTPlayerState::EquippedPlayers (1.6.0 handle 78).</summary>
    async Task SendEquippedPlayersAsync(WorldSession session, IReadOnlyList<FormationPawnEntry> party, CancellationToken ct)
    {
        var o = session.Control.ReserveActorPacket();
        var packet = ActorPropertyPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            PlayerStateChannel, session.NextReliableSequence(PlayerStateChannel),
            [(78u, w =>
            {
                w.WriteUInt16((ushort)party.Count);
                for (int i = 0; i < party.Count; i++)
                {
                    w.WritePackedUInt32((uint)(i + 1));
                    w.WritePackedUInt64(party[i].ActorGuid);
                }
                w.WritePackedUInt32(0);
            })], JitterClock(), o.FrameTime);
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, ct);
    }

    /// <summary>
    /// UHTInventoryComponent::Client_SetCharacterFormations (field 5): every team. Full teams do not fit in one packet.
    /// The client has to know the component already (<see cref="SendPartyItemsAsync"/>).
    /// </summary>
    async Task SendFormationsAsync(WorldSession session, CancellationToken ct)
    {
        var block = ActorRpcPacket.Block(5, InventoryFunctionCount, w =>
        {
            w.WriteBit(true);
            WriteFormations(w, session.Formations.Formations, session.SerialOf);
        }, CharacterSystem.InventoryComponentGuid);
        int parts = ActorRpcPacket.Parts(block), sequence = session.NextReliableSequence(PlayerStateChannel, parts);
        for (int part = 0; part < parts; part++)
        {
            var o = session.Control.ReserveActorPacket();
            var packet = ActorRpcPacket.CreatePart(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                PlayerStateChannel, (sequence + part) & 0x3FF, block, part, JitterClock(), o.FrameTime);
            await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, ct);
        }
    }

    /// <summary>The official server always sends this many teams, each with all its places (F-294).</summary>
    const int TeamsShown = 15;

    /// <summary>A team or a place that is missing is one the client cannot use, or draws with its sample text (F-294).</summary>
    internal static void WriteFormations(BitWriter w, IReadOnlyList<Mint.Database.PlayerFormation> formations, Func<string, uint> serialOf)
    {
        int count = Math.Max(TeamsShown, formations.Count);
        w.WriteUInt16((ushort)count);
        for (int i = 0; i < count; i++)
        {
            var formation = i < formations.Count ? formations[i] : null;
            WriteFString(w, formation?.Name ?? "");
            w.WriteInt32(0);                               // UgcId = ""
            w.WriteBit(formation?.Persistent ?? false);    // new in 1.6.0
            w.WriteUInt64(0);                              // PersistentOrder (int64), new in 1.6.0
            var characters = formation?.Characters ?? [];
            w.WriteUInt16(Mint.Database.PlayerDatabase.MaxFormationSize);
            foreach (string id in characters) WriteFormationItem(w, id, serialOf);
            for (int empty = characters.Count; empty < Mint.Database.PlayerDatabase.MaxFormationSize; empty++)
            {
                w.WriteBit(true);          // hardcoded name
                w.WritePackedUInt32(0);    // None
                w.WriteUInt32(0);
                w.WriteUInt32(0);
            }
        }
    }

    /// <summary>Client_SetCharacterItems (field 6) and Client_SyncCharacterItems (PS 189): the active party.</summary>
    /// <param name="exportComponent">First call of the connection to the component: the client learns which one it is.</param>
    async Task SendPartyItemsAsync(WorldSession session, CancellationToken ct, bool exportComponent = false)
    {
        var party = session.Party;
        await SendInventoryRpcAsync(session, 6, w => WriteFormationItems(w, session, party), exportComponent, ct);
        await SendPlayerStateRpcAsync(session, 189, w => WriteFormationItems(w, session, party), ct);
    }

    /// <summary>Client_SetCurrCharacterFormationIndex (field 8).</summary>
    Task SendFormationIndexAsync(WorldSession session, int previous, CancellationToken ct) =>
        SendInventoryRpcAsync(session, 8, w =>
        {
            w.WriteInt32(previous);
            w.WriteBit(true);
            w.WriteInt32(session.Formations.Active);
        }, false, ct);

    async Task SendInventoryRpcAsync(WorldSession session, int function, Action<BitWriter> args, bool exportComponent, CancellationToken ct)
    {
        var o = session.Control.ReserveActorPacket();
        var packet = ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            PlayerStateChannel, session.NextReliableSequence(PlayerStateChannel), function, InventoryFunctionCount, args,
            JitterClock(), o.FrameTime, subobjectGuid: CharacterSystem.InventoryComponentGuid,
            subobjectExport: exportComponent
                ? (CharacterSystem.InventoryComponentGuid, CharacterSystem.PlayerStateGuid, "InventoryComponent") : null);
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, ct);
    }

    async Task SendPlayerStateRpcAsync(WorldSession session, int function, Action<BitWriter>? args, CancellationToken ct)
    {
        var o = session.Control.ReserveActorPacket();
        var packet = ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            PlayerStateChannel, session.NextReliableSequence(PlayerStateChannel), function,
            CharacterSystem.PlayerStateFunctionCount, args, JitterClock(), o.FrameTime);
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, packet, ct);
    }

    static void WriteFormationItems(BitWriter w, WorldSession session, IReadOnlyList<string> characters)
    {
        w.WriteUInt16((ushort)characters.Count);
        foreach (string id in characters) WriteFormationItem(w, id, session.SerialOf);
    }

    static void WriteFormationItem(BitWriter w, string id, Func<string, uint> serialOf)
    {
        WriteFName(w, id);
        w.WriteUInt32(1); // UniqueId.solt
        w.WriteUInt32(serialOf(id));
    }

    static void WriteFString(BitWriter w, string text)
    {
        if (text.Length == 0) { w.WriteInt32(0); return; }
        // UTF-16 form (negative length) so accents and other scripts survive.
        byte[] bytes = System.Text.Encoding.Unicode.GetBytes(text + "\0");
        w.WriteInt32(-bytes.Length / 2);
        w.WriteBytes(bytes);
    }
}
