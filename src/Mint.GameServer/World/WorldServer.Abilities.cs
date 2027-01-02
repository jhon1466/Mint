using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>Answers to the abilities that the client uses: confirmation, cooldown and energy (F-194).</summary>
public sealed partial class WorldServer
{
    const uint ServerClockHandle = 21; // AGameStateBase::ReplicatedWorldTimeSecondsDouble
    const uint ControllerClockHandle = 22; // AHTPlayerController::ReplicatedTimeSecondsInHybrid
    const int ClockIntervalMs = 100; // official: about 11 per second on the controller and 7 on the game state
    const int GameStateChannel = 6;
    /// <summary>The offline checks that count packets turn the clock off.</summary>
    internal bool ClockEnabled { get; set; } = true;
    double ServerClock => _uptime.Elapsed.TotalSeconds;
    /// <summary>Clock of effects, cooldowns, stamina and balance: 107 of 107 official start times follow it, none the other (F-222).</summary>
    double FightClock(WorldSession session) => session.Clock.Now(ServerClock);
    long FightMs(WorldSession session) => (long)(FightClock(session) * 1000);

    /// <summary>
    /// Cooldowns start at a moment of the server's clock. The client takes it from two places, and the seconds it draws on the
    /// abilities come from the controller's (F-203): without it they include all the time that Mint has been running.
    /// </summary>
    async Task SendClockAsync(WorldSession session)
    {
        try
        {
            for (int tick = 0; !IsGone(session); tick++)
            {
                if (tick % 300 == 299) SaveEnergy(session);
                if (tick % 50 == 49) SavePlace(session);
                if (tick % 50 == 24) await SendDueChatsAsync(session);
                if (tick % 10 == 5) await CheckDeliveryAsync(session);
                if (tick % 10 == 7) await RestNearTeleportAsync(session);
                // The camera of the furniture stays in the house.
                if (session.CameraLeft) { session.CameraLeft = false; if (session.Spectator is not null) await CloseSpectatorAsync(session, CancellationToken.None); }
                if (tick % (60000 / ClockIntervalMs) == 60000 / ClockIntervalMs / 2) await SellAsync(session);
                bool frozen = Environment.TickCount64 - session.LastInputMs > ClientFrozenMs;
                if (!frozen) await TickGaugesAsync(session);
                if (ClockEnabled && !frozen) await SendTimeAsync(3, ControllerClockHandle, FightClock(session));
                if (ClockEnabled && !frozen && tick % 2 == 0) await SendTimeAsync(GameStateChannel, ServerClockHandle, ServerClock);
                await Task.Delay(ClockIntervalMs);
            }
        }
        catch (Exception ex) { log($"[{session.Endpoint}] clock: {ex.GetType().Name}: {ex.Message}"); }
        finally { SaveEnergy(session); SavePlace(session); }

        async Task SendTimeAsync(int channel, uint handle, double time)
        {
            var o = session.Control.ReserveActorPacket();
            await _udp!.SendAsync(ActorPropertyPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, channel, 0,
                [(handle, w => w.WriteDouble(time))], JitterClock(), o.FrameTime, reliable: false), session.Endpoint);
        }
    }

    /// <summary>Phone chats that come some seconds later, or the next day.</summary>
    async Task SendDueChatsAsync(WorldSession session)
    {
        if (_replicationOptions.GameData is not { } data || _replicationOptions.GetPlayerProfile() is not { } player || !LikeabilitySystem.HasDue(player, DateTimeOffset.Now)) return;
        await ApplyAsync(session, "phone", p => LikeabilitySystem.Due(data, p, DateTimeOffset.Now));
    }

    /// <summary>Keeps the last place where the player stood, to enter there the next time (F-204).</summary>
    void SavePlace(WorldSession session)
    {
        if (_replicationOptions.Database is not { } database || _replicationOptions.PlayerUid is not { } uid || session.TakeGround() is not { } place) return;
        try { database.SaveTransform(uid, place); }
        catch (Exception ex) { log($"[{session.Endpoint}] place not saved: {ex.Message}"); }
    }

    /// <summary>The energy of the ultimates is kept between sessions, like in the official game.</summary>
    void SaveEnergy(WorldSession session)
    {
        if (_replicationOptions.Database is not { } database || _replicationOptions.PlayerUid is not { } uid || InLessons(session) || session.Energy.TakeChanges() is not { } energy) return;
        try
        {
            database.Update(uid, p => p with { Characters = [.. (p.Characters ?? []).Select(c => energy.TryGetValue(c.CharacterId, out float value) ? c with { Energy = value } : c)] });
        }
        catch (Exception ex) { log($"[{session.Endpoint}] energy not saved: {ex.Message}"); }
    }

    /// <summary>Confirms the predictions of a pawn, so that the client drops them.</summary>
    async Task ConfirmKeysAsync(WorldSession session, ulong pawn, IReadOnlyList<ushort> keys)
    {
        if (session.Abilities.FirstOrDefault(a => a.Value.Pawn == pawn) is not { Value: { } state } found) return;
        var confirm = state.Confirm(keys);
        await SendAbilityFieldsAsync(session, found.Key, state, w => AbilitySystem.WriteKeysField(w, confirm));
    }

    int SlotOf(AbilitySystem.State state, IReadOnlyList<string> tags) => _replicationOptions.GameData is { } data
        ? data.Abilities.CooldownSlot(data.AbilityAssets.GetValueOrDefault(state.CharacterId)?.Prefix, tags) : AbilitySystem.SkillInput;

    async Task HandleAbilitiesAsync(WorldSession session, ulong component, IReadOnlyList<AbilitySystem.Call> calls)
    {
        if (!session.Abilities.TryGetValue(component, out var state)) return;
        bool dodgedTwice = false;
        foreach (var call in calls)
            if (StaminaSystem.Cost(call.Packet, call.HeaderStart, call.TotalBits) is > 0 and var cost)
            {
                SpendStamina(session, cost);
                dodgedTwice |= cost == StaminaSystem.DodgeCost && state.Dodged(FightMs(session));
            }

        var fields = new List<Action<BitWriter>>();
        var cooldowns = new List<(int Input, int Id, float Seconds)>();
        var exports = new List<(string Package, string Object)>();
        bool ultimate = false;
        var told = new List<(AbilitySystem.Granted Ability, bool Begins)>();
        void Cool(int input, AbilitySystem.Granted ability, float seconds, string package, string name, IReadOnlyList<string> tags, ushort? key)
        {
            ulong effect = session.PlacedGuid(package + "." + name);
            if (session.MustExport(-1, effect)) exports.Add((package, name));
            var (id, write) = state.Start(input, id => new(id, effect, seconds, tags, state.Pawn, ability.Guid, 1, key, (float)FightClock(session)));
            fields.Add(w => AbilitySystem.WriteEffectsField(w, write));
            cooldowns.Add((input, id, seconds));
        }
        foreach (var call in calls)
        {
            if (AbilitySystem.Activation(call) is not { Key: { } key } used) continue;
            fields.Add(w => AbilitySystem.WriteSucceedField(w, used.Handle, key));
            if (state.Ability(used.Handle) is not { } ability) continue;
            state.Began(ability.Name);
            told.Add((ability, true));
            TellGauges(session, g => g.Began(ability.Name), state.Pawn);
            TellMates(session, g => g.MateBegan(ability.Name), state.Pawn);
            if (ability.Input is >= NetFishingSystem.FirstInput and < NetFishingSystem.FirstInput + 3) _ = ThrowAsync(session, ability.Input - NetFishingSystem.FirstInput);
            if (ability.Name.EndsWith("_PerfectEvade", StringComparison.OrdinalIgnoreCase) && state.End(AbilitySystem.PerfectDodge) is { } dodged)
                fields.Add(w => AbilitySystem.WriteEffectsField(w, dodged));
            if (dodgedTwice)
            {
                dodgedTwice = false;
                Cool(AbilitySystem.DodgePause, ability, AbilitySystem.DodgePauseSeconds, AbilitySystem.DodgePackage, AbilitySystem.DodgeObject, [], null);
            }
            var tags = _replicationOptions.GameData?.Abilities.CooldownTags(ability.Name, ability.Input) ?? [];
            if (tags.Count == 0) continue;
            ultimate |= ability.Input == AbilitySystem.UltraInput;
            float seconds = (_replicationOptions.GameData?.Abilities.Seconds(ability.Name) ?? 0) * state.RestPart;
            log($"[{session.Endpoint}] {ability.Name} used, cooldown {seconds} s, key {key}, energy {session.Energy.Of(state.CharacterId, float.MaxValue):0.#}, stamina {session.Stamina.Current:0}");
            if (ability.Name.Equals(AbilitySystem.SkillUses.Skill, StringComparison.OrdinalIgnoreCase) && !await SpendUseAsync(session, component, state, key)) continue;
            if (seconds > 0 && !FreeSkills)
                Cool(SlotOf(state, tags), ability, seconds, AbilitySystem.CooldownPackage, AbilitySystem.CooldownObject, tags, key);
        }
        foreach (var call in calls)
        {
            if (AbilitySystem.Moment(call) is { } moment) await ReachMomentAsync(session, component, state, moment);
            if (AbilitySystem.Step(call) is not { } step || state.Ability(step.Handle) is not { } doing) continue;
            if (step.Act != TeachSystem.Act.End && AbilitySystem.SkillUses.Costs(step.Section) && doing.Name.Equals(AbilitySystem.SkillUses.Skill, StringComparison.OrdinalIgnoreCase) &&
                await SpendUseAsync(session, component, state, null) && !FreeSkills && _replicationOptions.GameData?.Abilities.Seconds(doing.Name) is > 0 and var rest)
            {
                var tags = _replicationOptions.GameData.Abilities.CooldownTags(doing.Name, doing.Input);
                Cool(SlotOf(state, tags), doing, rest * state.RestPart, AbilitySystem.CooldownPackage, AbilitySystem.CooldownObject, tags, null);
            }
            if (step.Act == TeachSystem.Act.End) told.Add((doing, false));
            TellGauges(session, g => { if (step.Act == TeachSystem.Act.End) g.Ended(doing.Name); else g.Section(doing.Name, step.Section); }, state.Pawn);
            await UsedInLessonAsync(session, step.Act, doing.Name, step.Section);
        }
        ushort[] keys = [.. calls.SelectMany(AbilitySystem.Keys).Distinct()];
        // The new cooldown goes before the keys: they end the one that the client predicted.
        if (keys.Length > 0) { var confirm = state.Confirm(keys); fields.Add(w => AbilitySystem.WriteKeysField(w, confirm)); }
        if (fields.Count == 0) { foreach (var (ability, begins) in told) await RaiseAbilityAsync(session, state, ability, begins); return; }
        await SendAbilityFieldsAsync(session, component, state, w => { foreach (var field in fields) field(w); }, exports);
        if (ultimate)
        {
            await SpendEnergyAsync(session, state.CharacterId);
            if (_replicationOptions.GameData is { } tasks)
                await ApplyAsync(session, "ability", p => DailySystem.Used(tasks, p, "Ability.UltraSkill", DateTimeOffset.UtcNow) is var used && ReferenceEquals(used, p) ? null : new Outcome(used, "daily task: ultimate", []));
        }
        foreach (var (ability, begins) in told) await RaiseAbilityAsync(session, state, ability, begins);
        foreach (var running in cooldowns) _ = EndCooldownAsync(session, component, state, running.Input, running.Id, running.Seconds);
    }

    /// <summary>An attack met the dodge of this pawn: the server grants the perfect dodge and gives the stamina back.</summary>
    async Task PerfectDodgeAsync(WorldSession session, int channel)
    {
        if (session.FormationPawns.FirstOrDefault(p => p.ChannelIndex == channel) is not { } pawn ||
            session.Abilities.FirstOrDefault(a => a.Value.Pawn == pawn.ActorGuid) is not { Value: { } state } found) return;
        const string effectPath = AbilitySystem.PerfectDodgePackage + "." + AbilitySystem.PerfectDodgeObject, attributesPath = AbilitySystem.AttributesPackage + "." + AbilitySystem.AttributesObject;
        ulong effect = session.PlacedGuid(effectPath), attributes = session.PlacedGuid(attributesPath);
        var exports = new List<(string, string)>();
        if (session.MustExport(-1, effect)) exports.Add((AbilitySystem.PerfectDodgePackage, AbilitySystem.PerfectDodgeObject));
        if (session.MustExport(-1, attributes)) exports.Add((AbilitySystem.AttributesPackage, AbilitySystem.AttributesObject));
        var (id, write) = state.StartPerfectDodge(effect, attributes, (float)FightClock(session));
        await SendAbilityFieldsAsync(session, found.Key, state, w => AbilitySystem.WriteEffectsField(w, write), exports);
        session.Stamina.Refund(StaminaSystem.DodgeCost * DodgePart(), FightMs(session));
        TellGauges(session, g => g.Dodged(), state.Pawn);
        await RaiseAsync(session, "PERFECT_EVADE", state.Pawn);
        log($"[{session.Endpoint}] perfect dodge of {state.CharacterId}");
        _ = EndCooldownAsync(session, found.Key, state, AbilitySystem.PerfectDodge, id, AbilitySystem.PerfectDodgeSeconds);
    }

    async Task EndCooldownAsync(WorldSession session, ulong component, AbilitySystem.State state, int input, int id, float seconds)
    {
        try
        {
            // The seconds of the fight, not of the wall: they do not run while the game is stopped.
            for (double end = FightClock(session) + seconds, left; (left = end - FightClock(session)) > 0;)
            {
                if (!IsConnected(session)) return;
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(left, 0.01, 0.5)));
            }
            if (!IsConnected(session) || state.End(input, id) is not { } write) return;
            await SendAbilityFieldsAsync(session, component, state, w => AbilitySystem.WriteEffectsField(w, write));
        }
        catch (Exception ex) { log($"[{session.Endpoint}] cooldown: {ex.GetType().Name}: {ex.Message}"); }
    }

    async Task SendAbilityFieldsAsync(WorldSession session, ulong component, AbilitySystem.State state, Action<BitWriter> write,
        IReadOnlyList<(string Package, string Object)>? exports = null)
    {
        // The pawn leaves its channel when the party changes: nothing to tell it then.
        if (session.FormationPawns.FirstOrDefault(p => p.ActorGuid == state.Pawn) is not { } pawn) return;
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorPropertyPacket.CreateSubobject(
            session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, pawn.ChannelIndex, session.NextReliableSequence(pawn.ChannelIndex),
            component, pawn.ActorGuid, "AbilitySystemComponent", [], JitterClock(), o.FrameTime,
            extraExports: exports is { Count: > 0 } ? [.. exports.Select(e => (session.PlacedGuid(e.Package + "." + e.Object), session.PlacedGuid(e.Package), e.Object, e.Package))] : null,
            fieldStreamOnly: write, mustBeMapped: [.. (exports ?? []).Where(e => LoadsLate(e.Package)).Select(e => session.PlacedGuid(e.Package + "." + e.Object))]), CancellationToken.None);
    }

    /// <summary>What no character brings along: the client may not have loaded the effects of the park and of a place, and drops one that it does not know (E-86).</summary>
    internal static bool LoadsLate(string package) => package.Contains("Puka", StringComparison.OrdinalIgnoreCase) || package.Contains("/Buff/Level/", StringComparison.Ordinal) || package.Contains("/Buff/Share/", StringComparison.Ordinal);

    Task SpendEnergyAsync(WorldSession session, string characterId)
    {
        float max = _replicationOptions.GetCharacterStats(characterId).ChargeMax;
        string? prefix = _replicationOptions.GameData?.AbilityAssets.GetValueOrDefault(characterId)?.Prefix;
        float cost = _lesson is { FreeUltimate: true } ? 0 : _replicationOptions.GameData?.Abilities.EnergyCost($"{prefix}_UltraSkill") ?? max;
        return SendEnergyAsync(session, characterId, session.Energy.Change(characterId, -cost, max));
    }

    /// <summary>
    /// An attack gives its own energy to its author and 60 % of it to the rest of the party, once however many enemies it hits
    /// (F-199, 509 of 514 official increases; the others reached the maximum). The client adds the author's part by itself, but the
    /// official server also tells it the real value from time to time (F-281): Mint does when the ultimate becomes ready.
    /// </summary>
    async Task AddEnergyAsync(WorldSession session, IReadOnlyList<CombatSystem.Hit> hits)
    {
        if (_replicationOptions.GameData is not { } data) return;
        if (hits.FirstOrDefault(h => !h.Heal && h.Target.CharacterId is null && h.Source.CharacterId is not null && data.Abilities.AttackEnergy(h.Attack) > 0) is not { } hit) return;
        float energy = data.Abilities.AttackEnergy(hit.Attack);
        foreach (var pawn in session.FormationPawns)
        {
            float max = _replicationOptions.GetCharacterStats(pawn.CharacterId).ChargeMax, before = session.Energy.Of(pawn.CharacterId, max);
            bool author = pawn.CharacterId.Equals(hit.Source.CharacterId, StringComparison.OrdinalIgnoreCase);
            TellGauges(session, g => g.Charged(author ? energy : energy * data.Abilities.TeamShare), pawn.ActorGuid);
            float now = session.Energy.Change(pawn.CharacterId, (author ? energy : energy * data.Abilities.TeamShare) * EnergyRate(session, pawn), max);
            if (now != before && (!author || pawn.ActorGuid != session.ActivePawnGuid || now >= max)) await SendEnergyAsync(session, pawn.CharacterId, now);
        }
    }

    /// <summary>ChargeGetEfficiency: 1, what the equipment adds and what the effects of the story add (x3.4, x1 and x3 in the official prologue, F-281).</summary>
    float EnergyRate(WorldSession session, FormationPawnEntry pawn) => 1 + (_replicationOptions.GetCharacterStats(pawn.CharacterId).Added?.GetValueOrDefault("ChargeGetEfficiencyBase") ?? 0) +
        (session.Abilities.Values.FirstOrDefault(s => s.Pawn == pawn.ActorGuid)?.EnergyHelp ?? 0);

    /// <summary>
    /// The ring gauge (F-211): each attack fills the one of its author, 34 of 34 official increases. When a character leaves with
    /// it full the client starts by itself the relay attack of the one that enters, and the server empties the gauge.
    /// </summary>
    async Task AddRingAsync(WorldSession session, IReadOnlyList<CombatSystem.Hit> hits)
    {
        if (_replicationOptions.GameData is not { Abilities: { } tables }) return;
        var own = hits.Where(h => !h.Heal && h.Target.CharacterId is null && h.Source.CharacterId is not null).ToList();
        if (session.Relay is { } relay && own.FirstOrDefault(h => h.Source.CharacterId == relay.Entering && tables.IsRelayAttack(h.Attack)) is { } first)
        {
            session.Relay = null;
            if (session.FormationPawns.FirstOrDefault(p => p.CharacterId == relay.Entering) is { } pawn)
            {
                var o = session.Control.ReserveActorPacket();
                await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
                    pawn.ChannelIndex, session.NextReliableSequence(pawn.ChannelIndex), AbilitySystem.ReactionFn, CharacterSystem.PawnFunctionCount,
                    w => AbilitySystem.WriteReaction(w, first.Target, tables.Reaction(relay.Leaving, relay.Entering), relay.Leaving), JitterClock(), o.FrameTime, firstPresenceBit: false), CancellationToken.None);
                TellGauges(session, g => g.Reacted(tables.Reaction(relay.Leaving, relay.Entering)));
                await RaiseAsync(session, "APPLY_REACTION", pawn.ActorGuid);
                await ReactedInLessonAsync(session, tables.Reaction(relay.Leaving, relay.Entering));
            }
        }
        if (own.FirstOrDefault(h => tables.AttackRing(h.Attack) > 0) is not { } hit || tables.Element(hit.Source.CharacterId!) is not (> 0 and var element)) return;
        string id = hit.Source.CharacterId!;
        float before = session.Ring.Of(id, AbilitySystem.RingMax), now = session.Ring.Change(id, tables.AttackRing(hit.Attack), AbilitySystem.RingMax);
        if (now != before) await SendComponentValueAsync(session, id, AbilitySystem.RingHandle + (uint)element - 1, now);
        await FilledInLessonAsync(session, now);
    }

    /// <summary>A character leaves the field: with the gauge full and an element that reacts, it is a relay.</summary>
    async Task RelayAsync(WorldSession session, string leaving, string entering)
    {
        try
        {
            session.Relay = null;
            if (_replicationOptions.GameData is not { Abilities: { } tables } || tables.Reaction(leaving, entering) == 0 ||
                session.Ring.Of(leaving, AbilitySystem.RingMax) < AbilitySystem.RingMax) return;
            session.Relay = (leaving, entering);
            log($"[{session.Endpoint}] relay {leaving} -> {entering}");
            await Task.Delay(380); // the client looks at the gauge when it takes the new character; official: 0.38 s later
            session.Ring.Change(leaving, -AbilitySystem.RingMax, AbilitySystem.RingMax);
            await SendComponentValueAsync(session, leaving, AbilitySystem.RingHandle + (uint)tables.Element(leaving) - 1, 0);
        }
        catch (Exception ex) { log($"[{session.Endpoint}] relay: {ex.GetType().Name}: {ex.Message}"); }
    }

    Task SendEnergyAsync(WorldSession session, string characterId, float energy) => SendComponentValueAsync(session, characterId, AbilitySystem.EnergyHandle, energy);
}
