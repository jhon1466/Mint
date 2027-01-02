using System.Net;
using System.Net.Sockets;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

public sealed partial class WorldServer
{
    /// <summary>
    /// The effects that the quests put on the player and the ultimate of the prologue (F-281, E-48), with the numbers of the
    /// official prologue: Lacrimosa charges 3.4 times as much, Skia the same and Fadia 3 times; the skills rest half the time.
    /// </summary>
    static async Task<IReadOnlyList<string>> StoryEffectFailuresAsync(GameDataManager data)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add("story effects: " + what); }
        var unknown = data.World.Quests.Values.SelectMany(q => q.Effects).Where(e => data.Kits.Of(e) is null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Expect(data.World.Quests.Values.Count(q => q.Effects.Count > 0) > 100 && unknown.SequenceEqual(["Buff_FT_RelivePlayer"]), $"effects of quests that Mint does not know: {string.Join(",", unknown)}");

        string path = Path.Combine(Path.GetTempPath(), $"mint-effects-{Guid.NewGuid():N}.json");
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        sink.Client.ReceiveBufferSize = 16 << 20;
        var lines = new List<string>();
        List<string> Lines() { lock (lines) return [.. lines]; } // see E-52
        try
        {
            var options = new WorldReplicationOptions { GameData = data, Database = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, starter: RewardSystem.DefaultStarter) };
            options.SetPlayerRoleId(1);
            options.SetPlayerUid("check");
            void Quests(params string[] ids) => options.Database.Update("check", p => p with { TutorialSkipped = false, Sandbox = false, Quests = [.. ids.Select(q => new PlayerQuest(q, [], 0))] });
            Quests("q100001");
            var server = new WorldServer(0, l => { lock (lines) lines.Add(l); }, options) { _udp = udp, _pawnLoadDelay = TimeSpan.Zero, EntryDelay = TimeSpan.FromMilliseconds(100) };
            var endpoint = (IPEndPoint)sink.Client.LocalEndPoint!;
            var control = new ControlSessionState(1, 1, 1, new byte[16]);
            server._connected[endpoint] = new byte[20];
            server._controlStates[endpoint] = control;
            await server.SendInitialReplicationAsync(endpoint, control, CancellationToken.None);
            if (!server._sessions.TryGetValue(endpoint, out var session)) { Expect(false, $"no entry: {string.Join(" | ", Lines().TakeLast(3))}"); return failures; }

            FormationPawnEntry Pawn() => session.FormationPawns.First(p => p.ActorGuid == session.ActivePawnGuid);
            KeyValuePair<ulong, AbilitySystem.State> Active() => session.Abilities.First(a => a.Value.Pawn == session.ActivePawnGuid);
            async Task Now(string who, string[] effects, params string[] quests)
            {
                Quests(quests);
                await server.FollowStoryAsync(session);
                for (int i = 0; i < 100 && !(Pawn().CharacterId == who && session.PartyGate.CurrentCount == 1); i++) await Task.Delay(20);
                await Task.Delay(50);
                Expect(Pawn().CharacterId == who, $"{quests[0]}: {Pawn().CharacterId} instead of {who}");
                var state = Active().Value;
                Expect(state.Story.SetEquals(effects) && effects.All(e => state.BuffOf(e) is not null), $"{quests[0]}: {string.Join(",", state.Story)}");
                Expect(session.Abilities.Values.Where(s => s.Pawn != session.ActivePawnGuid && session.FormationPawns.Any(p => p.ActorGuid == s.Pawn)).All(s => s.Story.Count == 0), $"{quests[0]}: effects on the others");
            }
            async Task<bool> Told(float energy)
            {
                var w = new BitWriter();
                w.WritePackedUInt32(AbilitySystem.EnergyHandle); w.WriteUInt32(BitConverter.SingleToUInt32Bits(energy));
                var r = new BitReader(w.ToRawBytes());
                string field = string.Concat(Enumerable.Range(0, w.Position).Select(_ => r.ReadBit() ? '1' : '0'));
                bool found = false;
                while (sink.Available > 0) found |= ReadBunch((await sink.ReceiveAsync()).Buffer) is { } bunch && bunch.Channel == Pawn().ChannelIndex && bunch.Payload.Contains(field);
                return found;
            }
            float Energy() => session.Energy.Of(Pawn().CharacterId, 1000);
            async Task<float> Hit(int attack)
            {
                float before = Energy();
                await server.AddEnergyAsync(session, [new CombatSystem.Hit(10, 100, 100, false, false, 1, new([2], 8, Pawn().CharacterId, null), new([1], 8, null, "enemy"), Attack: attack)]);
                return Energy() - before;
            }
            async Task Use(string ability, string cooldown)
            {
                var (component, state) = Active();
                int handle = Enumerable.Range(0, 200000).First(h => state.Ability(h)?.Name == ability);
                var w = new BitWriter();
                w.WriteBits(49, 6); w.WritePackedUInt32(53);
                w.WriteBit(true); w.WriteInt32(handle); w.WriteBit(true); w.WriteBit(true); w.WriteBit(true); w.WriteBit(false); w.WriteUInt16(7);
                await server.HandleAbilitiesAsync(session, component, AbilitySystem.ReadCalls(w.ToRawBytes(), 0, w.Position));
                Expect(Lines().Any(l => l.Contains($"{ability} used, cooldown {cooldown} s")), $"{ability}: {Lines().LastOrDefault(l => l.Contains(ability + " used"))}");
            }
            static bool Near(float a, float b) => Math.Abs(a - b) < 0.02f;
            string[] fast = ["Buff_ReduceCD_SLY_Infinity"];

            // E-143: what a character is born with, the conditions, and what those effects do when something happens.
            string[] Names(params int[] on) => [.. data.Kits.Born("1076", on, on.Length, ["GA_Mint_Passive_1"], "upgradestar_pack_fork_yuren_2", "Suit1", 4).Select(e => e.Name)];
            Expect(Names(1, 2, 4).SequenceEqual(["Buff_Shinku076_Level1", "Buff_Shinku076_Level2", "Buff_Shinku076_Level4", "Buff_Shinku076_Level3_extra", "Buff_Mint019_Passive1", "Buff_Fork_Bowen_1_2", "Buff_Equipment_Chaos2_4"]), $"born with {string.Join(",", Names(1, 2, 4))}");
            Expect(session.FormationPawns.All(p => options.GetBornEffects(p.CharacterId).All(e => session.Abilities.Values.First(s => s.Pawn == p.ActorGuid).BuffOf(e.Name) is not null)), "somebody lacks what it is born with");
            var (source, tester) = Active();
            var around = new Situation(true, "1072", false, (id, effect) => id == "1072" && effect == "X", "GE_Player_Jin_Melee1_Damage");
            foreach (var (need, met) in new[] { ("@playing", true), ("-@playing", false), ("@main=1072", true), ("@resting", true), ("@fight", false), ("@melee", true), ("@ultimate", false), ("1072+X", true), ("1072-X", false), ("+Nothing|@playing", true), ("?Con_Any", false) })
                Expect(MeetsAll(tester, [need], around) == met, "condition " + need);
            await server.GiveEffectAsync(session, source, tester, data.Kits.Of("Buff_Akane057_Passive3")!, 1, chained: true, 0);
            Expect(tester.BuffOf("Buff_Akane057_BattleState") is not null, "an effect does not begin another one");
            await server.RaiseAsync(session, "ENTER_BATTLE", null);
            Expect(tester.BuffOf("Buff_Akane057_BattleState") is null, "the beginning of a fight changes nothing");
            await server.RaiseAsync(session, "LEAVE_BATTLE", null);
            Expect(tester.BuffOf("Buff_Akane057_BattleState") is not null, "the end of a fight changes nothing");
            await server.RemoveEffectAsync(session, source, tester, "Buff_Akane057_Passive3", -1, timeOut: false, 0);

            // E-151: the tool of an action with a guest goes in the hand, and leaves it with the effect or with the action.
            foreach (string tool in HomeSystem.Tools)
                foreach (bool asked in new[] { true, false })
                {
                    ulong hand = session.ActivePawnGuid, own = session.Weapons.TryGetValue(hand, out var usual) ? usual.ActorGuid : 0;
                    await server.HandleEffectAsync(session, hand, AbilitySystem.ApplyEffectFn, new(tool, 0, 1));
                    ulong lent = session.Weapons.TryGetValue(hand, out var held) ? held.ActorGuid : 0;
                    Expect(session.RoomTool == (hand, tool) && lent != 0 && lent != own, $"{tool}: nothing in the hand");
                    if (asked) await server.HandleEffectAsync(session, hand, AbilitySystem.RemoveEffectFn, new(tool, 0, -1));
                    else await server.EndRoomPairAsync(session, hand);
                    Expect(session.RoomTool is null && tester.BuffOf(tool) is null && session.Weapons.TryGetValue(hand, out var back) && back.ActorGuid != lent, $"{tool}: stays in the hand ({asked})");
                    tester.Served.TryRemove(tool, out _);
                }

            // The effects are there from the entry, without any change of quest.
            Expect(Active().Value.Story.SetEquals([.. fast, "Buff_AddEnergy_SLY_Infinity_lacrimosa", "Buff_CantUseSkill_SLY_Infinity", "Buff_CantUseUltraSkill_SLY_Infinity"]), $"on entry: {string.Join(",", Active().Value.Story)}");
            await Now("1004", [.. fast, "Buff_AddEnergy_SLY_Infinity_lacrimosa"], "q100002");
            Expect(Active().Value.BuffOf("Buff_CantUseUltraSkill_SLY_Infinity") is null, "the ultimate is still forbidden");
            float gained = await Hit(834);
            Expect(Near(gained, 21.76f), $"skill of Lacrimosa: {gained}"); // official: 78.309 -> 100.069

            await Now("1008", [.. fast, "Buff_AddEnergy_SLY_Infinity_skia"], "q100003");
            var before = Active().Value;
            await Now("1008", [.. fast, "Buff_AddEnergy_SLY_Infinity_skia"], "q100004");
            Expect(ReferenceEquals(before, Active().Value), "Skia stays");
            gained = await Hit(1628) + await Hit(595) + await Hit(595);
            Expect(Near(gained, 10.25f), $"attacks of Skia: {gained}"); // official: 32.906 -> 43.156
            Expect(!await Told(Energy()), "the client adds its own part");
            await Use("GA_Skia_Skill", 7.5f.ToString()); // official
            // The client asks for the energy of the ultimate; it has to be told even when Mint counts it full.
            for (int i = 0; i < 2; i++)
            {
                await Told(0);
                await server.HandleEffectAsync(session, Pawn().ActorGuid, AbilitySystem.ApplyEffectFn, new("Buff_UltraSkillEnergyAdd_SLY", 0, 1));
                Expect(Energy() == 100 && await Told(100), $"ultimate filled: {Energy()}");
            }
            await Use("GA_Skia_UltraSkill", 7.5f.ToString());
            Expect(Energy() == 0, $"ultimate spent: {Energy()}");
            session.Energy.Load([KeyValuePair.Create("1008", 99f)]);
            await Told(0);
            await Hit(595);
            Expect(await Told(100), "the client is told that the ultimate is ready");

            await Now("1039", [.. fast, "Buff_AddEnergy_SLY_Infinity"], "q100005");
            gained = await Hit(1149);
            Expect(Near(gained, 2.707f * 3), $"attack of Fadia: {gained}"); // official: 111.609 in 15 attacks
            // The end: the own character, without them; and the healing that lasts three seconds, only once.
            await Now(session.Roster.First(c => c.CharacterId is not ("1004" or "1008" or "1039")).CharacterId, [], "q100008");
            await Now(Pawn().CharacterId, [], "q110001_0");
            Expect(Active().Value.BuffOf("Buff_HealAll_SLY") is not null, "healing when the quest begins");
            await server.HandleEffectAsync(session, Pawn().ActorGuid, AbilitySystem.RemoveEffectFn, new("Buff_HealAll_SLY", 0, -1));
            await server.FollowStoryAsync(session);
            Expect(Active().Value.BuffOf("Buff_HealAll_SLY") is null, "healing twice");
            session.EffectQuests = null;
            await server.FitStoryEffectsAsync(session);
            Expect(Active().Value.BuffOf("Buff_HealAll_SLY") is null, "healing on entry");
            Expect(!QuestSystem.Effects(data, options.GetPlayerProfile()! with { Quests = [new PlayerQuest("q110702", [], 0)] }, QuestSystem.BigWorld).Any() &&
                QuestSystem.Effects(data, options.GetPlayerProfile()! with { Quests = [new PlayerQuest("q110702", [], 0)] }, "DLC_WuChao").Count() == 1, "the team is only fixed inside the nest");
            lock (lines) foreach (string line in lines.Where(l => l.Contains("Exception"))) Expect(false, line);
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
        return failures;
    }
}
