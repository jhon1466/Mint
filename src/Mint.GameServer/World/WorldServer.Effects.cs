using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>
/// Effects of the abilities (F-264). The client asks for most of them and works out what they do; the server puts them on the pawn,
/// gives the abilities that they bring (transformations) and takes them away when their time ends. Those that an ability turns on
/// by itself are the server's, with everything that they begin or end.
/// </summary>
public sealed partial class WorldServer
{
    /// <summary>The client may ask for an effect that the server has just given because of the same moment.</summary>
    const int SameEffectMs = 500;
    const int EffectDepth = 8;

    static readonly (int Input, string Tag)[] InputTags = [(0, "Ability.Melee"), (AbilitySystem.SkillInput, "Ability.Skill"), (AbilitySystem.UltraInput, "Ability.UltraSkill")];

    /// <summary>Level of what an effect gives: the one of the ability of the character that uses the same button, or 1.</summary>
    int GrantLevel(string characterId, string effect, int input) =>
        VehicleSystem.WeaponEffects.Contains(effect) || PukalandSystem.IsTool(effect) || HomeSystem.Tools.Contains(effect) ? 1 : _replicationOptions.GameData?.CharacterAbilities.GetValueOrDefault(characterId)?.FirstOrDefault(a => InputTags.Any(t => t.Input == input && t.Tag == a.SkillTag)) is { } ability
            ? Math.Max(1, _replicationOptions.GetCharacterAbilityLevel(characterId, ability.SkillId)) : 1;

    /// <summary>A pawn asks for an effect, or to lose it.</summary>
    async Task HandleEffectAsync(WorldSession session, ulong pawn, int function, AbilitySystem.EffectRequest request)
    {
        if (_replicationOptions.GameData is not { } data || session.Abilities.FirstOrDefault(a => a.Value.Pawn == pawn) is not { Value: { } state } found) return;
        if ((request.Effect ?? session.PlacedName(request.Guid)) is not { } asked) { log($"[{session.Endpoint}] effect {request.Guid} of {state.CharacterId} has no name"); return; }
        string name = AbilitySystem.ClassOf(asked);
        await state.Gate.WaitAsync();
        try
        {
            if (function == AbilitySystem.RemoveEffectFn) await RemoveEffectAsync(session, found.Key, state, name, request.Times, timeOut: false, 0);
            else if (AbilitySystem.Refills.TryGetValue(name, out float energy)) await RefillAsync(session, state.CharacterId, energy);
            else if (data.Kits.Of(name) is not { } kit) { if (session.MarkC2SBunchSeen(-1, true, name.GetHashCode())) log($"[{session.Endpoint}] effect {name} is not in the tables"); }
            else if (!(state.Served.TryGetValue(kit.Name, out long at) && Environment.TickCount64 - at < SameEffectMs)) await GiveEffectAsync(session, found.Key, state, kit, request.Times, chained: false, 0);
        }
        finally { state.Gate.Release(); }
        await AfterEffectAsync(session, name, function == AbilitySystem.ApplyEffectFn);
    }

    async Task RefillAsync(WorldSession session, string characterId, float energy)
    {
        float now = session.Energy.Change(characterId, energy, _replicationOptions.GetCharacterStats(characterId).ChargeMax);
        await SendEnergyAsync(session, characterId, now); // even if Mint already counted it full: the client may not
        log($"[{session.Endpoint}] ultimate of {characterId} filled: {now:0.#}");
    }

