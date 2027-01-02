using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>Own gauges of the characters (F-266): what happens in the fight reaches them here, and their changes leave ten times a second.</summary>
public sealed partial class WorldServer
{
    /// <summary>The fight ends this long after the last hit. Deduced: the client does not tell it.</summary>
    const double FightSeconds = 10;

    /// <summary>The pawn has just been created in the client.</summary>
    async Task OpenGaugeAsync(WorldSession session, FormationPawnEntry pawn)
    {
        foreach (var (old, _) in session.Gauges.Where(g => g.Value.Pawn == pawn.ActorGuid)) session.Gauges.TryRemove(old, out _);
        if (_replicationOptions.GameData is not { } data || Gauge.Create(data.Gauges, pawn.CharacterId) is not { } gauge) return;
        ulong guid = session.AllocateDynamicGuid();
        lock (gauge) { gauge.Is = GaugeSelf(session, pawn.CharacterId, pawn.ActorGuid); gauge.Tick(FightClock(session)); }
        session.Gauges[guid] = (pawn.ActorGuid, gauge);
        await SendGaugeAsync(session, guid, pawn.ActorGuid, gauge, all: true);
    }

    Gauge.Self GaugeSelf(WorldSession session, string characterId, ulong pawn)
    {
        var progress = _replicationOptions.GetCharacterProgress(characterId);
        return new(progress.Level, progress.Effects.Where(e => e.Unlocked && e.Id != "None").Sum(e => 1 << e.Id[^1] - '1'), pawn == session.ActivePawnGuid,
            progress.Abilities?.Any(a => Mint.Database.PlayerCharacter.IsPassiveAbility(a.Key) && a.Value > 0 && a.Key.EndsWith('2')) == true,
            session.FormationPawns.FirstOrDefault(p => p.ActorGuid == session.ActivePawnGuid)?.CharacterId ?? "", progress.Awaken);
    }

    /// <summary>To the characters of the team that are not the one of <paramref name="pawn"/>.</summary>
    void TellMates(WorldSession session, Action<Gauge> what, ulong pawn)
    {
        foreach (var (owner, gauge) in session.Gauges.Values)
            if (owner != pawn) lock (gauge) what(gauge);
    }

    void TellGauges(WorldSession session, Action<Gauge> what, ulong? pawn = null)
    {
        foreach (var (owner, gauge) in session.Gauges.Values)
            if (pawn is null || owner == pawn) lock (gauge) what(gauge);
    }
    void TellGauge(WorldSession session, string? characterId, Action<Gauge> what) =>
        TellGauges(session, g => { if (g.Row.CharacterId.Equals(characterId, StringComparison.OrdinalIgnoreCase)) what(g); });

