using Mint.GameServer.Data;
using Mint.GameServer.Systems;

namespace Mint.GameServer.World;

/// <summary>
/// What each character brings from birth (awakenings, passives, weapon and modules) and what its effects do when something happens in the fight.
/// The official server gives the first ones with the pawn itself, and both are its work: the client only works out the figures (F-368, E-143).
/// </summary>
public sealed partial class WorldServer
{
    /// <summary>How things are when a condition is looked at.</summary>
    /// <param name="Attack">Effect of the hit that asks, if any.</param>
    /// <param name="Has">Whether a character of the team has an effect.</param>
    internal sealed record Situation(bool Playing, string Main, bool Fighting, Func<string, string, bool> Has, string Attack = "", string Ability = "")
    {
        public static readonly Situation None = new(false, "", false, (_, _) => false);
        bool Of(string kind) => Attack.Contains(kind, StringComparison.OrdinalIgnoreCase) || Attack.Length == 0 && Ability.Contains(kind, StringComparison.OrdinalIgnoreCase);
        public bool Melee => Of("Melee");
        public bool Ultimate => Of("Ultra");
    }

    internal static bool MeetsAll(AbilitySystem.State state, IReadOnlyList<string> needs, Situation around) => needs.All(n => n.Split('|').Any(one => MeetsOne(state, one, around)));

    static bool MeetsOne(AbilitySystem.State state, string need, Situation around)
    {
        static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
        if (need.StartsWith("-@", StringComparison.Ordinal)) return !MeetsOne(state, need[1..], around);
        if (char.IsAsciiDigit(need[0]) && need.IndexOfAny(['+', '-']) is > 0 and var sign) return around.Has(need[..sign], need[(sign + 1)..]) == (need[sign] == '+');
        return need[0] switch
        {
            '+' => state.BuffOf(need[1..]) is not null,
            '-' => state.BuffOf(need[1..]) is null,
            '=' => Same(state.CharacterId, need[1..]),
            '@' => need switch
            {
                "@playing" => around.Playing,
                "@fight" => around.Fighting,
                "@resting" => !around.Fighting,
                "@melee" => around.Melee,
                "@ultimate" => around.Ultimate,
                _ when need.StartsWith("@main=", StringComparison.Ordinal) => Same(around.Main, need[6..]) || Same("ft_character_" + around.Main, need[6..]),
                _ when need.StartsWith("@attack=", StringComparison.Ordinal) => Same(around.Attack, need[8..]),
                _ => false,
            },
            _ => false,
        };
    }

    Situation Around(WorldSession session, AbilitySystem.State state, string attack = "", string ability = "") => new(state.Pawn == session.ActivePawnGuid,
        session.FormationPawns.FirstOrDefault(p => p.ActorGuid == session.ActivePawnGuid)?.CharacterId ?? "", session.InFight,
        (id, effect) => session.Abilities.Values.Any(s => s.CharacterId.Equals(id, StringComparison.OrdinalIgnoreCase) && session.FormationPawns.Any(p => p.ActorGuid == s.Pawn) && s.BuffOf(effect) is not null),
        attack, ability.Length > 0 ? ability : state.Recent.FirstOrDefault() ?? "");

    /// <summary>The figures that depend on the stars of the weapon or on the level of an ability.</summary>
    CharacterKits.Effect Figured(AbilitySystem.State state, CharacterKits.Effect kit)
    {
        if (!kit.Mods.Any(m => m.Curve is not null && m.Value == 0)) return kit;
        return kit with { Mods = [.. kit.Mods.Select(m => m.Curve is null || m.Value != 0 ? m : m with { Value = Figure(m) })] };

        float Figure(CharacterKits.Mod mod)
        {
            int step = mod.By is { } ability ? _replicationOptions.GetCharacterAbilityLevel(state.CharacterId, ability) : _replicationOptions.GetFork(state.CharacterId)?.Star ?? 1;
            float value = mod.Curve![Math.Clamp(step, 1, mod.Curve.Count) - 1];
            return mod.Of == "AtkBase" ? value * _replicationOptions.GetCharacterStats(state.CharacterId).BaseAtk : value;
        }
    }