    /// <summary>
    /// The effects of the quests in progress go on the character that the player controls, and leave with the quest (F-281).
    /// Those that last some seconds are given once, when the quest begins.
    /// </summary>
    async Task FitStoryEffectsAsync(WorldSession session)
    {
        try
        {
            if (_replicationOptions is not { GameData: { } data } || _replicationOptions.GetPlayerProfile() is not { } player || InLessons(session)) return;
            // While the team changes, the new characters are still coming: whoever brings them calls again.
            if (!session.FormationPawns.Select(p => p.CharacterId).SequenceEqual(session.Party)) return;
            var states = session.Abilities.Where(a => session.FormationPawns.Any(p => p.ActorGuid == a.Value.Pawn)).ToList();
            if (states.All(a => a.Value.Pawn != session.ActivePawnGuid)) return;
            var lasting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var brief = new List<CharacterKits.Effect>();
            lock (session.StoryLock)
            {
                bool first = session.EffectQuests is null;
                var begun = session.EffectQuests ??= new(StringComparer.OrdinalIgnoreCase);
                foreach (var quest in QuestSystem.Effects(data, player, session.Map).GroupBy(e => e.Quest).ToList())
                {
                    bool begins = begun.Add(quest.Key) && !first;
                    foreach (var (_, name) in quest)
                        if (data.Kits.Of(name) is not { } kit) { if (begins || first) log($"[{session.Endpoint}] effect {name} of {quest.Key} is not in the tables"); }
                        else if (kit.Seconds < 0) lasting.Add(kit.Name);
                        else if (begins) brief.Add(kit);
                }
            }
            foreach (var (component, state) in states)
            {
                bool active = state.Pawn == session.ActivePawnGuid;
                await state.Gate.WaitAsync();
                try
                {
                    foreach (string gone in state.Story.Where(e => !active || !lasting.Contains(e)).ToList())
                    {
                        state.Story.Remove(gone);
                        await RemoveEffectAsync(session, component, state, gone, -1, timeOut: false, 0);
                    }
                    if (!active) continue;
                    foreach (string name in lasting.Where(state.Story.Add).ToList()) await GiveAsync(name);
                    foreach (var kit in brief) await GiveAsync(kit.Name);
                }
                finally { state.Gate.Release(); }

                Task GiveAsync(string name)
                {
                    state.Served[name] = Environment.TickCount64;
                    return GiveEffectAsync(session, component, state, data.Kits.Of(name)!, 1, chained: true, 0);
                }
            }
        }
        catch (Exception ex) { log($"[{session.Endpoint}] story effects: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>An ability reached a moment that turns effects on.</summary>
    async Task ReachMomentAsync(WorldSession session, ulong component, AbilitySystem.State state, string moment)
    {
        TellGauges(session, g => g.Moment(moment), state.Pawn);
        if (_replicationOptions.GameData?.Kits is not { } kits) return;
        var names = state.Recent.Select(a => kits.On(a, moment)).FirstOrDefault(e => e.Count > 0) ?? [];
        foreach (string name in names)
        {
            await state.Gate.WaitAsync();
            try
            {
                if (kits.Of(name) is not { } kit || !Meets(state, kit, Around(session, state))) continue;
                state.Served[kit.Name] = Environment.TickCount64;
                await GiveEffectAsync(session, component, state, kit, 1, chained: true, 0);
            }
            finally { state.Gate.Release(); }
            await AfterEffectAsync(session, name, true);
        }
    }

    internal static bool Meets(AbilitySystem.State state, CharacterKits.Effect kit, Situation? around = null) => MeetsAll(state, kit.Needs, around ?? Situation.None);

    /// <summary>The gate of the pawn is taken. <paramref name="chained"/>: the server also does what the effect begins and ends.</summary>
    async Task GiveEffectAsync(WorldSession session, ulong component, AbilitySystem.State state, CharacterKits.Effect kit, int times, bool chained, int depth)
    {
        if (depth > EffectDepth) return;
        kit = Figured(state, kit);
        int stack = 1;
        if (!kit.Instant)
        {
            var old = state.BuffOf(kit.Name);
            stack = Stacked(kit, old?.Stack ?? 0, times);
            float clock = kit.KeepTime && old is not null ? old.StartedAt : (float)FightClock(session);
            await PutEffectAsync(session, component, state, kit, stack, clock);
            if (chained) state.Chained[kit.Name] = true; else state.Chained.TryRemove(kit.Name, out _);
            if (kit.Grants.Count > 0)
                await GrantAsync(session, component, state, kit.Name, [.. kit.Grants.Select(g => (g.Ability, g.Input, GrantLevel(state.CharacterId, kit.Name, g.Input)))]);
        }
        TellGauges(session, g => g.Effect(kit.Name, true), state.Pawn);
        if (chained) await FollowLinksAsync(session, component, state, kit.Begin, stack, depth);
    }

    internal static int Stacked(CharacterKits.Effect kit, int now, int times) => kit.Stack > 0 ? Math.Min(kit.Stack, now + Math.Max(1, times)) : 1;

    async Task PutEffectAsync(WorldSession session, ulong component, AbilitySystem.State state, CharacterKits.Effect kit, int stack, float clock)
    {
        ulong effect = session.PlacedGuid(kit.Path);
        List<(string, string)> exports = session.MustExport(-1, effect) ? [(kit.Package, kit.Object)] : [];
        ulong attributes = 0;
        if (kit.Mods.Count > 0)
        {
            attributes = session.PlacedGuid(AbilitySystem.AttributesPackage + "." + AbilitySystem.AttributesObject);
            if (session.MustExport(-1, attributes)) exports.Add((AbilitySystem.AttributesPackage, AbilitySystem.AttributesObject));
        }
        var (buff, write) = state.Put(kit.Name, effect, kit.Seconds, stack, null, clock, null, kit.Mods, attributes);
        await SendAbilityFieldsAsync(session, component, state, w => AbilitySystem.WriteEffectsField(w, write), exports);
        if (kit.Seconds >= 0) _ = EndEffectAsync(session, component, state, kit, buff);
    }

    async Task GrantAsync(WorldSession session, ulong component, AbilitySystem.State state, string source, IReadOnlyList<(string Package, int Input, int Level)> abilities)
    {
        static string Name(string package) => package[(package.LastIndexOf('/') + 1)..];
        static string Object(string package) => $"Default__{Name(package)}_C";
        var granted = abilities.Select(a => (new AbilitySystem.Granted(Name(a.Package), a.Input, session.PlacedGuid($"{a.Package}.{Object(a.Package)}")), a.Level)).ToList();
        if (state.Give(source, session.AllocateAbilityHandles(granted.Count), granted) is not { } write) return;
        var exports = abilities.Where((a, i) => session.MustExport(-1, granted[i].Item1.Guid)).Select(a => (a.Package, Object(a.Package))).ToList();
        await SendAbilityFieldsAsync(session, component, state, write, exports);
        log($"[{session.Endpoint}] {state.CharacterId} can use {string.Join(", ", granted.Select(g => g.Item1.Name))} ({source})");
    }

    async Task RemoveEffectAsync(WorldSession session, ulong component, AbilitySystem.State state, string name, int times, bool timeOut, int depth)
    {
        if (depth > EffectDepth || state.BuffOf(name) is not { } old) return;
        var kit = _replicationOptions.GameData?.Kits.Of(name);
        if (times > 0 && old.Stack > times && kit is not null) { await PutEffectAsync(session, component, state, Figured(state, kit), old.Stack - times, old.StartedAt); return; }
        if (state.Take(name) is not { } write) return;
        TellGauges(session, g => g.Effect(name, false), state.Pawn);
        await SendAbilityFieldsAsync(session, component, state, w => AbilitySystem.WriteEffectsField(w, write));
        if (state.TakeBack(name) is { } back) await SendAbilityFieldsAsync(session, component, state, back);
        if (!state.Chained.TryRemove(name, out _) || kit is null) return;
        await FollowLinksAsync(session, component, state, kit.Finish, old.Stack, depth);
        if (timeOut) await FollowLinksAsync(session, component, state, kit.After, old.Stack, depth);
    }

    async Task FollowLinksAsync(WorldSession session, ulong component, AbilitySystem.State state, IReadOnlyList<CharacterKits.Link> links, int stack, int depth)
    {
        foreach (var link in links.Where(l => l.At == 0 || l.At == stack))
            if (link.Remove) await RemoveEffectAsync(session, component, state, link.Id, link.Stack > 0 ? link.Stack : -1, timeOut: false, depth + 1);
            else if (_replicationOptions.GameData?.Kits.Of(link.Id) is { } next && Meets(state, next, Around(session, state)))
            {
                state.Served[next.Name] = Environment.TickCount64;
                await GiveEffectAsync(session, component, state, next, link.Stack, chained: true, depth + 1);
            }
    }

    async Task EndEffectAsync(WorldSession session, ulong component, AbilitySystem.State state, CharacterKits.Effect kit, AbilitySystem.Buff buff)
    {
        try
        {
            // It starts when it was given, and its seconds are those of the fight.
            for (double end = buff.StartedAt + buff.Seconds, left; (left = end - FightClock(session)) > 0;)
            {
                if (!IsConnected(session) || !ReferenceEquals(state.BuffOf(kit.Name), buff)) return;
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(left, 0.01, 0.5)));
            }
            if (!IsConnected(session)) return;
            await state.Gate.WaitAsync();
            try
            {
                if (!ReferenceEquals(state.BuffOf(kit.Name), buff)) return;
                if (kit.OneByOne && buff.Stack > 1) { await PutEffectAsync(session, component, state, kit, buff.Stack - 1, (float)FightClock(session)); return; }
                await RemoveEffectAsync(session, component, state, kit.Name, -1, timeOut: true, 0);
            }
            finally { state.Gate.Release(); }
            await AfterEffectAsync(session, kit.Name, false);
        }
        catch (Exception ex) { log($"[{session.Endpoint}] effect {kit.Name}: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>What else depends on an effect: the gauges and the steps of a lesson.</summary>
    async Task AfterEffectAsync(WorldSession session, string name, bool given)
    {
        await SendGaugesAsync(session);
        if (HomeSystem.ToolOf(name) is not null) await FitRoomToolAsync(session);
        if (given && _lesson is { Running: true } run && _replicationOptions.GameData is { } data)
            await ApplyAsync(session, "lesson", player => TeachSystem.Given(data, player, run, name, (long)session.RoleId, ServerClock, Environment.TickCount64, DateTimeOffset.UtcNow, Random.Shared));
    }

    // --- weapon of a vehicle

    const int GotOnFn = 168, GettingOffFn = 176, GotOffFn = 167; // PlayerController

    /// <summary>
    /// The driver takes the weapon of the vehicle, or leaves it (F-272). The client only enters the state: what lets him shoot is
    /// an effect that is marked as the server's, and that brings the ability.
    /// </summary>
    async Task HandleVehicleCombatAsync(WorldSession session, ulong pawn, bool entered)
    {
        if (!entered) { await DropVehicleWeaponAsync(session, pawn); return; }
        if (_replicationOptions.GameData is not { } data || session.Abilities.FirstOrDefault(a => a.Value.Pawn == pawn) is not { Value: { } state } found) return;
        // The player may have been driving since before this session: only the tank can enter this state.
        string vehicle = session.Vehicle ?? "Vehicle045";
        if (VehicleSystem.WeaponOf(vehicle) is not { } name || data.Kits.Of(name) is not { } kit) { log($"[{session.Endpoint}] {vehicle} has no known weapon"); return; }
        await state.Gate.WaitAsync();
        try
        {
            if (state.BuffOf(name) is not null) return;
            state.Served[kit.Name] = Environment.TickCount64;
            await GiveEffectAsync(session, found.Key, state, kit, 1, chained: false, 0);
        }
        finally { state.Gate.Release(); }
    }

    async Task DropVehicleWeaponAsync(WorldSession session, ulong pawn)
    {
        if (session.Abilities.FirstOrDefault(a => a.Value.Pawn == pawn) is not { Value: { } state } found) return;
        await state.Gate.WaitAsync();
        try { foreach (string name in VehicleSystem.WeaponEffects) await RemoveEffectAsync(session, found.Key, state, name, -1, timeOut: false, 0); }
        finally { state.Gate.Release(); }
    }

    async Task LeaveVehicleAsync(WorldSession session)
    {
        session.Vehicle = null;
        foreach (var pawn in session.FormationPawns) await DropVehicleWeaponAsync(session, pawn.ActorGuid);
    }

    // --- uses of a skill (Chiichan)

    Task SendUsesAsync(WorldSession session, AbilitySystem.State state, ushort? key) => state.Uses is not { } uses ? Task.CompletedTask
        : SendPawnRpcAsync(session, state.Pawn, AbilitySystem.SkillUses.Fn, uses.Message(UseSeconds, key));
    float UseSeconds => _replicationOptions.GameData?.Abilities.Seconds(AbilitySystem.SkillUses.Skill) is > 0 and var seconds ? seconds : 3;

    /// <returns>True if the skill has to rest now.</returns>
    async Task<bool> SpendUseAsync(WorldSession session, ulong component, AbilitySystem.State state, ushort? key)
    {
        if (state.Uses is not { } uses) return true;
        if (!FreeSkills) uses.Spend(FightClock(session));
        await SendUsesAsync(session, state, key);
        if (uses.Left < AbilitySystem.SkillUses.Most && uses.TryReturn()) _ = ReturnUsesAsync(session, component, state, uses);
        return uses.Left == 0;
    }

    async Task ReturnUsesAsync(WorldSession session, ulong component, AbilitySystem.State state, AbilitySystem.SkillUses uses)
    {
        try
        {
            while (true)
            {
                await Task.Delay(50);
                if (!IsConnected(session) || session.FormationPawns.All(p => p.ActorGuid != state.Pawn)) { uses.Stopped(); return; }
                if (uses.Left < AbilitySystem.SkillUses.Most && FightClock(session) - uses.Since < UseSeconds) continue;
                bool more = uses.Back(FightClock(session));
                await SendUsesAsync(session, state, null);
                if (state.End(AbilitySystem.SkillInput) is { } ended) await SendAbilityFieldsAsync(session, component, state, w => AbilitySystem.WriteEffectsField(w, ended));
                if (more) continue;
                uses.Stopped();
                if (uses.Left == AbilitySystem.SkillUses.Most || !uses.TryReturn()) return; // one more use while it stopped
            }
        }
        catch (Exception ex) { uses.Stopped(); log($"[{session.Endpoint}] uses of the skill: {ex.GetType().Name}: {ex.Message}"); }
    }

    // --- what Lacrimosa takes from the enemies

    const string StealSource = "stolen", StealEffect = "GE_Lacrimosa_GrantChangeAvatarSkill", Lacrimosa = "1004";
    const int StealAttack = 570;

    /// <summary>The attack that steals hit an enemy: he can become it (official capture of 28/12, twice).</summary>
    async Task StealAsync(WorldSession session, StealTables.Steal steal)
    {
        if (_replicationOptions.GameData is not { } data || session.Abilities.FirstOrDefault(a => a.Value.CharacterId == Lacrimosa) is not { Value: { } state } found ||
            session.FormationPawns.All(p => p.ActorGuid != state.Pawn)) return;
        await state.Gate.WaitAsync();
        try
        {
            if (!state.Stolen.Equals(steal.Id, StringComparison.OrdinalIgnoreCase))
            {
                if (state.TakeBack(StealSource) is { } back) await SendAbilityFieldsAsync(session, found.Key, state, back);
                await GrantAsync(session, found.Key, state, StealSource, [(steal.Ability, AbilitySystem.StolenInput, GrantLevel(Lacrimosa, StealEffect, AbilitySystem.SkillInput))]);
                state.Stolen = steal.Id;
            }
            string ability = $"{steal.Ability}.{steal.Ability[(steal.Ability.LastIndexOf('/') + 1)..]}_C", avatar = $"{steal.Avatar}.{steal.AvatarName}_C";
            await SendPawnRpcAsync(session, state.Pawn, AbilitySystem.StolenFn,
                w => AbilitySystem.WriteStolen(w, session.PlacedGuid(ability), steal.Scale, session.PlacedGuid(avatar), steal.Attack), [ability, avatar]);
            if (data.Kits.Of(StealEffect) is { } kit && state.BuffOf(StealEffect) is null) await GiveEffectAsync(session, found.Key, state, kit, 1, chained: false, 0);
        }
        finally { state.Gate.Release(); }
        log($"[{session.Endpoint}] Lacrimosa took {steal.Id}");
        if (_lesson is { Running: true } run)
            await ApplyAsync(session, "lesson", player => TeachSystem.Stole(data, player, run, steal.Id, (long)session.RoleId, ServerClock, Environment.TickCount64, DateTimeOffset.UtcNow, Random.Shared));
    }

    /// <summary>Enemy that an attack of Lacrimosa took something from. In a lesson it is the one of the step.</summary>
    StealTables.Steal? Stolen(WorldSession session, IReadOnlyList<CombatSystem.Hit> hits)
    {
        if (_replicationOptions.GameData is not { } data || hits.FirstOrDefault(h => h.Attack == StealAttack && h.Source.CharacterId == Lacrimosa && h.Target.CharacterId is null) is not { } hit) return null;
        if (_lesson is { } run && TeachSystem.Stealable(run, data.Steals) is { } own) return own;
        return data.Balance.Find(hit.Max, QuestsInProgress()) is { } enemy ? data.Steals.From(enemy.Name) : null;
    }

    /// <summary>A message to a pawn. <paramref name="objects"/>: classes that it names ("package.object").</summary>
    async Task SendPawnRpcAsync(WorldSession session, ulong pawnGuid, int function, Action<BitWriter> args, IReadOnlyList<string>? objects = null)
    {
        if (session.FormationPawns.FirstOrDefault(p => p.ActorGuid == pawnGuid) is { } pawn) await SendPawnRpcAsync(session, pawn, function, args, objects);
    }

    async Task SendPawnRpcAsync(WorldSession session, FormationPawnEntry pawn, int function, Action<BitWriter> args, IReadOnlyList<string>? objects = null)
    {
        var news = (objects ?? []).Where(o => session.MustExport(-1, session.PlacedGuid(o))).ToList();
        var o = session.Control.ReserveActorPacket();
        await SendReliableAsync(session.Endpoint, session.Control, o.Sequence, ActorRpcPacket.Create(session.Control.BasisPacket, o.Sequence, o.ClientAck, o.ClientHistory,
            pawn.ChannelIndex, session.NextReliableSequence(pawn.ChannelIndex), function, CharacterSystem.PawnFunctionCount, args, JitterClock(), o.FrameTime, firstPresenceBit: false,
            pathExport: news.Count == 0 ? null : w => { foreach (string path in news) WriteObjectPath(w, session, path); }, pathExportCount: news.Count), CancellationToken.None);
    }

    /// <summary>Number and path of an object of a package, for the exports of a message.</summary>
    static void WriteObjectPath(BitWriter w, WorldSession session, string path)
    {
        string package = path[..path.LastIndexOf('.')], name = path[(path.LastIndexOf('.') + 1)..];
        w.WritePackedUInt64(session.PlacedGuid(path));
        w.WriteByte(1);
        w.WritePackedUInt64(session.PlacedGuid(package));
        w.WriteByte(1);
        w.WritePackedUInt64(0);
        foreach (string text in new[] { package, name })
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text + "\0");
            w.WriteInt32(bytes.Length);
            w.WriteBytes(bytes);
        }
    }
}