    Task AddGaugeAsync(WorldSession session, IReadOnlyList<CombatSystem.Hit> hits, IReadOnlyList<CombatSystem.Result> results)
    {
        if (_replicationOptions.GameData is not { Gauges: { } tables }) return Task.CompletedTask;
        var real = hits.Where(h => !h.Heal && (h.Source.CharacterId is null) != (h.Target.CharacterId is null)).ToList();
        if (real.Count == 0) return Task.CompletedTask;
        session.FightUntil = FightClock(session) + FightSeconds;
        if (session.Gauges.IsEmpty) return Task.CompletedTask;
        TellGauges(session, g => g.SetFight(true));
        foreach (var hit in real)
        {
            var (mine, enemy) = hit.Source.CharacterId is null ? (hit.Target, hit.Source) : (hit.Source, hit.Target);
            session.Fighters[mine.CharacterId!] = mine;
            session.Fighters[enemy.Key] = enemy;
        }
        var own = real.Where(h => h.Source.CharacterId is not null).Select(h => (Hit: h, Name: tables.Attack(h.Attack))).ToList();
        foreach (var group in own.GroupBy(h => h.Hit.Source.CharacterId!, StringComparer.OrdinalIgnoreCase))
            TellGauge(session, group.Key, g =>
            {
                // An attack counts once however many enemies it reaches, like its energy (F-199). Deduced.
                foreach (string name in group.Select(h => h.Name).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)) g.Hit(name);
                foreach (var (hit, name) in group) g.Dealt(name, hit.Damage);
            });
        foreach (var (hit, name) in own) TellGauges(session, g => g.TeamHit(name, hit.Source.CharacterId!, hit.Target.Key));
        foreach (string hurt in real.Where(h => h.Source.CharacterId is null).Select(h => h.Target.CharacterId!).Distinct(StringComparer.OrdinalIgnoreCase)) TellGauge(session, hurt, g => g.Hurt());
        foreach (var hit in real.Where(h => h.Target.CharacterId is not null && h.Max > 0)) TellGauges(session, g => g.TeamHurt(Math.Min(1, hit.Damage / hit.Max)));
        int dead = results.Count(r => r.DeadState == 2 && r.Target.CharacterId is null);
        if (dead > 0 && own.Count > 0) TellGauge(session, own[0].Hit.Source.CharacterId, g => g.Killed(dead));
        foreach (string fallen in results.Where(r => r.DeadState == 2 && r.Target.CharacterId is not null).Select(r => r.Target.CharacterId!).Distinct(StringComparer.OrdinalIgnoreCase))
            TellGauges(session, g => { if (!g.Row.CharacterId.Equals(fallen, StringComparison.OrdinalIgnoreCase)) g.MateFell(); });
        return SendGaugesAsync(session);
    }

    /// <summary>A lesson gives an order to the gauge of a character.</summary>
    async Task CallGaugeAsync(WorldSession session, AbilitySystem.State state, string function, float value)
    {
        TellGauges(session, g => { if (g.Call(function, value)) log($"[{session.Endpoint}] gauge of {state.CharacterId}: {function} {value:0.##}"); }, state.Pawn);
        await SendGaugesAsync(session);
    }

    /// <summary>The client calls the object of a gauge.</summary>
    async Task AskGaugeAsync(WorldSession session, ulong component, byte[] packet, int start, int bits)
    {
        if (!session.Gauges.TryGetValue(component, out var own) || own.Gauge.FunctionCount == 0) return;
        foreach (var call in AbilitySystem.ReadCalls(packet, start, bits, own.Gauge.FunctionCount))
        {
            int value = 0;
            if (call.Function != own.Gauge.PlainFunction)
            {
                var r = new BitReader(packet) { Position = call.Start };
                if (call.Bits < 33 || !r.ReadBit()) continue;
                value = r.ReadInt32();
            }
            lock (own.Gauge) own.Gauge.Ask(call.Function, value);
        }
        await SendGaugesAsync(session);
    }

    /// <summary>Lets the time pass and sends what changed.</summary>
    async Task TickGaugesAsync(WorldSession session)
    {
        await TickReactionsAsync(session);
        if (session.Gauges.IsEmpty) return;
        double now = FightClock(session);
        bool fighting = now < session.FightUntil || _lesson is { Running: true };
        foreach (var (guid, (pawn, gauge)) in session.Gauges)
        {
            if (session.FormationPawns.All(p => p.ActorGuid != pawn)) { session.Gauges.TryRemove(guid, out _); continue; }
            lock (gauge)
            {
                var self = GaugeSelf(session, gauge.Row.CharacterId, pawn);
                bool swapped = self.Playing != gauge.Is.Playing;
                gauge.Is = self;
                if (swapped) gauge.Swapped();
                gauge.SetFight(fighting);
                gauge.Tick(now);
            }
        }
        await SendGaugesAsync(session);
    }

    async Task SendGaugesAsync(WorldSession session)
    {
        foreach (var (guid, (pawn, gauge)) in session.Gauges)
        {
            await SendGaugeAsync(session, guid, pawn, gauge, all: false);
            // Its abilities may still be on their way: what it wants waits for them.
            if (session.Abilities.All(a => a.Value.Pawn != pawn)) continue;
            IReadOnlyList<Gauge.Want> wants;
            IReadOnlyList<Gauge.Deed> deeds;
            lock (gauge) { wants = gauge.TakeWants(); deeds = gauge.TakeDeeds(); }
            foreach (var deed in deeds) await DoAsync(session, gauge.Row.CharacterId, pawn, deed);
            foreach (var want in wants.Where(w => w.Enemy is not null)) await MarkEnemyAsync(session, gauge.Row.CharacterId, want);
            foreach (var want in wants.Where(w => w.Enemy is null))
                foreach (var (component, state) in Receivers(session, pawn, want.To))
                {
                    await state.Gate.WaitAsync();
                    try
                    {
                        if (want.Remove) await RemoveEffectAsync(session, component, state, want.Effect, -1, timeOut: false, 0);
                        else if (Wanted(want) is { } kit && (want.More || state.BuffOf(kit.Name) is null))
                        {
                            state.Served[kit.Name] = Environment.TickCount64;
                            await GiveEffectAsync(session, component, state, kit, 1, chained: true, 0);
                        }
                    }
                    finally { state.Gate.Release(); }
                }
        }
    }

    async Task DoAsync(WorldSession session, string owner, ulong pawn, Gauge.Deed deed)
    {
        foreach (var who in session.FormationPawns.Where(p => deed.To switch { Gauge.To.Team => true, Gauge.To.Playing => p.ActorGuid == session.ActivePawnGuid, _ => p.ActorGuid == pawn }).ToList())
        {
            var stats = _replicationOptions.GetCharacterStats(who.CharacterId);
            if (deed.What == Gauge.Good.Health)
            {
                if (session.Battle.HealthOf(who.CharacterId, stats.Hp) < stats.Hp) await HealAsync(session, who.CharacterId, deed.Amount * (deed.ByAttack ? _replicationOptions.GetCharacterStats(owner).Atk : stats.Hp));
            }
            else if (deed.What == Gauge.Good.Energy) await SendEnergyAsync(session, who.CharacterId, session.Energy.Change(who.CharacterId, deed.Amount, stats.ChargeMax));
            else await SetRingAsync(session, who.CharacterId, Math.Min(AbilitySystem.RingMax, session.Ring.Of(who.CharacterId, AbilitySystem.RingMax) + deed.Amount));
        }
    }

    /// <summary>An effect on an enemy, or its end. The client has the enemies: it applies it and counts its time.</summary>
    async Task MarkEnemyAsync(WorldSession session, string characterId, Gauge.Want want)
    {
        if (!session.Fighters.TryGetValue(want.Enemy!, out var enemy) || (_replicationOptions.GameData?.Gauges.PackageOf(want.Effect) ?? _replicationOptions.GameData?.Kits.Of(want.Effect)?.Package) is not { } package) return;
        var source = session.Fighters.GetValueOrDefault(characterId) ?? CombatSystem.Named(characterId);
        string path = $"{package}.Default__{want.Effect}_C";
        ulong guid = session.PlacedGuid(path);
        bool export = session.MustExport(-1, guid);
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            3, session.NextReliableSequence(3), want.Remove ? CombatSystem.UnmarkFn : CombatSystem.MarkFn, CharacterSystem.PlayerControllerFunctionCount,
            w => CombatSystem.WriteMark(w, enemy, source, guid, want.Remove), JitterClock(), o.FrameTime, firstPresenceBit: false,
            pathExport: export ? w => WriteObjectPath(w, session, path) : null), CancellationToken.None);
        log($"[{session.Endpoint}] {characterId}: {want.Effect} {(want.Remove ? "off" : "on")} enemy {enemy.Guid?[..8]}");
    }

    static IReadOnlyList<KeyValuePair<ulong, AbilitySystem.State>> Receivers(WorldSession session, ulong pawn, Gauge.To to) =>
        [.. session.Abilities.Where(a => to switch { Gauge.To.Team => session.FormationPawns.Any(p => p.ActorGuid == a.Value.Pawn), Gauge.To.Playing => a.Value.Pawn == session.ActivePawnGuid, _ => a.Value.Pawn == pawn })];

    /// <summary>The effect of the tables, with the figure and the time that the object gives it.</summary>
    Data.CharacterKits.Effect? Wanted(Gauge.Want want)
    {
        if (_replicationOptions.GameData?.Kits.Of(want.Effect) is not { } kit) return null;
        if (want.Value is { } value && kit.Mods.Count > 0) kit = kit with { Mods = [kit.Mods[0] with { Value = value }, .. kit.Mods.Skip(1)] };
        return want.Seconds is { } seconds ? kit with { Seconds = seconds } : kit;
    }

    async Task SendGaugeAsync(WorldSession session, ulong guid, ulong pawnGuid, Gauge gauge, bool all)
    {
        await session.GaugeGate.WaitAsync();
        try
        {
            if (session.FormationPawns.FirstOrDefault(p => p.ActorGuid == pawnGuid) is not { } pawn) return;
            IReadOnlyList<(uint, Action<BitWriter>)> changes;
            lock (gauge) changes = gauge.TakeChanges(all);
            if (changes.Count == 0) return;
            var o = session.Control.ReserveActorPacket();
            await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorPropertyPacket.CreateSubobject(
                session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory, pawn.ChannelIndex, session.NextReliableSequence(pawn.ChannelIndex),
                guid, pawnGuid, gauge.Row.Object, changes, JitterClock(), o.FrameTime), CancellationToken.None);
        }
        finally { session.GaugeGate.Release(); }
    }
}
