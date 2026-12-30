using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>Lessons to try a character (F-263): what the player does goes to <see cref="TeachSystem"/>, and what it orders, to the characters.</summary>
public sealed partial class WorldServer
{
    const int LessonTickMs = 100;
    /// <summary>What the lesson does to an enemy that has to lose its balance (buff_Trial_UnbalDmgUp999_BP).</summary>
    const float WeakBalance = 999;

    /// <summary>Lesson where the player is. It stays here because it is in another map, with another connection.</summary>
    TeachSystem.Run? _lesson;
    bool FreeSkills => _lesson is { FreeSkills: true };
    static bool InLessons(WorldSession session) => session.Map.Equals(TeachTables.Map, StringComparison.OrdinalIgnoreCase);

    Outcome? RunLesson(WorldSession session, GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        var (was, attempt) = (_lesson, _lesson?.Number);
        if (TeachSystem.Handle(data, player, channel, function, args, was, (long)session.RoleId, ServerClock, Environment.TickCount64, DateTimeOffset.UtcNow, Random.Shared) is not { } step) return null;
        _lesson = step.Run;
        if (step.Run is not null && step.Run.Number != attempt) TellGauges(session, g => g.Reset());
        if (step.Run is { Arrived: false, Goal: null } run && InLessons(session) && (!ReferenceEquals(was, run) || run.Number != attempt)) _ = StandInLessonAsync(session, data, run, session.Arrivals);
        return step.Outcome;
    }

    /// <summary>The lesson begins when the client says so, or three seconds after the player stands inside.</summary>
    async Task StandInLessonAsync(WorldSession session, GameDataManager data, TeachSystem.Run run, int? arrivals)
    {
        try
        {
            int attempt = run.Number;
            for (int i = 0; i < 75 && session.Arrivals == arrivals; i++) await Task.Delay(200);
            if (!ReferenceEquals(_lesson, run) || run.Number != attempt) return;
            run.Arrived = true;
            if (!ReferenceEquals(session.Watched, run)) _ = WatchLessonAsync(session, data, run);
            await Task.Delay(3000);
            if (IsConnected(session) && ReferenceEquals(_lesson, run) && run.Number == attempt)
                await ApplyAsync(session, "lesson", player => TeachSystem.Open(data, player, run, (long)session.RoleId, ServerClock));
        }
        catch (Exception ex) { log($"[{session.Endpoint}] lesson: {ex.GetType().Name}: {ex.Message}"); }
    }

    async Task WatchLessonAsync(WorldSession session, GameDataManager data, TeachSystem.Run run)
    {
        session.Watched = run;
        while (IsConnected(session) && ReferenceEquals(_lesson, run))
        {
            try { await StepLessonAsync(session, data, run); }
            catch (Exception ex) { log($"[{session.Endpoint}] lesson: {ex.GetType().Name}: {ex.Message}"); }
            await Task.Delay(LessonTickMs);
        }
    }

    internal async Task StepLessonAsync(WorldSession session, GameDataManager data, TeachSystem.Run run)
    {
        if (TeachSystem.Due(run, ServerClock))
            await ApplyAsync(session, "lesson", player => TeachSystem.Tick(data, player, run, (long)session.RoleId, ServerClock, Environment.TickCount64, DateTimeOffset.UtcNow, Random.Shared));
        if (!TeamIsReady(session, data)) return; // the characters of the stage are still coming
        while (run.Orders.TryDequeue(out var order)) await ObeyAsync(session, data, run, order);
        foreach (var (component, state) in session.Abilities.Where(a => session.FormationPawns.Any(p => p.ActorGuid == a.Value.Pawn)).ToList())
            await FitLessonEffectsAsync(session, data, run, component, state);
        if (run.KeepsEnergy) foreach (var pawn in session.FormationPawns) await FillAsync(session, pawn.CharacterId, 100);
        if (run.KeepsRing) foreach (var pawn in session.FormationPawns) await SetRingAsync(session, pawn.CharacterId, 100);
    }

