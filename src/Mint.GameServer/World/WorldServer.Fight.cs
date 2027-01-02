using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>What a fight needs besides the hits: weapons (F-224) and the balance of the enemies (F-223).</summary>
public sealed partial class WorldServer
{
    /// <summary>What the park has put on a character: it goes away with the game (F-315).</summary>
    async Task FitParkAsync(WorldSession session)
    {
        await session.ParkGate.WaitAsync();
        try
        {
            var game = session.Pukaland is { Over: false } playing ? playing : null;
            var (lent, wore, armed) = session.ParkLent;
            if (lent != 0 && (game is null || !ReferenceEquals(game.Token, session.ParkToken)))
            {
                await ChangeParkEffectsAsync(session, lent, wore, give: false);
                if (armed && session.FormationPawns.FirstOrDefault(p => p.ActorGuid == lent) is { } back)
                {
                    await CloseWeaponAsync(session, back, CancellationToken.None);
                    await OpenWeaponAsync(session, back, CancellationToken.None);
                }
                session.ParkLent = (0, [], false);
                (lent, wore, armed) = session.ParkLent;
            }
            if (game is null) return;
            if (lent == 0)
            {
                if (session.FormationPawns.FirstOrDefault(p => p.ActorGuid == session.ActivePawnGuid) is not { } pawn) return;
                lent = pawn.ActorGuid;
                session.ParkToken = game.Token;
                wore = PukalandSystem.EffectsOf(game.Info);
                session.ParkLent = (lent, wore, false);
                await ChangeParkEffectsAsync(session, lent, wore, give: true);
            }
            if (!game.Armed && armed && PukalandSystem.ToolOf(game.Info) is { } used && session.FormationPawns.FirstOrDefault(p => p.ActorGuid == lent) is { } free)
            {
                // The drop tower takes the weapon back before the end.
                session.ParkLent = (lent, [.. wore.Where(e => e != used.Effect)], false);
                await ChangeParkEffectsAsync(session, lent, [used.Effect], give: false);
                await CloseWeaponAsync(session, free, CancellationToken.None);
                await OpenWeaponAsync(session, free, CancellationToken.None);
            }
            if (game.Armed && !armed && PukalandSystem.ToolOf(game.Info) is { } tool && session.FormationPawns.FirstOrDefault(p => p.ActorGuid == lent) is { } hand)
            {
                session.ParkLent = (lent, [.. wore, tool.Effect], true);
                await CloseWeaponAsync(session, hand, CancellationToken.None);
                await OpenWeaponAsync(session, hand, CancellationToken.None, tool.Weapon);
                await SendActorFieldsAsync(session, hand.ChannelIndex, [(WeaponSystem.HoldStateHandle, w => w.WriteBits(WeaponSystem.HoldState(true), 3))], CancellationToken.None);
                await ChangeParkEffectsAsync(session, lent, [tool.Effect], give: true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { log($"[{session.Endpoint}] park: {ex.Message}"); }
        finally { session.ParkGate.Release(); }
    }

    /// <summary>
    /// The water gun and the spray of a house: with their effect the server changes the weapon and the pose, and gives both back
    /// without it. Without this the hand is empty and keeps the usual pose (F-372).
    /// </summary>
    async Task FitRoomToolAsync(WorldSession session)
    {
        await session.ParkGate.WaitAsync();
        try
        {
            var holder = session.Abilities.Values.SelectMany(a => HomeSystem.Tools.Where(t => a.BuffOf(t) is not null).Select(t => ((ulong Pawn, string Effect)?)(a.Pawn, t))).FirstOrDefault();
            if (holder == session.RoomTool) return;
            if (session.RoomTool is { } old)
            {
                session.RoomTool = null;
                await HoldAsync(old.Pawn, null, WeaponSystem.HoldState(false), 0);
            }
            if (holder is { } now && HomeSystem.ToolOf(now.Effect) is { } tool)
            {
                session.RoomTool = now;
                await HoldAsync(now.Pawn, tool.Weapon, WeaponSystem.HoldState(true), tool.Mode);
                log($"[{session.Endpoint}] holds {tool.Weapon[(tool.Weapon.LastIndexOf('/') + 1)..]}");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { log($"[{session.Endpoint}] room tool: {ex.Message}"); }
        finally { session.ParkGate.Release(); }

        async Task HoldAsync(ulong who, string? weapon, uint hold, uint mode)
        {
            if (session.FormationPawns.FirstOrDefault(p => p.ActorGuid == who) is not { } pawn) return;
            await CloseWeaponAsync(session, pawn, CancellationToken.None);
            await OpenWeaponAsync(session, pawn, CancellationToken.None, weapon);
            await SendActorFieldsAsync(session, pawn.ChannelIndex,
                [(WeaponSystem.HoldStateHandle, w => w.WriteBits(hold, 3)), (HomeSystem.HomeGameModeHandle, w => w.WriteBits(mode, 2))], CancellationToken.None);
        }
    }

    /// <summary>An action with a guest is over: nobody keeps its tool, even if the client does not ask to lose the effect.</summary>
    async Task EndRoomPairAsync(WorldSession session, ulong pawn)
    {
        if (session.Abilities.FirstOrDefault(a => a.Value.Pawn == pawn) is not { Value: { } state } || !HomeSystem.Tools.Any(t => state.BuffOf(t) is not null)) return;
        await ChangeParkEffectsAsync(session, pawn, HomeSystem.Tools, give: false);
        await FitRoomToolAsync(session);
    }

    async Task ChangeParkEffectsAsync(WorldSession session, ulong pawn, IReadOnlyList<string> names, bool give)
    {
        if (names.Count == 0 || session.Abilities.FirstOrDefault(a => a.Value.Pawn == pawn) is not { Value: { } state } found) return;
        await state.Gate.WaitAsync();
        try
        {
            foreach (string name in names)
                if (!give) await RemoveEffectAsync(session, found.Key, state, name, -1, timeOut: false, 0);
                else if (_replicationOptions.GameData?.Kits.Of(name) is { } kit && state.BuffOf(name) is null) await GiveEffectAsync(session, found.Key, state, kit, 1, chained: false, 0);
        }
        finally { state.Gate.Release(); }
    }

    /// <param name="lent">Package of a weapon that is not the one of the character.</param>
    async Task OpenWeaponAsync(WorldSession session, FormationPawnEntry pawn, CancellationToken ct, string? lent = null)
    {
        if (session.Weapons.ContainsKey(pawn.ActorGuid) || (lent ?? _replicationOptions.GameData?.Weapons.GetValueOrDefault(pawn.CharacterId)) is not { } own) return;
        string package = lent ?? WeaponSystem.Folder + own, name = package[(package.LastIndexOf('/') + 1)..];
        int channel = session.AllocateChannel();
        ulong actor = session.AllocateDynamicGuid(), mesh = session.AllocateDynamicGuid();
        var place = session.Position is { } at ? new ActorSpawnTransform(at.X, at.Y, at.Z, 0, 0, 0) : _replicationOptions.PawnPlace;
        var definition = new ActorSpawnDefinition(channel, session.BaseReliableSequence, actor, session.PlacedGuid(package), session.PlacedGuid($"{package}.Default__{name}_C"), 105,
            $"{package}.{name}_C", $"{package}.Default__{name}_C", _replicationOptions.EntryLevel.Package, place);
        session.SetChannelReliableSequence(channel, (session.BaseReliableSequence + 1) & 0x3FF);
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorSpawnPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, definition,
            JitterClock(), o.FrameTime, [definition.ArchetypeGuid], WeaponSystem.Fields(pawn.ActorGuid, mesh, pawn.ActorGuid != session.ActivePawnGuid),
            extraExports: [(mesh, pawn.ActorGuid, "CharacterMesh0", "")]), ct);
        session.Weapons[pawn.ActorGuid] = new WeaponSystem.Weapon(channel, actor);
        await SendActorFieldsAsync(session, pawn.ChannelIndex, [(WeaponSystem.CurrentWeaponHandle, w => w.WritePackedUInt64(actor))], ct);
    }

    async Task CloseWeaponAsync(WorldSession session, FormationPawnEntry pawn, CancellationToken ct)
    {
        if (!session.Weapons.TryRemove(pawn.ActorGuid, out var weapon)) return;
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorClosePacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            weapon.Channel, session.NextReliableSequence(weapon.Channel), JitterClock(), o.FrameTime), ct);
    }

    async Task<bool> HandleWeaponAsync(WorldSession session, int channel, int function, RpcReader args)
    {
        if (session.FormationPawns.FirstOrDefault(p => p.ChannelIndex == channel) is not { } pawn || !session.Weapons.TryGetValue(pawn.ActorGuid, out var weapon)) return true;
        if (function == WeaponSystem.CheckEquipFn)
        {
            uint state = WeaponSystem.HoldState(args.Raw.ReadBit());
            await SendActorFieldsAsync(session, channel, [(WeaponSystem.HoldStateHandle, w => w.WriteBits(state, 3))], CancellationToken.None);
        }
        else if (args.Left >= 33 && args.Raw.ReadBit() && BitConverter.UInt32BitsToSingle(args.Raw.ReadUInt32()) is >= 0 and <= 100 and var speed)
            await SendActorFieldsAsync(session, weapon.Channel, [(WeaponSystem.TimeDilationHandle, w => w.WriteUInt32(BitConverter.SingleToUInt32Bits(speed)))], CancellationToken.None);
        return true;
    }

    async Task SendActorFieldsAsync(WorldSession session, int channel, IReadOnlyList<(uint Handle, Action<BitWriter> WritePayload)> fields, CancellationToken ct)
    {
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorPropertyPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            channel, session.NextReliableSequence(channel), fields, JitterClock(), o.FrameTime), ct);
    }

    string[] QuestsInProgress() => [.. _replicationOptions.GetPlayerProfile()?.Quests?.Select(q => q.QuestId) ?? []];

    /// <summary>The client asks for the data of the enemies that enter the fight.</summary>
    async Task MeetEnemiesAsync(WorldSession session, IReadOnlyList<CombatSystem.NetCharacter> enemies)
    {
        if (_replicationOptions.GameData?.Balance is not { } tables) return;
        // Only the boss of a quest is known before the first hit; the rest are met then, as in most official fights.
        if (tables.Boss(QuestsInProgress()) is not { } boss) return;
        foreach (var enemy in enemies.Where(e => !e.Summoned && !session.Balance.Knows(e)))
            if (session.Balance.Meet(enemy, boss) is { } met)
            {
                log($"[{session.Endpoint}] boss {boss.Name}: balance {boss.Max}");
                await SendBalanceAsync(session, met);
            }
    }

    async Task UnbalanceAsync(WorldSession session, IReadOnlyList<CombatSystem.Hit> hits, IReadOnlyList<CombatSystem.Result> results)
    {
        await TakeOffCostumesAsync(session);
        if (_replicationOptions.GameData?.Balance is not { } tables) return;
        string[]? quests = null;
        foreach (var hit in hits.Where(h => !h.Heal && h.Target.CharacterId is null && h.Source.CharacterId is not null))
        {
            if (results.Any(r => r.DeadState == 2 && r.Target.Key == hit.Target.Key)) { session.Balance.Forget(hit.Target); continue; }
            var met = session.Balance.Meet(hit.Target, tables.Find(hit.Max, quests ??= QuestsInProgress()));
            var (change, broke) = session.Balance.Hit(hit.Target, tables.AttackValue(hit.Attack) * (_lesson is { BreaksBalance: true } ? WeakBalance : 1), FightClock(session));
            if (met is not null) await SendBalanceAsync(session, met with { Current = change?.Current ?? met.Current, Broken = change?.Broken });
            else if (change is not null) await SendBalanceAsync(session, change);
            if (!broke) continue;
            log($"[{session.Endpoint}] {change!.Foe.Data.Name} lost its balance");
            TellGauges(session, g => g.Unbalanced(hit.Target.Key));
            _ = RecoverBalanceAsync(session, change.Foe);
            await BrokeInLessonAsync(session);
        }
    }

    async Task RecoverBalanceAsync(WorldSession session, BalanceSystem.Foe foe)
    {
        try
        {
            for (float sent = -1; IsConnected(session);)
            {
                await Task.Delay(100);
                if (session.Balance.Recover(foe, FightClock(session)) is not { } change) return;
                if (change.Current != sent || change.Broken is not null) await SendBalanceAsync(session, change);
                sent = change.Current;
                if (change.Broken == false) return;
            }
        }
        catch (Exception ex) { log($"[{session.Endpoint}] balance: {ex.GetType().Name}: {ex.Message}"); }
    }

    Task SendBalanceAsync(WorldSession session, BalanceSystem.Change change) =>
        SendOutgoingAsync(session, [new StateRpc(AppearanceSystem.PropertiesFn, w => BalanceSystem.Write(w.Raw, change))], CancellationToken.None);
}