    /// <summary>Gives each character of the team what it is born with, and takes away what it no longer has: another weapon, another awakening…</summary>
    async Task FitBornEffectsAsync(WorldSession session)
    {
        try
        {
            if (_replicationOptions.GameData is null) return;
            foreach (var (component, state) in session.Abilities.Where(a => session.FormationPawns.Any(p => p.ActorGuid == a.Value.Pawn)).ToList())
            {
                var wanted = _replicationOptions.GetBornEffects(state.CharacterId);
                // Another number of stars changes the figures of the same effect.
                int stars = _replicationOptions.GetFork(state.CharacterId)?.Star ?? 0;
                await state.Gate.WaitAsync();
                try
                {
                    bool again = state.BornStars != stars;
                    state.BornStars = stars;
                    foreach (string gone in state.Born.Where(b => wanted.All(w => !w.Name.Equals(b, StringComparison.OrdinalIgnoreCase)) || again && _replicationOptions.GameData.Kits.Of(b)!.Mods.Any(m => m.Curve is not null)).ToList())
                    {
                        state.Born.Remove(gone);
                        await RemoveEffectAsync(session, component, state, gone, -1, timeOut: false, 0);
                    }
                    foreach (var kit in wanted.Where(w => state.Born.Add(w.Name)))
                    {
                        state.Served[kit.Name] = Environment.TickCount64;
                        await GiveEffectAsync(session, component, state, kit, 1, chained: true, 0);
                    }
                }
                finally { state.Gate.Release(); }
            }
            await SendGaugesAsync(session);
        }
        catch (Exception ex) { log($"[{session.Endpoint}] effects of birth: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>Something happened to a character, or to anybody of the team when <paramref name="pawn"/> is null: its effects react.</summary>
    async Task RaiseAsync(WorldSession session, string on, ulong? pawn, string ability = "", string attack = "", IReadOnlyList<string>? enemies = null)
    {
        if (_replicationOptions.GameData?.Kits is not { } kits) return;
        foreach (var (component, state) in session.Abilities)
        {
            if (pawn is { } one && state.Pawn != one || session.FormationPawns.All(p => p.ActorGuid != state.Pawn)) continue;
            foreach (string source in state.Buffs)
                if (kits.Of(source) is { Reactions.Count: > 0 } kit)
                    foreach (var reaction in kit.Reactions.Where(r => r.On == on)) await ReactAsync(session, component, state, reaction, ability, attack, enemies);
        }
    }

    async Task ReactAsync(WorldSession session, ulong component, AbilitySystem.State state, CharacterKits.Reaction reaction, string ability, string attack, IReadOnlyList<string>? enemies)
    {
        if (reaction.By is { } by && !by.Equals(ability, StringComparison.OrdinalIgnoreCase) || !MeetsAll(state, reaction.Needs, Around(session, state, attack, ability))) return;
        if (reaction.Target)
        {
            foreach (string enemy in enemies ?? [])
                foreach (var link in reaction.Do) await MarkEnemyAsync(session, state.CharacterId, new(link.Id, link.Remove, Enemy: enemy));
            return;
        }
        await state.Gate.WaitAsync();
        try { await FollowLinksAsync(session, component, state, reaction.Do, 0, 0); }
        finally { state.Gate.Release(); }
        foreach (var link in reaction.Do) await AfterEffectAsync(session, link.Id, !link.Remove);
    }

    /// <summary>What the abilities of one message begin and end.</summary>
    async Task RaiseAbilityAsync(WorldSession session, AbilitySystem.State state, AbilitySystem.Granted ability, bool begins)
    {
        bool skill = ability.Input == AbilitySystem.SkillInput;
        if (!begins)
        {
            if (!skill) return;
            await RaiseAsync(session, "SKILL_REALFINISH", state.Pawn, ability.Name);
            await RaiseAsync(session, "SKILL_REALFINISH_ALL_PLAYER", null, ability.Name);
            return;
        }
        await RaiseAsync(session, "SKILL_BEGIN", state.Pawn, ability.Name);
        if (skill) await RaiseAsync(session, "E_SKILL_BEGIN", state.Pawn, ability.Name);
        if (ability.Input == AbilitySystem.UltraInput) await RaiseAsync(session, "Q_SKILL_BEGIN", state.Pawn, ability.Name);
        if (!ability.Name.EndsWith("_QTE", StringComparison.OrdinalIgnoreCase)) return;
        await RaiseAsync(session, "QTE_BEGIN", state.Pawn, ability.Name);
        await RaiseAsync(session, "QTE_BEGIN_ALL_PLAYER", null, ability.Name);
    }

    /// <summary>What a group of hits begins: an attack counts once, whatever the number of enemies.</summary>
    async Task RaiseHitsAsync(WorldSession session, IReadOnlyList<CombatSystem.Hit> hits, IReadOnlyList<CombatSystem.Result> results)
    {
        if (_replicationOptions.GameData is not { Gauges: { } tables } data) return;
        ulong? PawnOf(string? id) => session.FormationPawns.FirstOrDefault(p => p.CharacterId.Equals(id, StringComparison.OrdinalIgnoreCase))?.ActorGuid;
        foreach (var healer in hits.Where(h => h.Heal && h.Source.CharacterId is not null).Select(h => h.Source.CharacterId).Distinct())
            if (PawnOf(healer) is { } healing) await RaiseAsync(session, "TREATMENT", healing);
        foreach (var attack in hits.Where(h => !h.Heal && h.Source.CharacterId is not null && h.Target.CharacterId is null).GroupBy(h => (h.Source.CharacterId, h.Attack)))
        {
            if (PawnOf(attack.Key.CharacterId) is not { } pawn) continue;
            string name = tables.Attack(attack.Key.Attack);
            string[] enemies = [.. attack.Select(h => h.Target.Key).Distinct()];
            foreach (string on in new[] { "SKILL_HIT_BEFORE_CALC", "SKILL_AFTER_HIT", "SKILL_AFTER_DAMAGE" }) await RaiseAsync(session, on, pawn, attack: name, enemies: enemies);
            if (data.Balance.AttackValue(attack.Key.Attack) > 0) await RaiseAsync(session, "INCREASE_UNBAL", pawn, attack: name, enemies: enemies);
            if (!results.Any(r => r.DeadState == 2 && enemies.Contains(r.Target.Key))) continue;
            await RaiseAsync(session, "KILL", pawn, attack: name);
            await RaiseAsync(session, "KILL_ALL_PLAYER", null, attack: name);
        }
        foreach (var hurt in hits.Where(h => !h.Heal && h.Source.CharacterId is null && h.Target.CharacterId is not null).Select(h => h.Target.CharacterId).Distinct())
            if (PawnOf(hurt) is { } pawn)
            {
                await RaiseAsync(session, "BESKILL_HIT_BEFORE_CALC", pawn);
                await RaiseAsync(session, "BE_SKILL_AFTER_HIT", pawn);
            }
    }

    /// <summary>The fight begins or ends, another character takes over, and what the effects do every so many seconds.</summary>
    async Task TickReactionsAsync(WorldSession session)
    {
        double now = FightClock(session);
        bool fighting = now < session.FightUntil || _lesson is { Running: true };
        if (fighting != session.InFight) { session.InFight = fighting; await RaiseAsync(session, fighting ? "ENTER_BATTLE" : "LEAVE_BATTLE", null); }
        if (session.ReactedPawn != session.ActivePawnGuid)
        {
            ulong left = session.ReactedPawn;
            session.ReactedPawn = session.ActivePawnGuid;
            if (left != 0) foreach (string on in new[] { "CHANGE_ROLE_OUT_BEGIN", "CHANGE_ROLE_OUT" }) await RaiseAsync(session, on, left);
            if (left != 0) foreach (string on in new[] { "CHANGE_ROLE_INT_BEGIN", "CHANGE_ROLE_INT" }) await RaiseAsync(session, on, session.ActivePawnGuid);
        }
        if (_replicationOptions.GameData?.Kits is not { } kits) return;
        foreach (var (component, state) in session.Abilities)
            foreach (string name in state.Buffs)
            {
                if (kits.Of(name) is not { Period: > 0 } kit || state.BuffOf(name) is not { } buff) continue;
                int turns = (int)Math.Max(0, (now - buff.StartedAt) / kit.Period);
                if (!state.Turns.TryGetValue(name, out var last) || last.Since != buff.StartedAt) last = (buff.StartedAt, 0);
                if (turns <= last.Count) { state.Turns[name] = last; continue; }
                state.Turns[name] = (buff.StartedAt, turns);
                foreach (var reaction in kit.Reactions.Where(r => r.On == "PERIODIC")) await ReactAsync(session, component, state, reaction, "", "", null);
            }
    }
}