    bool TeamIsReady(WorldSession session, GameDataManager data) =>
        _replicationOptions.GetPlayerProfile() is { } player && QuestSystem.Trial(data, player)?.TrialId == session.Trial?.TrialId &&
        session.FormationPawns.Select(p => p.CharacterId).SequenceEqual(session.Party) && session.FormationPawns.All(p => session.Abilities.Any(a => a.Value.Pawn == p.ActorGuid));

    /// <summary>Gives a character the effects of the stage that it does not have yet, and takes away those of the previous ones.</summary>
    async Task FitLessonEffectsAsync(WorldSession session, GameDataManager data, TeachSystem.Run run, ulong component, AbilitySystem.State state)
    {
        var wanted = run.Buffs.Where(b => !(b.Value == TeachSystem.NotElyms && state.CharacterId == TeachSystem.Elyms)).Select(b => b.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (state.Lesson.SetEquals(wanted)) return;
        await state.Gate.WaitAsync();
        try
        {
            foreach (string gone in state.Lesson.Except(wanted, StringComparer.OrdinalIgnoreCase).ToList())
            {
                state.Lesson.Remove(gone);
                await RemoveEffectAsync(session, component, state, TeachSystem.Short(gone), -1, timeOut: false, 0);
            }
            foreach (string package in wanted.Except(state.Lesson, StringComparer.OrdinalIgnoreCase).ToList())
            {
                state.Lesson.Add(package);
                if (data.Kits.Of(TeachSystem.Short(package)) is { } kit) await GiveEffectAsync(session, component, state, kit, 1, chained: true, 0); // the others are only the server's
                if (TeachSystem.Short(package) == TeachSystem.ClearCooldowns) await ClearCooldownsAsync(session, component, state);
            }
        }
        finally { state.Gate.Release(); }
    }

    async Task ClearCooldownsAsync(WorldSession session, ulong component, AbilitySystem.State state)
    {
        foreach (int input in new[] { AbilitySystem.SkillInput, AbilitySystem.UltraInput })
            if (state.End(input) is { } write) await SendAbilityFieldsAsync(session, component, state, w => AbilitySystem.WriteEffectsField(w, write));
        if (state.Uses is not { } uses) return;
        uses.Fill(FightClock(session));
        await SendUsesAsync(session, state, null);
    }

    async Task ObeyAsync(WorldSession session, GameDataManager data, TeachSystem.Run run, TeachSystem.Order order)
    {
        log($"[{session.Endpoint}] lesson {run.Lesson.Id}: {order.Kind} {order.Id} {order.Value:0.##}");
        var team = session.FormationPawns.Where(p => !(order.Id == TeachSystem.NotElyms && p.CharacterId == TeachSystem.Elyms)).ToList();
        var states = session.Abilities.Where(a => team.Any(p => p.ActorGuid == a.Value.Pawn)).ToList();
        switch (order.Kind)
        {
            case "Charge": foreach (var pawn in team) await FillAsync(session, pawn.CharacterId, order.Value); break;
            case "Heterochrome": foreach (var pawn in team) await SetRingAsync(session, pawn.CharacterId, order.Value); break;
            case "HP":
                foreach (var pawn in team)
                {
                    float max = _replicationOptions.GetCharacterStats(pawn.CharacterId).Hp;
                    session.Battle.SetHealth(pawn.CharacterId, (float)(max * order.Value / 100), max);
                    await SendHealthAsync(session, pawn.CharacterId, session.Battle.HealthOf(pawn.CharacterId, max));
                }
                break;
            case "Drop":
                foreach (var (component, state) in states)
                {
                    await state.Gate.WaitAsync();
                    try { await RemoveEffectAsync(session, component, state, order.Id, -1, timeOut: false, 0); }
                    finally { state.Gate.Release(); }
                }
                break;
            case "Uses": foreach (var (component, state) in states) await ClearCooldownsAsync(session, component, state); break;
            case "Steal": if (data.Steals.All.TryGetValue(order.Id, out var steal)) await StealAsync(session, steal); break;
            case "PlayerLogicFunction": foreach (var (_, state) in states) await CallGaugeAsync(session, state, order.Id, (float)order.Value); break;
        }
    }

    /// <summary>Energy of the ultimate, in parts of a hundred; 0 leaves it empty.</summary>
    async Task FillAsync(WorldSession session, string characterId, double part)
    {
        float max = _replicationOptions.GetCharacterStats(characterId).ChargeMax, before = session.Energy.Of(characterId, max);
        float now = session.Energy.Change(characterId, part <= 0 ? -max : (float)(max * part / 100), max);
        if (now != before) await SendEnergyAsync(session, characterId, now);
    }

    async Task SetRingAsync(WorldSession session, string characterId, double value)
    {
        if (_replicationOptions.GameData?.Abilities.Element(characterId) is not (> 0 and int element) || session.Relay?.Leaving == characterId) return;
        float before = session.Ring.Of(characterId, AbilitySystem.RingMax);
        if (before == (float)value) return;
        float now = session.Ring.Change(characterId, (float)value - before, AbilitySystem.RingMax);
        await SendComponentValueAsync(session, characterId, AbilitySystem.RingHandle + (uint)element - 1, now);
    }

    // --- what happens in the fight

    async Task TellLessonAsync(WorldSession session, Func<GameDataManager, PlayerProfile, TeachSystem.Run, long, double, DateTimeOffset, Outcome?> what)
    {
        try
        {
            if (InLessons(session) && _lesson is { } run && _replicationOptions.GameData is { } data)
                await ApplyAsync(session, "lesson", player => what(data, player, run, (long)session.RoleId, ServerClock, DateTimeOffset.UtcNow));
        }
        catch (Exception ex) { log($"[{session.Endpoint}] lesson: {ex.GetType().Name}: {ex.Message}"); }
    }

    Task UsedInLessonAsync(WorldSession session, TeachSystem.Act act, string ability, string section) => _lesson is not { Running: true } ? Task.CompletedTask
        : TellLessonAsync(session, (data, player, run, role, clock, now) => TeachSystem.Used(data, player, run, act, ability, section, role, clock, Environment.TickCount64, now, Random.Shared));
    Task ReactedInLessonAsync(WorldSession session, int reaction) => _lesson is not { Running: true } ? Task.CompletedTask
        : TellLessonAsync(session, (data, player, run, role, clock, now) => TeachSystem.Reacted(data, player, run, reaction, role, clock, now, Random.Shared));
    Task FilledInLessonAsync(WorldSession session, float ring) => _lesson is not { Running: true } ? Task.CompletedTask
        : TellLessonAsync(session, (data, player, run, role, clock, now) => TeachSystem.Filled(data, player, run, ring, role, clock, now, Random.Shared));
    Task BrokeInLessonAsync(WorldSession session) => _lesson is not { Running: true } ? Task.CompletedTask
        : TellLessonAsync(session, (data, player, run, role, clock, now) => TeachSystem.Broke(data, player, run, role, clock, now, Random.Shared));
    Task ChangedInLessonAsync(WorldSession session) => _lesson is not { Running: true } ? Task.CompletedTask
        : TellLessonAsync(session, (data, player, run, role, clock, now) => TeachSystem.Changed(data, player, run, role, clock, now, Random.Shared));
    Task DefeatedInLessonAsync(WorldSession session, int count) =>
        TellLessonAsync(session, (data, player, run, role, clock, now) => TeachSystem.Defeated(data, player, run, count, role, clock, now, Random.Shared));

    /// <summary>The enemies of a lesson only fall when the step is to beat them.</summary>
    CombatSystem.Guard? LessonGuard(WorldSession session) => !InLessons(session) || _lesson is not { } run ? null
        : run.WaitingHealth is > 0 and var part ? new((float)(part / 100), true) : run.Locked ? new(1, run.Executable) : null;
}
