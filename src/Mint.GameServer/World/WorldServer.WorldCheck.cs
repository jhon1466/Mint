using System.Net;
using System.Net.Sockets;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Gate;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

public sealed partial class WorldServer
{
    /// <summary>Offline check of the story in a session: objectives by request, spawns, kills, timers and lent characters.</summary>
    internal static async Task<bool> RunStorySessionAsync(GameDataManager data, Action<string> log)
    {
        string path = Path.Combine(Path.GetTempPath(), $"mint-story-{Guid.NewGuid():N}.json");
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        try
        {
            var db = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, skipTutorialForNewPlayers: false, starter: RewardSystem.DefaultStarter);
            var options = new WorldReplicationOptions { GameData = data, Database = db };
            options.SetPlayerUid("check");
            options.GetPlayerProfile();
            db.Update("check", p => QuestSystem.BeginStory(data, p));
            var lines = new List<string>();
            List<string> Lines() { lock (lines) return [.. lines]; } // pawns load in the background and write here too (E-52)
            var server = new WorldServer(0, l => { lock (lines) lines.Add(l); }, options) { _udp = udp, _pawnLoadDelay = TimeSpan.FromMilliseconds(5) };
            var session = new WorldSession((IPEndPoint)sink.Client.LocalEndPoint!, new ControlSessionState(1, 1, 1, new byte[16]), 1)
            {
                Roster = options.GetOwnedCharacters(), Formations = options.GetFormations(), Trial = options.GetTrial(), ActivePawnGuid = 6,
                FormationPawns = [new(5, 6, "1004", 1, 1)],
            };
            PlayerProfile Player() => options.GetPlayerProfile()!;
            var router = new WorldRpcRouter(l => { lock (lines) lines.Add(l); }, onRequest: server.HandleRequestAsync);
            var sequences = new Dictionary<int, int>();
            async Task Call(int channel, int function, Action<RpcWriter> args)
            {
                int sequence = sequences[channel] = sequences.GetValueOrDefault(channel) + 1;
                await router.DispatchPacketAsync(session, ClientRpcCheck.BuildRequest(channel, sequence, function,
                    channel == 3 ? CharacterSystem.PlayerControllerFunctionCount : CharacterSystem.PlayerStateFunctionCount, args));
                while (sink.Available > 0) Expect((await sink.ReceiveAsync()).Buffer.Length <= 1200, "packet size");
            }
            // The answers wait until the login sequence ends, and then go out together.
            var hiding = new WorldRpcRouter(_ => { }, onLevels: server.AnswerLevelsAsync);
            for (int i = 1; i <= 40; i++)
                await hiding.DispatchPacketAsync(session, ClientRpcCheck.BuildLevelRequest($"/Game/Maps/Check/_Generated_/{new string('A', 50)}{i}", false, 1, 500 + i));
            await Task.Delay(20);
            Expect(sink.Available == 0, "level answers wait for the login");
            session.InitialSyncComplete = true;
            await server.AnswerLevelsAsync(session, []);
            await Task.Delay(50);
            int answers = 0;
            while (sink.Available > 0) { Expect((await sink.ReceiveAsync()).Buffer.Length <= 1200, "level answer size"); answers++; }
            Expect(answers is > 0 and <= 10, $"40 level answers in {answers} packets");
            byte[] enemy = Guid.NewGuid().ToByteArray();
            Action<RpcWriter> Hit(float damage, float current, bool lethal, string? own = null, string author = "1051", int attack = 0, int? helper = null, float max = 500) => rpc =>
            {
                var w = rpc.Raw;
                void Float(float v) { w.WriteByte(12); w.WriteInt32(4); w.WriteUInt32(BitConverter.SingleToUInt32Bits(v)); }
                w.WriteBit(true); w.WriteInt32(1); w.WriteByte(31); w.WriteInt32(4); w.WriteInt32(0);
                w.WriteBit(true); w.WriteUInt16(1); w.WriteByte(8);
                w.WriteInt32(10); w.WriteByte(17); w.WriteInt32(24); w.WriteBytes(new byte[24]);
                Float(damage); Float(current); Float(max); Float(0); Float(0); Float(damage);
                w.WriteByte(8); w.WriteInt32(1); w.WriteByte((byte)(lethal ? 1 : 0));
                for (int i = 0; i < 2; i++) { w.WriteByte(1); w.WriteInt32(4); w.WriteInt32(1); }
                w.WriteInt32(0); w.WriteUInt64(7);
                w.WriteBit(true); w.WriteBits(0, 2); RpcWriter.RawName(w, author);
                if (own is not null) { w.WriteBit(true); w.WriteBits(0, 2); RpcWriter.RawName(w, own); return; }
                w.WriteBit(false); w.WriteBit(helper is not null); w.WriteBit(false); w.WriteBytes(enemy); w.WriteBytes(new byte[12]);
                if (helper is { } number) w.WriteInt32(number);
                if (attack != 0) { w.WriteBits(4, 4); w.WriteInt32(attack); w.WriteBits(0, 16); }
            };
            int kills = 0, timers = 0;
            for (int step = 0; step < 400; step++)
            {
                var active = Player().Quests!.Select(q => data.World.Quests[q.QuestId]).First(q => q.Main);
                if (active.Id == "q110014" || active.Id == "q110015") break;
                var saved = Player().Quests!.First(q => q.QuestId == active.Id);
                var objective = active.Objectives.First(o => saved.Progress.GetValueOrDefault(o.Id) < o.Amount);
                if (objective.Type == "KILL")
                {
                    kills++;
                    await Call(4, CombatSystem.ValidateSpawnFn, w => { w.Raw.WriteBit(true); w.Raw.WriteBytes(enemy); });
                    await Call(3, CombatSystem.HitFn, Hit(400, 500, false));
                    await Call(3, CombatSystem.HitFn, Hit(400, 100, false));
                    // A helper called by that enemy falls: it has its own health and the quest does not move (F-221).
                    await Call(3, CombatSystem.HitFn, Hit(500, 500, false, helper: 1));
                    await Call(3, CombatSystem.HitFn, Hit(1, 1, true, helper: 1));
                    Expect(Lines().Any(l => l.Contains("1 of them helpers")), "helper defeated");
                    Expect(Player().Quests!.Any(q => q.QuestId == active.Id && q.Progress.GetValueOrDefault(objective.Id) == saved.Progress.GetValueOrDefault(objective.Id)), "enemy at 1 HP does not count yet");
                    await Call(3, CombatSystem.HitFn, Hit(1, 1, true));
                    await Call(3, CombatSystem.HitFn, Hit(1, 1, true)); // already dead
                }
                else if (objective.Type == "CONVOY")
                {
                    timers++; // the real timer is running too; the check does not wait for it
                    await server.ApplyAsync(session, "timer", p => QuestSystem.Report(data, p, "CONVOY", objective.Amount, Random.Shared, active.Id));
                }
                else await Call(4, QuestSystem.UpdateProgressFn, w => w.Name(active.Id).Name(objective.Id).Int32(objective.Amount).Bool(true));
                if (Player().Quests!.FirstOrDefault(q => q.QuestId == active.Id) is { } same && same.Progress.GetValueOrDefault(objective.Id) == saved.Progress.GetValueOrDefault(objective.Id))
                {
                    Expect(false, $"{active.Id}/{objective.Id} {objective.Type} does not advance: {Lines().Last()}");
                    break;
                }
            }
            for (int i = 0; i < 100 && !session.FormationPawns.Select(p => p.CharacterId).SequenceEqual(["1051", "1019"]); i++) await Task.Delay(20);
            Expect(session.Trial is null, "lent characters returned");
            Expect(session.FormationPawns.Select(p => p.CharacterId).SequenceEqual(["1051", "1019"]), $"party in the world: {string.Join(",", session.FormationPawns.Select(p => p.CharacterId))}");
            Expect(session.FormationPawns.Any(p => p.ActorGuid == session.ActivePawnGuid), "controlled pawn exists");
            Expect(kills > 0 && timers > 0, $"kills {kills}, timers {timers}");
            // MANISH: four lent characters instead of the own team, and back again (F-218).
            async Task Team(string what, string[] expected, int level)
            {
                await server.FollowStoryAsync(session);
                for (int i = 0; i < 100 && !(session.FormationPawns.Select(p => p.CharacterId).SequenceEqual(expected) && session.PartyGate.CurrentCount == 1); i++) await Task.Delay(20);
                await Task.Delay(50);
                Expect(session.FormationPawns.Select(p => p.CharacterId).SequenceEqual(expected) && session.Party.SequenceEqual(expected), $"{what}: {string.Join(",", session.FormationPawns.Select(p => p.CharacterId))}");
                Expect(options.GetCharacterProgress("1051").Level == level, $"{what}: level {options.GetCharacterProgress("1051").Level}");
                Expect(session.FormationPawns.Any(p => p.ActorGuid == session.ActivePawnGuid), $"{what}: controlled pawn exists");
                while (sink.Available > 0) Expect((await sink.ReceiveAsync()).Buffer.Length <= 1200, "packet size");
            }
            var doing = Player().Quests;
            int ownLevel = Player().Characters!.First(c => c.CharacterId == "1051").Level;
            db.Update("check", p => p with { Quests = [new PlayerQuest("q110083", [], 0)] });
            await Team("lent team", ["1051", "1003", "1010", "1033"], 15);
            // Official blows: what an enemy and a character lose in a story fight (F-337). The number shown is that of the client.
            CombatSystem.Result? Fight(CombatSystem.Battle fight, float shown, float max, int with, bool own, string[] quests, bool dungeon = false)
            {
                var (mine, foe) = (new CombatSystem.NetCharacter([1], 8, "1051", null), new CombatSystem.NetCharacter([2], 8, null, "E2"));
                var blow = new CombatSystem.Hit(shown, max, max, false, false, 9, own ? foe : mine, own ? mine : foe, false, with);
                return fight.Apply(blow, CombatSystem.StoryLoss(data.Balance, blow, fight.MaxOf(blow.Source), quests, dungeon), 0);
            }
            foreach (var (shown, max, with, own, quest, loss) in new (float, float, int, bool, string, float)[]
            {
                (5, 2_400_000, 1759, false, "q110300", 1680), (25, 2_000_000, 269, false, "q110088", 9000), (8, 2_000_000, 2723, false, "", 2830), (4, 2_000_000, 275, false, "", 1700),
                (54, 2798, 402, true, "q110083", 74), (54, 2883, 402, true, "q110083", 76), (63, 2883, 403, true, "q110083", 89), (77, 2798, 401, true, "q110083", 106), (63, 2650, 403, true, "q110083", 82),
            })
                Expect(Fight(new(), shown, max, with, own, [quest]) is { } struckBy && MathF.Abs(max - struckBy.Health - loss) < 0.6f && struckBy.Shown == (own ? (int)loss : (int)shown),
                    $"story blow of attack {with} on {max}: {max - (Fight(new(), shown, max, with, own, [quest])?.Health ?? 0)} instead of {loss}");
            Expect(Fight(new(), 500, 171_167, 1759, false, []) is { Health: 170_667 } && Fight(new(), 500, 100_000, 1759, false, [], true) is { Health: 99_500 }, "bosses of dungeons lose what the client says");
            Expect(Fight(new(), 40, 1000, 402, true, []) is { Health: 960 }, "ordinary enemies hit as the client says");
            // The quest before MANISH ends with a transfer and with the lent team (E-61): the order is for who stays in control.
            async Task Moved(string what, string playing, string id, Func<PlayerProfile, PlayerProfile> change, string[] expected)
            {
                lock (lines) lines.Clear();
                Expect(data.World.Transfers.TryGetValue(id, out var point), $"{what}: {id} is in the tables");
                if (point is null) return;
                var control = session.FormationPawns.First(p => p.CharacterId == playing); // one that leaves with the change
                await CharacterSystem.HandleSwitchCharacterAsync(udp, session, control.Solt, control.Serial, playing, () => 0, _ => { }, CancellationToken.None);
                ulong old = session.ActivePawnGuid;
                session.StateComponents.Clear();
                await server.ApplyAsync(session, "check", p => new Outcome(change(p), what, [new TransferOrder(id, 0, point with { Level = QuestSystem.BigWorld })]));
                for (int i = 0; i < 150 && !Lines().Any(l => l.Contains("sent to " + id)) | session.PartyGate.CurrentCount == 0; i++) await Task.Delay(20);
                Expect(session.FormationPawns.Select(p => p.CharacterId).SequenceEqual(expected), $"{what}: {string.Join(",", session.FormationPawns.Select(p => p.CharacterId))}");
                var told = Lines();
                Expect(told.Count(l => l.Contains("sent to " + id)) == 1, $"{what}: one order");
                Expect(session.ActivePawnGuid != old && session.StateComponents.Keys.SequenceEqual([session.ActivePawnGuid]), $"{what}: the order went to {string.Join(",", session.StateComponents.Keys)}, in control {session.ActivePawnGuid}, before {old}");
                Expect(told.FindIndex(l => l.Contains("switched character")) < told.FindIndex(l => l.Contains("sent to " + id)), $"{what}: the order came before the change of team");
                while (sink.Available > 0) await sink.ReceiveAsync();
            }
            db.Update("check", p => p with { Quests = doing });
            await Team("own team back", ["1051", "1019"], ownLevel);
            await Moved("into MANISH", "1019", "HMLoading_q110081", p => p with { Quests = [new PlayerQuest("q110083", [], 0)] }, ["1051", "1003", "1010", "1033"]);
            await Moved("out of MANISH", "1003", "HM08_test", p => p with { Quests = doing }, ["1051", "1019"]);
            // A character that was lent and given back is told again when the player wins it, with the same serial.
            // The server writes it down in the background, after the new team is in place.
            bool GivenBack() { lock (session.StoryLock) return session.Returned.Contains("1010"); }
            for (int i = 0; i < 1500 && !GivenBack(); i++) await Task.Delay(20);
            Expect(GivenBack(), "1010 was given back");
            uint place = session.SerialOf("1010");
            await server.WelcomeCharactersAsync(session, Player() with { Characters = [.. Player().Characters!, new PlayerCharacter("1010")] });
            Expect(Lines().Last(l => l.Contains("new characters")).EndsWith("1010") && !session.Returned.Contains("1010") && session.SerialOf("1010") == place, "1010 won after it was lent");
            // Many tasks adding characters at the same time lose none.
            var everyone = data.Characters.Values.Take(40).ToList();
            await Task.WhenAll(everyone.Select(c => Task.Run(() => session.Meet([c]))));
            Expect(everyone.All(c => session.Roster.Count(r => r.CharacterId == c.CharacterId) == 1), "characters lost in the roster");
            while (sink.Available > 0) await sink.ReceiveAsync();
            Expect(Lines().All(l => !l.Contains("failed") && !l.Contains("not understood")), Lines().FirstOrDefault(l => l.Contains("failed") || l.Contains("not understood")) ?? "");
            await Call(3, TutorialSystem.RequestTransferFn, w => w.Name("CR_Battle_End").Raw.WriteBit(false));
            await Call(3, TutorialSystem.RequestTransferFn, w => { w.Name("q110002"); w.Raw.WriteBit(true); w.Raw.WriteBits(4, 3); });
            Expect(Lines().Count(l => l.Contains("sent to CR_Battle_End (3920.0") || l.Contains("sent to q110002 (3688.3")) == 2, "transfers sent");
            Expect(session.StateComponents.Count == 1, "one state component per pawn");
            // The studio door: order, account on the other map, and the change on the gate. Then its way out, which has no order.
            var travelled = new List<string>();
            options.ChangeMap = (_, _) => { lock (travelled) travelled.Add(options.EntryMap); return Task.CompletedTask; };
            await Call(3, TutorialSystem.RequestTransferFn, w => w.Name("DLC_FilmOrbit_Entrance").Raw.WriteBit(false));
            await Task.Delay(400);
            Expect(travelled is ["DLC_FilmOrbit_map_WP"] && Player().Map == "DLC_FilmOrbit_map_WP" && Player().Transform.StartsWith("18454.926", StringComparison.Ordinal) &&
                Lines().Any(l => l.Contains("sent to DLC_FilmOrbit_Entrance")), $"studio door: {string.Join(",", travelled)} {Player().Map} {Player().Transform}");
            string film = "DLC_FilmOrbit_FlimWorld_1_new", filmLayer = data.World.LayerNames[film];
            await server.SendOutgoingAsync(session, [QuestSystem.Layer(filmLayer, QuestSystem.LayerActive)], CancellationToken.None);
            Expect(session.Layers.ContainsKey(filmLayer), "film layer on");
            await Call(4, TutorialSystem.UnloadLayerFn, w => w.Actor($"/Game/Maps/Map_DLC/DLC_FilmOrbit/{film}", film).Bool(false));
            Expect(!session.Layers.ContainsKey(filmLayer), "film layer taken away");
            // The void of the second film (game of 27/12, 23:25): back to the start of its quests, not to the studio.
            Action<RpcWriter> Box(string actor) => w => w.Actor("/Game/Maps/Cell", "DLC_FilmOrbit_map_WP", "PersistentLevel", actor);
            const string Void = "HTFallingTriggerBox_UAID_08BFB8415DE48BEA01_1077237857";
            var story = Player();
            (double X, double Y, double Z) falling = (17900, -30500, 1000);
            string? Back(PlayerProfile p, (double X, double Y, double Z) at) => FallingSystem.Start(data, p, "DLC_FilmOrbit_map_WP", at)?.Transform;
            PlayerProfile Doing(string quest, params string[] done) => story with { Quests = [new PlayerQuest(quest, new Dictionary<string, int>())], CompletedQuests = [.. done], TutorialSkipped = false };
            Expect(Back(Doing("q110070_f2_6", "q110070_f2_1"), falling)?.StartsWith("17326.79", StringComparison.Ordinal) == true, $"second film: {Back(Doing("q110070_f2_6", "q110070_f2_1"), falling)}");
            Expect(Back(Doing("q110070_f1_3", "q110070_f1_1"), (20400, -20000, -900))?.StartsWith("20446.79", StringComparison.Ordinal) == true, "first film");
            Expect(Back(Doing("q110070_f3_1", "q110070_f3_0"), (10800, -18000, -900))?.StartsWith("10846.788", StringComparison.Ordinal) == true, "third film: the nearest of two");
            Expect(Back(Doing("q110083"), (39000, -2600, 12500))?.StartsWith("38925.812", StringComparison.Ordinal) == true, "last fight");
            Expect(Back(Doing("q110071"), falling)?.StartsWith("18576.633", StringComparison.Ordinal) == true, "studio outside the films");
            db.Update("check", p => p with { Quests = [new PlayerQuest("q110070_f2_6", new Dictionary<string, int>())], CompletedQuests = [.. p.CompletedQuests ?? [], "q110070_f2_1"] });
            session.Reported(falling); session.Reported(falling);
            await Call(4, FallingSystem.BoxFn, Box(Void));
            Expect(Player().Map == "DLC_FilmOrbit_map_WP" && Player().Transform.StartsWith("17326.790000,-27721.559", StringComparison.Ordinal) && Lines().Any(l => l.Contains("sent to FallingBoxTransferData (17326.79")),
                $"out of the void: {Player().Transform} {Lines().Last()}");
            await Call(4, FallingSystem.BoxFn, Box("HTFallingTriggerBox_nobody"));
            Expect(Lines().Count(l => l.Contains("sent to FallingBoxTransferData")) == 2, "a void that the tables do not know has a way out too");
            await Call(3, FallingSystem.NearStartFn, w => { w.Raw.WriteBit(true); w.Raw.WriteBits(1, 3); });
            Expect(Lines().Count(l => l.Contains("sent to FallingBoxTransferData")) == 3, "back to the start on request");
            foreach (var (map, starts) in data.StartPoints)
                foreach (var (name, box) in starts.Boxes)
                    Expect(box.Restart is null || data.World.Transfers.ContainsKey(box.Restart) || box.Restart.StartsWith("PUKA_SafeTransfer", StringComparison.Ordinal), $"{map} {name}: {box.Restart}");
            db.Update("check", p => p with { Quests = story.Quests, CompletedQuests = story.CompletedQuests });
            // An enemy that comes back under the same identifier (F-214) and the last hit repeated.
            var battle = new CombatSystem.Battle();
            var me = new CombatSystem.NetCharacter([1], 8, "1019", null);
            var foe = new CombatSystem.NetCharacter([2], 8, null, "E1");
            CombatSystem.Result? Smite(float damage, float current, long now, bool lethal = false) => battle.Apply(new(damage, current, 1000, lethal, false, 1, me, foe), null, now);
            Expect(Smite(400, 1000, 0) is { Health: 600 } && Smite(700, 1000, 100) is { Health: 1, DeadState: 1 } && Smite(1, 1, 200, true) is { DeadState: 2 }, "enemy defeated");
            Expect(Smite(1, 1, 300, true) is null && Smite(1, 1, 5000, true) is null && Smite(50, 1000, 400) is null, "a dead enemy takes no more hits");
            Expect(Smite(100, 1000, 6000) is { Health: 900 }, "the enemy that comes back takes damage");
            // The helpers of a boss carry its identifier and their number (F-221): each one has its own health and only the boss counts.
            void HelperBlow(BitWriter w, int? helper, bool byHelper)
            {
                void Wrap(params (byte Type, byte[] Data)[] values)
                {
                    w.WriteInt32(values.Length);
                    foreach (var (type, value) in values) { w.WriteByte(type); w.WriteInt32(value.Length); w.WriteBytes(value); }
                }
                void Foe()
                {
                    w.WriteBit(false); w.WriteBit(helper is not null); w.WriteBit(false);
                    w.WriteBytes(Enumerable.Repeat((byte)0x4D, 16).ToArray()); w.WriteBytes(new byte[12]);
                    if (helper is { } number) w.WriteInt32(number);
                }
                void Mine() { w.WriteBit(true); w.WriteBits(0, 2); w.WriteBit(false); w.WriteInt32(5); w.WriteBytes("1051\0"u8.ToArray()); w.WriteInt32(0); }
                (byte, byte[]) Real(float v) => (12, BitConverter.GetBytes(v));
                w.WriteBit(true);
                Wrap((31, new byte[4]), (13, BitConverter.GetBytes(1.5)));
                w.WriteBit(true); w.WriteUInt16(1); w.WriteByte(8);
                Wrap((17, new byte[24]), Real(100), Real(50_000), Real(50_000), (13, new byte[8]), Real(0), Real(1), (8, [0]), (1, [0]), (1, [0]), Real(0));
                Wrap();
                w.WriteUInt64(9);
                if (byHelper) { Foe(); Mine(); } else { Mine(); Foe(); }
                w.WriteBits(0b0100, 4); w.WriteInt32(1759); w.WriteBits(0, 40);
            }
            var party = new CombatSystem.Battle();
            foreach (var (helper, byHelper) in new (int?, bool)[] { (null, false), (0, false), (1, false), (1, true) })
            {
                var blow = new BitWriter(); HelperBlow(blow, helper, byHelper);
                var (at, struck) = CombatSystem.ReadHits(new BitReader(blow.ToRawBytes()), blow.Position);
                Expect(struck is [{ Attack: 1759, Max: 50_000 }], $"hit of helper {helper}, {byHelper}: {struck.Count}");
                if (struck.Count == 0) continue;
                var foeOf = byHelper ? struck[0].Source : struck[0].Target;
                Expect(foeOf.Bits == 227 + (helper is null ? 0 : 32) && foeOf.Summoned == (helper is not null), $"identifier of helper {helper}: {foeOf.Bits} bits");
                if (!byHelper) Expect(party.Apply(struck[0], null, 0) is { Health: 49_900 }, $"health of helper {helper} is its own");
            }
            // Call for help of a boss: accepted with its number.
            void Help(RpcWriter w, long request) { w.Raw.WriteBit(true); w.Raw.WriteBits(0, 3); w.Raw.WriteBytes(new byte[28]); w.Actor("/Game/Blueprints/Character", "Helper_C").Int32(1).Int64(request); }
            var ask = new BitWriter(); Help(new RpcWriter(ask), 77);
            var reply = CombatSystem.Summon(3, CombatSystem.SummonFn, new RpcReader(new BitReader(ask.ToRawBytes()), ask.Position));
            var said = new BitWriter(); if (reply is [ControllerRpc { Function: CombatSystem.SummonDoneFn } done]) done.Args(new RpcWriter(said));
            var heard = new RpcReader(new BitReader(said.ToRawBytes()), said.Position);
            Expect(said.Position == 98 && heard.Int64() == 77 && heard.Int32() == -1, "help accepted");
            // Perfect dodge: the report of the pawn gets the effect, once, and it ends by itself.
            foreach (var p in session.FormationPawns) session.Abilities.TryAdd(p.ActorGuid + 900, new AbilitySystem.State(p.CharacterId, p.ActorGuid, 1, [new("GA_Mint019_PerfectEvade", 9, 700)]));
            var fighter = session.FormationPawns[0];
            session.Stamina.Spend(StaminaSystem.DodgeCost, server.FightMs(session));
            float tired = session.Stamina.Current;
            await router.DispatchPacketAsync(session, ClientRpcCheck.BuildRequest(fighter.ChannelIndex, sequences[fighter.ChannelIndex] = sequences.GetValueOrDefault(fighter.ChannelIndex) + 1, AbilitySystem.PerfectDodgeFn, CharacterSystem.PawnFunctionCount, w => w.Raw.WriteBit(true)));
            var dodger = session.Abilities.Values.First(a => a.Pawn == fighter.ActorGuid);
            Expect(Lines().Any(l => l.Contains("perfect dodge of ")) && session.Stamina.Current >= tired + StaminaSystem.DodgeCost - 0.01f, $"perfect dodge: {tired} -> {session.Stamina.Current}");
            Expect(dodger.End(AbilitySystem.PerfectDodge) is not null && dodger.End(AbilitySystem.PerfectDodge) is null, "the perfect dodge ends once");
            foreach (string failure in FightFailures(data)) failures.Add(failure);
            // The same through the router: stop the fight, draw a weapon, unbalance an enemy.
            Action<RpcWriter> Raw(string hex, int bits) => w => w.Raw.WriteBitsFrom(Convert.FromHexString(hex), bits);
            async Task<int> OfPawn(int function, Action<RpcWriter> args)
            {
                await router.DispatchPacketAsync(session, ClientRpcCheck.BuildRequest(fighter.ChannelIndex, sequences[fighter.ChannelIndex] = sequences.GetValueOrDefault(fighter.ChannelIndex) + 1, function, CharacterSystem.PawnFunctionCount, args));
                await Task.Delay(15);
                int sent = 0;
                while (sink.Available > 0) { await sink.ReceiveAsync(); sent++; }
                return sent;
            }
            await Call(3, HybridClock.PauseFn, Raw("050000000208000000020000000C08000000060000000000", 177));
            long stopped = server.FightMs(session);
            session.Stamina.Spend(StaminaSystem.DodgeCost, stopped);
            float still = session.Stamina.Current;
            await Task.Delay(600);
            Expect(server.FightMs(session) == stopped && session.Stamina.Tick(server.FightMs(session)).Value == still, "the fight stops with the game");
            await Call(3, HybridClock.PauseFn, Raw("050000000208000000000000000C08000000060000000000", 177));
            await Task.Delay(500);
            Expect(server.FightMs(session) >= stopped + 400 && session.Stamina.Tick(server.FightMs(session)).Value > still, "the fight goes on");
            session.Weapons.Clear();
            await server.OpenWeaponAsync(session, fighter, CancellationToken.None);
            Expect(session.Weapons.ContainsKey(fighter.ActorGuid) && await OfPawn(WeaponSystem.CheckEquipFn, w => w.Raw.WriteBits(7, 3)) == 3, "weapon opened and drawn");
            Expect(await OfPawn(WeaponSystem.TimeDilationFn, Raw("15AE4778D6", 39)) == 1, "weapon follows the time of its owner");
            await server.CloseWeaponAsync(session, fighter, CancellationToken.None);
            Expect(session.Weapons.IsEmpty && await OfPawn(WeaponSystem.CheckEquipFn, w => w.Raw.WriteBits(7, 3)) == 1, "weapon leaves with its owner");
            // The menu of the game leaves without naming a place (same game, 23:25:45).
            await Call(4, TutorialSystem.ExitLevelFn, w => w.Name("None").Raw.WriteBit(false));
            await Task.Delay(400);
            Expect(travelled is [_, QuestSystem.BigWorld] && Player().Map is null && Player().Transform.StartsWith("-79408.02", StringComparison.Ordinal), $"studio exit: {string.Join(",", travelled)} {Player().Transform}");
            var empty = new BitWriter();
            empty.WriteBit(true);
            WriteDataLayerInitRpcMessage(empty, 0, [], 43);
            Expect(empty.Position == 153 && Convert.ToHexString(empty.ToRawBytes()) == "0300020800000000000000000000005600000000", $"official layer start without layers: {Convert.ToHexString(empty.ToRawBytes())}");
            await Call(4, TutorialSystem.GuideDoneFn, w => w.Name("Guide10001"));
            await Call(4, TutorialSystem.AddGuideFn, w => w.Name("Guide10003"));
            await Call(4, TutorialSystem.SetGaitFn, w => { w.Raw.WriteBit(true); w.Raw.WriteBits(3, 3); w.Raw.WriteBits(0, 3); });
            await Call(4, TutorialSystem.NamingFn, w => w.Text("Peña"));
            Expect(Player() is { Name: "Peña", FinishedGuides: ["Guide10001"] }, $"name and guides stored: {Player().Name}");
            await Call(4, TutorialSystem.NamingFn, w => w.Text(""));
            Expect(Player().Name == "Peña", "empty name refused");
            // Hits on the player's characters: they add up although the client still reports the old health, and stop at 1.
            async Task<int> Packets(Func<Task> action)
            {
                while (sink.Available > 0) await sink.ReceiveAsync();
                await action();
                await Task.Delay(30);
                int count = 0;
                while (sink.Available > 0) { await sink.ReceiveAsync(); count++; }
                return count;
            }
            session.PawnSubobjects[session.FormationPawns.First(p => p.CharacterId == "1051").ActorGuid] = (9000, 9002, 9004); // set by the login, which this check skips
            var ownHit = ClientRpcCheck.BuildRequest(3, sequences[3] += 1, CombatSystem.HitFn, CharacterSystem.PlayerControllerFunctionCount, Hit(40, 500, false, "1051"));
            int replies = await Packets(() => router.DispatchPacketAsync(session, ownHit));
            Expect(replies == 2, $"hit on an own character: answer and health, {replies} packets");
            Expect(session.Battle.HealthOf("1051", 500) == 460, $"health after a hit {session.Battle.HealthOf("1051", 500)}");
            await Call(3, CombatSystem.HitFn, Hit(40, 500, false, "1051"));
            Expect(session.Battle.HealthOf("1051", 500) == 420, "two hits in a row add up");
            await Call(3, CombatSystem.HitFn, Hit(5000, 420, false, "1051"));
            Expect(session.Battle.HealthOf("1051", 500) == 1, "own character stops at 1");
            // Reaching a teleport point (RPC 853, type 7) heals: who, and the health of each one. Bits of the capture of 11:07.
            var voice = new BitWriter();
            HealVoice(["1019", "1036"]).Args(new RpcWriter(voice));
            Expect(voice.Position == 228 && Convert.ToHexString(voice.ToRawBytes()).StartsWith("050014000000C4C0C4E4000000000028000000888199B10100000000", StringComparison.Ordinal), $"healed characters {voice.Position} {Convert.ToHexString(voice.ToRawBytes())}");
            Task Send(int function, Action<RpcWriter> args) => router.DispatchPacketAsync(session,
                ClientRpcCheck.BuildRequest(4, sequences[4] = sequences.GetValueOrDefault(4) + 1, function, CharacterSystem.PlayerStateFunctionCount, args));
            void Arrived(RpcWriter w) => w.Int32(7).Wrappers(Wrapper.Name("MapTransfer_00101"));
            replies = await Packets(() => Send(RestFn, Arrived));
            Expect(replies == 2 && session.Battle.HealthOf("1051", 500) == 500, $"health at a teleport point: {replies} packets, {session.Battle.HealthOf("1051", 500)}");
            replies = await Packets(() => Send(RestFn, Arrived));
            Expect(replies == 0, $"nobody to heal: {replies} packets");
            // E-144: nobody is full, or the client would let nobody eat.
            Expect(PanelFields(options.GetCharacterStats("1051"), 1, 1).Any(f => f.Handle == 21 && Written(f.WritePayload) == 0), "the characters are full of food");
            uint Written(Action<BitWriter> write) { var w = new BitWriter(); write(w); return new BitReader(w.ToRawBytes()).ReadUInt32(); }
            // Food, a costume of the park and a portrait, asked from the bag (E-89).
            uint Bag(string id, long amount = 1)
            {
                options.Database!.Update(options.PlayerUid!, p => RewardSystem.Apply(data, p, [new(id, amount)]));
                return Player().Items!.First(i => i.ItemId == id).Serial;
            }
            Task UseItem(uint serial) => Send(QuickBarSystem.UseFn, w => w.ItemId(InventorySystem.StackSolt, serial).Int64(1).Wrappers());
            float whole = options.GetCharacterStats("1051").Hp;
            uint snack = Bag("Food_004", 2);
            await UseItem(snack);
            Expect(Player().Items!.First(i => i.Serial == snack).Amount == 2, "food is not wasted on somebody who is not hurt");
            session.Battle.SetHealth("1051", 1, whole);
            await UseItem(snack);
            for (int i = 0; i < 50 && session.Battle.HealthOf("1051", whole) <= 1; i++) await Task.Delay(20);
            Expect(Math.Abs(session.Battle.HealthOf("1051", whole) - Math.Min(whole, 1 + 850 + 0.12f * whole)) < 1 && Player().Items!.First(i => i.Serial == snack).Amount == 1, $"food heals: {session.Battle.HealthOf("1051", whole)} of {whole}");
            float attack = options.GetCharacterStats("1051").Atk;
            await UseItem(Bag("Food_001"));
            for (int i = 0; i < 50 && options.GetCharacterStats("1051").Atk == attack; i++) await Task.Delay(20);
            Expect(Math.Abs(options.GetCharacterStats("1051").Atk - attack - 75) < 0.01f && Player().Items!.All(i => i.ItemId != "Food_001"), "food raises the attack");
            options.Meals.Eat(new ItemUse(ItemUseKind.Meal, Target: "Atk"), 0);
            uint portrait = Bag("Avatar_Pukaland");
            Expect(await Packets(() => UseItem(portrait)) > 1 && ProfileSystem.Avatars(data, Player()).Contains("Avatar_Pukaland"), "a portrait left in the bag");
            await UseItem(Bag("Item_reduce_sin"));
            Expect(Lines().Any(l => l.Contains("Mint does not have the wanted level")), "what Mint lacks is said");
            session.Battle.Recover(["1051"]);
            await Task.Delay(100);
            while (sink.Available > 0) await sink.ReceiveAsync();
            replies = await Packets(() => Send(StatisticsFn, w => w.Default()));
            Expect(replies == 1, $"daily statistics: {replies} packets");
            // Relay (F-211): the gauge of the author fills, it empties when the character leaves, and the first relay attack brings the reaction.
            const int Slash = 1835, MintRelay = 849; // GE_Player_Female051_Melee8_Damage (3.265), GE_Player_Mint_QTE1_Damage
            session.ActivePawnGuid = session.FormationPawns.First(p => p.CharacterId == "1051").ActorGuid;
            session.PawnSubobjects[session.FormationPawns.First(p => p.CharacterId == "1019").ActorGuid] = (9010, 9012, 9014);
            enemy = Guid.NewGuid().ToByteArray();
            Task Strike(string author, int attack) => router.DispatchPacketAsync(session,
                ClientRpcCheck.BuildRequest(3, sequences[3] += 1, CombatSystem.HitFn, CharacterSystem.PlayerControllerFunctionCount, Hit(1, 400, false, null, author, attack)));
            await Strike("1051", Slash);
            Expect(Math.Abs(session.Ring.Of("1051", 100) - 3.265f) < 0.001f && session.Ring.Of("1019", 100) == 0, $"ring gauge {session.Ring.Of("1051", 100)}");
            await server.RelayAsync(session, "1051", "1019");
            Expect(session.Relay is null, "relay before the gauge is full");
            for (int i = 0; i < 31; i++) await Strike("1051", Slash);
            Expect(session.Ring.Of("1051", 100) == 100, "ring gauge is full at 100");
            await server.RelayAsync(session, "1051", "1019");
            Expect(session.Relay == ("1051", "1019") && session.Ring.Of("1051", 100) == 0, "relay with the gauge full");
            await Strike("1019", Slash);
            Expect(session.Relay is not null, "an ordinary attack is not the relay");
            replies = await Packets(() => Strike("1019", MintRelay));
            Expect(session.Relay is null && replies >= 2, $"reaction of the relay: {replies} packets");
            Expect(data.Abilities.Reaction("1019", "1051") == 1 && data.Abilities.Reaction("1036", "1019") == 2 && data.Abilities.Reaction("1008", "1051") == 6 && data.Abilities.Reaction("1051", "1036") == 0, "reactions of the ring");
            // Official reaction at 1039.7 s of the tutorial capture, without the number of the enemy (24 bits).
            var target = new BitWriter();
            target.WriteBits(0, 3); target.WriteBytes(Convert.FromHexString("11EA5DAD5E0F774AAD5C510B44E5831C")); target.WriteBytes(new byte[12]);
            var reaction = new BitWriter();
            AbilitySystem.WriteReaction(reaction, new CombatSystem.NetCharacter(target.ToRawBytes(), target.Position, null, null), 1, "1051");
            Expect(reaction.Position == 363 - 24 && Convert.ToHexString(reaction.ToRawBytes()).StartsWith("2242BDABD5EBE14EA9952B6A81A87C9003000000000000000000000060280000008881A989010000000000", StringComparison.Ordinal), $"reaction {reaction.Position} {Convert.ToHexString(reaction.ToRawBytes())}");
            void Portrait(RpcWriter w, string id) => w.Int32(1).Wrappers(Wrapper.Name(id));
            await Call(4, ProfileSystem.EditFn, w => Portrait(w, "1019"));
            Expect(Player().Avatar == "1019", $"portrait stored: {Player().Avatar}");
            await Call(4, ProfileSystem.EditFn, w => Portrait(w, "1003"));
            Expect(Player().Avatar == "1019", "portrait of a character not owned refused");
            // Hits of an enemy with 100,000 of health (balance 8) until it breaks, and its recovery.
            int broken() { lock (lines) return Lines().Count(l => l.Contains("lost its balance")); }
            for (int i = 0; i < 60 && broken() == 0; i++) await Call(3, CombatSystem.HitFn, Hit(1, 100_000, false, helper: 7, attack: 1761, max: 100_000));
            Expect(broken() == 1, "an enemy that takes many hits loses its balance");
            await Task.Delay(450);
            int recovering = 0;
            while (sink.Available > 0) { await sink.ReceiveAsync(); recovering++; }
            Expect(recovering is >= 2 and <= 8, $"balance recovering: {recovering} packets");
            foreach (string failure in failures) log($"  FAIL {failure}");
            log(failures.Count == 0 ? $"story session PASS: {Player().CompletedQuests!.Count} quests, {kills} enemies, {timers} timers" : "story session FAIL");
            return failures.Count == 0;
        }
        finally { File.Delete(path); }
    }

    /// <summary>What two copies of an account do not share; the order of the keys of a dictionary does not count.</summary>
    static string Differences(PlayerProfile a, PlayerProfile b)
    {
        var (x, y) = (System.Text.Json.JsonSerializer.SerializeToNode(a)!.AsObject(), System.Text.Json.JsonSerializer.SerializeToNode(b)!.AsObject());
        return string.Join("; ", x.Where(p => !System.Text.Json.Nodes.JsonNode.DeepEquals(p.Value, y[p.Key])).Select(p => $"{p.Key}: {p.Value?.ToJsonString()} -> {y[p.Key]?.ToJsonString()}"));
    }

    /// <summary>Offline check of stones, chests, teleports, loot and quests: client request -> stored account -> packets.</summary>
    internal static async Task<bool> RunWorldCheckAsync(GameDataManager data, Action<string> log)
    {
        string path = Path.Combine(Path.GetTempPath(), $"mint-world-{Guid.NewGuid():N}.json");
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        try
        {
            PlayerDatabase Open() => new("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, starter: RewardSystem.DefaultStarter);
            var options = new WorldReplicationOptions { GameData = data, Database = Open() };
            options.SetPlayerUid("check");
            var lines = new List<string>();
            var server = new WorldServer(0, lines.Add, options) { _udp = udp };
            options.GetPlayerProfile();
            PlayerProfile Player() => options.GetPlayerProfile()!;
            long Has(string id) => Player().Items?.FirstOrDefault(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase))?.Amount ?? 0;
            var session = new WorldSession((IPEndPoint)sink.Client.LocalEndPoint!, new ControlSessionState(1, 1, 1, new byte[16]), 1)
            {
                Roster = options.GetOwnedCharacters(), Formations = options.GetFormations(), ActivePawnGuid = 6,
            };
            var router = new WorldRpcRouter(lines.Add, onRequest: server.HandleRequestAsync);
            var sequences = new Dictionary<int, int>();
            string answered = "";
            async Task<int> Drain(bool due = false)
            {
                await Task.Delay(15);
                for (int i = 0; due && sink.Available == 0 && i < 100; i++) await Task.Delay(20); // a busy PC sends it later
                int sent = 0;
                while (sink.Available > 0) { sent++; byte[] got = (await sink.ReceiveAsync()).Buffer; Expect(got.Length <= 1200, "packet size"); answered += " " + (ReadBunch(got) is { } b ? $"ch{b.Channel}:{b.Payload[..Math.Min(40, b.Payload.Length)]}" : "-"); }
                return sent;
            }
            async Task<int> Call(int channel, int function, Action<RpcWriter> args)
            {
                int sequence = sequences[channel] = sequences.GetValueOrDefault(channel) + 1;
                await router.DispatchPacketAsync(session, ClientRpcCheck.BuildRequest(channel, sequence, function,
                    channel == 3 ? CharacterSystem.PlayerControllerFunctionCount : CharacterSystem.PlayerStateFunctionCount, args));
                return await Drain();
            }
            Action<RpcWriter> At(string actor) => w => w.Actor("/Game/Maps/Cell", "XL_map_bigworld_test", "PersistentLevel", actor).Default().Bool(true);
            (string Actor, Collectible Item) Find(Func<Collectible, bool> match) { var p = data.World.ByActor.First(x => match(x.Value)); return (p.Key, p.Value); }

            var stone = Find(c => c.Kind == "OracleStone");
            Expect(await Call(3, ExplorationSystem.InteractFn, At(stone.Actor)) >= 7 && Has("OracleStone") == 1, "oracle stone");
            Expect(await Call(3, ExplorationSystem.InteractFn, At(stone.Actor)) == 1 && Has("OracleStone") == 1, "same stone twice");
            session.TakenStones.Clear(); // another login: a raven taken before must still leave, without a second reward
            Expect(await Call(3, ExplorationSystem.InteractFn, At(stone.Actor)) == 4 && Has("OracleStone") == 1, "stone taken in another session");

            var chest = Find(c => c.DropId == "drop_a01_strongholdtreasure_lv2");
            Expect(await Call(3, ExplorationSystem.InteractFn, At(chest.Actor)) == 1 && Has("gold") == 0, "locked chest");
            await Call(3, ExplorationSystem.UnlockChestFn, w => w.Actor("/Game/Maps/Cell", "XL_map_bigworld_test", "PersistentLevel", chest.Actor));
            await Task.Delay(ChestNoticeMs + 100);
            Expect(await Drain() == 1, "notice of the unlocked chest");
            // The die takes six seconds; then the game asks to open the chest (E-134).
            Action<RpcWriter> Ask(string actor) => w =>
            {
                w.Raw.WriteBit(true); w.Raw.WriteUInt16(0); w.Raw.WriteInt32(0); w.Raw.WriteInt32(ExplorationSystem.OpenChestType);
                w.Actor("/Game/Maps/Cell", "XL_map_bigworld_test", "PersistentLevel", actor);
            };
            Expect(await Call(3, ExplorationSystem.InteractFn, At(chest.Actor)) >= 1 && Has("gold") == 0 && session.Scenes.ContainsKey(chest.Actor), "the chest waits for its scene");
            Expect(await Call(4, WorldFlagSystem.CommonFn, Ask(chest.Actor)) > 7 && session.Scenes.IsEmpty && Has("gold") == 10000 && Has("Annulith") == 15 &&
                Has("Equipment_BlueTicket") == 80 && Player().RoleExp == 10, "chest contents");
            Expect(await Call(3, ExplorationSystem.InteractFn, At(chest.Actor)) == 1 && Has("gold") == 10000, "same chest twice");
            Expect(data.World.Collectibles.Keys.Count(k => k.StartsWith("PropBox_Geft", StringComparison.OrdinalIgnoreCase)) == 9 && data.World.Collectibles.Keys.Count(k => k.StartsWith("FurnitureBox", StringComparison.OrdinalIgnoreCase)) == 12, "boxes with furniture");
            // Every chest and raven of the map has a known reward (F-329). The first two are official openings.
            var closed = data.World.Collectibles.Values.Where(c => ServerDrops.Resolve(data, c.DropId, 60, 8, new Random(1)) is not { Count: > 0 }).Select(c => c.DropId).Distinct().ToList();
            Expect(closed.Count == 0, $"chests without a reward: {string.Join(", ", closed)}");
            foreach (var (drop, item, amount) in new[] { ("drop_yahaha_a01_HunterBox_Lv3_001", "CharacterUpMaterial_lv3", 1), ("drop_yahaha_a01_CharacterUpBox_c_Lv1_001", "SkillUpMaterial_04_lv1", 1),
                ("drop_yahaha_a01_WeaponUpMaterial_001", "WeaponUpMaterial_lv2", 1), ("drop_surprise_bank", "Fons", 200_000),
                // Boxes of the street that hold furniture (E-126).
                ("drop_yahaha_a01_PropBox_Geft_A_Area01_001", "Furniture_Gacha_Blue_003", 1), ("drop_yahaha_a01_PropBox_Geft_I_Area01_001", "Furniture_Gacha_Pink_005", 1) })
            {
                var box = Find(c => c.DropId == drop && !c.NeedUnlock);
                long had = Has(item);
                bool waits = ExplorationSystem.SceneSeconds(box.Actor) > 0;
                if (waits) Expect(await Call(3, ExplorationSystem.InteractFn, At(box.Actor)) >= 1 && Has(item) == had, $"{box.Item.Id} waits for its scene");
                Expect(await (waits ? Call(4, WorldFlagSystem.CommonFn, Ask(box.Actor)) : Call(3, ExplorationSystem.InteractFn, At(box.Actor))) > 4 && Has(item) == had + amount, $"opens {box.Item.Id}");
                Expect(await Call(3, ExplorationSystem.InteractFn, At(box.Actor)) == 1 && Has(item) == had + amount, $"{box.Item.Id} twice");
            }
            Expect(await Call(3, ExplorationSystem.InteractFn, At("BP_Unknown_C_1")) == 1, "unknown actor");
            // A sightseeing photo point opens its selfie camera from BPInteractFinished: the interaction must finish.
            Expect(await Call(3, ExplorationSystem.InteractFn, At("BP_WorldPhotoView_Base_C_UAID_BCFCE76BD52AB49D02_1902300038")) == 2,
                "photo view interaction finishes and confirms");

            // Pickups of the YaHaHa tables: reward once per cooldown, bit in the record, off again only when allowed.
            Expect(await Call(3, WorldFlagSystem.SetFlagFn, w => w.Name("yahaha_Coupon_007").Bool(true)) > 0 && Has("Coupon_007") == 1, "coupon");
            Expect(await Call(3, WorldFlagSystem.SetFlagFn, w => w.Name("yahaha_Coupon_007").Bool(false)) == 0 &&
                await Call(3, WorldFlagSystem.SetFlagFn, w => w.Name("yahaha_Coupon_007").Bool(true)) == 0 && Has("Coupon_007") == 1, "coupon twice");
            Expect(PlayerRecords.LiveRows("BigWorld", Player(), data) is [{ } bits] && bits[0].Int == 1 && bits[1].Int == 1L << (121 - 64) &&
                PlayerRecords.LiveRows("YahahaNeedResetRecord", Player(), data).Count == 1, "coupon records");
            Expect(await Call(3, ExplorationSystem.InteractFn, At("BP_Coupon_006_C_UAID_08BFB842AA24217102_2095173730")) > 2 && Has("Coupon_006") == 1, "placed coupon");
            Expect(await Call(3, WorldFlagSystem.SetFlagFn, w => w.Name("Nowhere").Bool(true)) == 0, "unknown flag");
            // Parts of the map that follow a switch (E-128). The first one is an official message, bit by bit.
            List<string> Scene(PlayerProfile p, string flag, bool on, out PlayerProfile next)
            {
                var step = AccountSystem.AfterChange(data, p, WorldFlagSystem.Set(data, p, flag, on, DateTimeOffset.UtcNow, new Random(1)), new Random(1));
                next = step.Player ?? p;
                return [.. step.Messages.OfType<StateRpc>().Where(m => m.Function == 271).Select(m => { var b = new BitWriter(); m.Args(new RpcWriter(b)); return Convert.ToHexString(b.ToRawBytes()).ToLowerInvariant(); })];
            }
            string Zone(string asset, int action) { var b = new BitWriter(); QuestSystem.Layer(data.World.LayerNames[asset], action).Args(new RpcWriter(b)); return Convert.ToHexString(b.ToRawBytes()).ToLowerInvariant(); }
            var calm = Player() with { WorldFlags = [] };
            Expect(Scene(calm, "Vision_Boxing_01", true, out var ring) is ["03001e5e0000005600000088c2e8c298c2f2cae4be82848a708482846668686a8c7088626a646482888c62706470706e626a68608a00000000004e00000000"], "official: the ring of the boxer");
            Expect(Scene(ring, "Vision_Boxing_01", false, out _).SequenceEqual([Zone("W_Unload_WorldAnomaly_Boxing_01", 40)]), "the ring goes away");
            Expect(Scene(calm, "OceanChaseBoss_BattleManager_Load", true, out var whale).SequenceEqual([Zone("W_Unload_Boss_019_BattleManager", 39)]) &&
                Scene(whale, "OceanChaseBoss_BattleField_OnlyLoad", true, out whale).SequenceEqual([Zone("Wonder_OceanChaseBoss", 41)]) &&
                Scene(whale, "OceanChaseBoss_BattleField_Load", true, out whale).SequenceEqual([Zone("Wonder_OceanChaseBoss", 39)]), "the whale and its sea");
            Expect(SceneSystem.Login(data, whale, DateTimeOffset.UtcNow).Count() == SceneSystem.Login(data, calm, DateTimeOffset.UtcNow).Count() + 2, "zones after coming back");
            Expect(Scene(whale, "OceanChaseBoss_BattleManager_Unload", true, out whale).SequenceEqual([Zone("W_Unload_Boss_019_BattleManager", 40)]), "the whale goes away");
            Expect(data.World.Scenes.Count == 65 && data.World.Scenes.Where(r => r.Layers.Count == 0).Select(r => r.Id).ToList() is var lost && lost.Count == 0, $"zones without a layer: {string.Join(", ", data.World.Scenes.Where(r => r.Layers.Count == 0).Select(r => r.Id))}");
            // An enemy whose condition is met asks before coming out (E-129): three official questions with their answers, and the whale.
            foreach (var (ask, told) in new[]
            {
                ("9faf973fd16288850e0b4074de7ce3c401", "9faf973fd16288850e0b4074de7ce3c4a99999f903"),
                ("c3ad6b4404af4d8c62f57aaebd946bb301", "c3ad6b4404af4d8c62f57aaebd946bb3a99999f903"),
                ("9b19b6e0bcc4d1864efd6159057bdb8b00", "9b19b6e0bcc4d1864efd6159057bdb8ba89999f903"),
                ("e1e6a29517acf788780da013477bb0df00", "e1e6a29517acf788780da013477bb0dfa89999f903"),
            })
            {
                var b = new BitWriter();
                if (CombatSystem.Spawn(3, 227, new BitReader(Convert.FromHexString(ask)), 129) is { Reply: ControllerRpc { Function: 130 } order }) order.Args(new RpcWriter(b));
                Expect(b.Position == 164 && Convert.ToHexString(b.ToRawBytes()).Equals(told, StringComparison.OrdinalIgnoreCase), $"enemy {ask[..8]} that asks to come out");
                Expect(await Call(3, 227, w => w.Raw.WriteBitsFrom(Convert.FromHexString(ask), 129)) == 1, $"enemy {ask[..8]}: one answer in the world");
            }
            var week = DateTimeOffset.UtcNow.AddDays(8);
            options.Database.Update("check", p => WorldFlagSystem.Set(data, p, "yahaha_Coupon_007", true, week, new Random(1)).Player ?? p);
            Expect(Has("Coupon_007") == 2, "coupon after its cooldown");

            // Street items near the start: placed, picked up once, and replaced elsewhere.
            var here = (-94186.6, 164739.6, 4185.5);
            options.Database.Update("check", p => WorldFlagSystem.Refresh(data, p, here, DateTimeOffset.UtcNow, new Random(1))!.Player!);
            var street = WorldFlagSystem.Spawned(Player()).ToList();
            var bag = street.First(s => s.Item == "PropBox_Item_BG02_A");
            Expect(street.Count >= 13 && PlayerRecords.LiveRows("RandomItemDynamicRecord", Player(), data).Count == street.Count, $"street items: {street.Count}");
            Action<RpcWriter> Take(string point) => w =>
            {
                byte[] text = System.Text.Encoding.ASCII.GetBytes(point + "\0");
                w.Raw.WriteBit(true); w.Raw.WriteUInt16(1); w.Raw.WriteByte(15); w.Raw.WriteInt32(text.Length + 4); w.Raw.WriteInt32(text.Length);
                w.Raw.WriteBytes(text); w.Raw.WriteInt32(0); w.Raw.WriteInt32(110); w.Default();
            };
            long food = Has("Food_016");
            Expect(await Call(4, WorldFlagSystem.CommonFn, Take(bag.Point)) > 0 && Has("Food_016") == food + 1, "street item");
            Expect(await Call(4, WorldFlagSystem.CommonFn, Take(bag.Point)) == 0 && Has("Food_016") == food + 1, "same street item twice");
            // Fixed items (F-329): wallets, shop goods and prison; one in each point, gone when taken and back in the next period.
            var rows = PlayerRecords.LiveRows("RandomItemFixedRecord", Player(), data);
            var placed = WorldFlagSystem.Fixed(data, Player(), DateTimeOffset.UtcNow).ToList();
            var fixedTypes = data.World.RandomTypes.Values.Where(t => !t.Dynamic && data.World.RandomPoints.Values.Any(p => p.Type == t.Id)).ToList();
            Expect(placed.Count > 150 && rows.Count == placed.Count && placed.Select(p => p.Point).Distinct().Count() == placed.Count, $"fixed items: {placed.Count}");
            Expect(fixedTypes.Count == 27 && fixedTypes.All(t => placed.Any(p => data.World.RandomPoints[p.Point].Type == t.Id)), $"kinds of fixed items: {fixedTypes.Count}");
            foreach (string sort in (string[])["InteractBox_A", "ShopStealGoods_Bakery", "ShopStealGoods_Medicine", "ShopStealGoods_2-Four", "PrisonDailyPick_soap"])
            {
                var one = placed.First(p => p.Item.StartsWith(sort, StringComparison.Ordinal));
                string gift = ServerDrops.Resolve(data, data.World.RandomDrops[one.Item].DropId, 1, 0, new Random(1))![0].ItemId;
                long had = Has(gift);
                Expect(await Call(4, WorldFlagSystem.CommonFn, Take(one.Point)) > 0 && Has(gift) == had + 1, $"takes {one.Item}");
                Expect(await Call(4, WorldFlagSystem.CommonFn, Take(one.Point)) == 0 && Has(gift) == had + 1, $"{one.Item} twice");
                Expect(!WorldFlagSystem.Fixed(data, Player(), DateTimeOffset.UtcNow).Any(p => p.Point == one.Point) &&
                    WorldFlagSystem.Fixed(data, Player(), DateTimeOffset.UtcNow.AddDays(8)).Any(p => data.World.RandomPoints[p.Point].Type == data.World.RandomPoints[one.Point].Type), $"{one.Item} leaves the map");
            }
            // Safes that fill up every week (F-329): interaction, common message 130 and their record.
            Expect(data.World.WeeklySafes.Count == 10 && data.World.WeeklySafes.Values.All(d => ServerDrops.Resolve(data, d, 1, 0, new Random(1)) is { Count: > 0 }), "weekly safes");
            Action<RpcWriter> OpenSafe(string point) => w =>
            {
                byte[] text = System.Text.Encoding.ASCII.GetBytes(point + "\0");
                w.Raw.WriteBit(true); w.Raw.WriteUInt16(1); w.Raw.WriteByte(15); w.Raw.WriteInt32(text.Length + 4); w.Raw.WriteInt32(text.Length);
                w.Raw.WriteBytes(text); w.Raw.WriteInt32(0); w.Raw.WriteInt32(130); w.Default();
            };
            long purse = Has("Fons");
            Expect(await Call(3, ExplorationSystem.InteractFn, At("BP_WorldSafeBox_lV1_C_UAID_C87F54A8871058A902_1633786902")) >= 1 && session.Scenes.Count == 1, "safe being forced");
            Expect(await Call(4, WorldFlagSystem.CommonFn, OpenSafe("HTTargetPoint_Safe_Box_Lv1_003_002")) > 0 && Has("Fons") == purse + 1250 && session.Scenes.IsEmpty, "weekly safe");
            Expect(await Call(4, WorldFlagSystem.CommonFn, OpenSafe("HTTargetPoint_Safe_Box_Lv1_003_002")) == 0 && Has("Fons") == purse + 1250, "weekly safe twice");
            Expect(PlayerRecords.LiveRows("PointTreasureBoxRecord", Player(), data).Count == 1 && !WorldFlagSystem.OpenSafes(Player(), DateTimeOffset.UtcNow.AddDays(8).ToUnixTimeSeconds()).Any(), "record of the weekly safe");
            // Nothing of the map is left without a reward (F-330): points, boxes of the street, clues of the hospital.
            var without = data.World.Flags.Values.Select(f => f.DropId).Concat(data.World.RandomDrops.Values.Select(d => d.DropId)).Where(d => d is not ("" or "None")).Distinct()
                .Where(d => ServerDrops.Resolve(data, d, 60, 0, new Random(1)) is not { } r || r.Count == 0 && !d.EndsWith("Lamp01_Painting", StringComparison.Ordinal)).ToList();
            Expect(without.Count == 0, $"{without.Count} pickups without reward: {string.Join(" ", without.Take(12))}");
            Expect(ServerDrops.Resolve(data, "drop_Hospital_Ending_Clue09", 1, 0, new Random(1)) is [{ ItemId: "MysteriousVisitorClue_4" }], "clue of the hospital");
            Expect(await Call(3, WorldFlagSystem.SetFlagFn, w => w.Name("Yahaha_Mu_Lamp01_Painting").Bool(true)) == 0 && WorldFlagSystem.Active(Player(), "Yahaha_Mu_Lamp01_Painting", 0), "painting without an item");
            // Shop goods (F-330): unseen they are free; seen, the assistant asks for their price.
            Task<int> Theft(int type) => Call(4, WorldFlagSystem.CommonFn, w => OpActivitySystem.HottaMessage(WorldFlagSystem.CommonFn, type).Args(w));
            (string Shop, IReadOnlyList<RewardSystem.Reward> Items, long Price) Debt() => ShopTheft.Debt(data, Player(), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var goods = WorldFlagSystem.Fixed(data, Player(), DateTimeOffset.UtcNow).Where(p => data.World.RandomDrops[p.Item].Shop == "Shop_007_03_01").Take(3).ToList();
            Expect(goods.Count == 3 && await Call(4, WorldFlagSystem.CommonFn, Take(goods[0].Point)) > 0 && Debt().Items.Count == 0, "taken without being seen");
            Expect(await Theft(ShopTheft.Start) == 1 && await Call(4, WorldFlagSystem.CommonFn, Take(goods[1].Point)) > 1 && await Theft(ShopTheft.End) == 1, "taken in sight");
            long owed = Debt().Price, money = Has("Fons");
            Expect(Debt().Shop == "Shop_007_03_01" && owed > 0 && await Theft(ShopTheft.List) == 1, $"to pay: {owed}");
            options.Database.Update("check", p => RewardSystem.Spend(p, [new("Fons", money)])!);
            Expect(await Theft(ShopTheft.Pay) == 1 && Debt().Price == owed, "without money it is still to be paid");
            options.Database.Update("check", p => RewardSystem.Apply(data, p, [new("Fons", money + owed)]));
            Expect(await Theft(ShopTheft.Pay) > 1 && Has("Fons") == money && Debt().Items.Count == 0 && await Theft(ShopTheft.Pay) == 1 && Has("Fons") == money, "paid once");
            Expect(await Theft(ShopTheft.Start) == 1 && await Call(4, WorldFlagSystem.CommonFn, Take(goods[2].Point)) > 1 && Debt().Price > 0 && await Theft(ShopTheft.Clear) == 0 && Debt().Price == 0 && Has("Fons") == money, "ran away with it");
            foreach (var shelf in data.World.RandomDrops.Values.Where(d => d.Shop.Length > 0))
            {
                var seen = WorldFlagSystem.With(Player(), f => f["theft/open"] = new Mint.Database.WorldFlag(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30));
                seen = ShopTheft.Took(seen, shelf.Shop, ServerDrops.Resolve(data, shelf.DropId, 1, 0, new Random(1))!, DateTimeOffset.UtcNow, []);
                Expect(ShopTheft.Debt(data, seen, DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Price > 0, $"price of {shelf.DropId} in {shelf.Shop}");
            }
            options.Database.Update("check", p => WorldFlagSystem.Refresh(data, p, (0, 9e6, 0), DateTimeOffset.UtcNow, new Random(1))!.Player!);
            Expect(!WorldFlagSystem.Spawned(Player()).Any(), "street items left behind");
            // Vehicles (F-225, F-226): on the bar, called once, and their wear, all through the network.
            options.Database.Update("check", p => p with { Items = [.. p.Items ?? [], new("vehicle015", 1, 9001)] });
            Expect(await Call(4, QuickBarSystem.ChangeFn, w => { w.Raw.WriteBit(true); w.Raw.WriteUInt16(1); w.Raw.WriteInt32(1); RpcWriter.RawName(w.Raw, "Vehicle015"); }) == 1 &&
                Player().QuickBar is { Items: [{ Slot: 1, ItemId: "Vehicle015" }] }, "vehicle on the quick bar");
            Action<RpcWriter> ride = w => w.ItemId(InventorySystem.StackSolt, 9001).Int64(1).Wrappers(Wrapper.Name("1051"));
            Expect(await Call(4, QuickBarSystem.ShortcutUseFn, ride) == 3, "vehicle called");
            Expect(await Call(4, QuickBarSystem.ShortcutUseFn, ride) == 0, "vehicle called twice");
            string broken = data.Progression.VehicleCondition["Vehicle015"].Parts.First(p => p.Endurance > 1).Part;
            await router.DispatchPacketAsync(session, ClientRpcCheck.BuildComponentRequest(sequences[4] = sequences.GetValueOrDefault(4) + 1, 8,
                w => w.Int32(11).Wrappers(Wrapper.Name("vehicle015"), new Wrapper(36, new VehicleSystem.Bytes().Int(1).Text($"EImpactPart::{broken}").Float(1).ToArray(), "FVehicleBrokenData")), PlayerComponent.Vehicle.Guid, PlayerComponent.Vehicle.FunctionCount));
            Expect(await Drain() == 1 && VehicleSystem.Tuned(data, Player(), "Vehicle015").Parts.First(p => p.Part == broken).Endurance == 1, "wear of the vehicle");
            // A race with a lent car (F-252): the server waits for the transfer and for the countdown by itself.
            Task<int> Race(int type, params Wrapper[] values) => Call(4, RacingSystem.RequestFn, w => w.Int32(type).Wrappers(values));
            string parked = Player().Transform;
            int[] steps = [await Race(0x12, Wrapper.Name("Racer999_Quest1"), Wrapper.Name("Vehicle018_K110027"), Wrapper.Bool(true)), await Race(3), await Race(5, Wrapper.Enum(1), HomeSystem.Transform(new Place(0, 0, 0, 1, 1000, 2000, 300)))];
            Expect(steps is [1, 1, 1] && Player().Transform.StartsWith("1000.000000,2000.000000,300", StringComparison.Ordinal), $"race to its start: {string.Join(",", steps)} {Player().Transform} {Player().Map}");
            await Task.Delay(500);
            Expect(session.Race?.Step == RacingSystem.Step.Transfering, "the vehicle waits for the player");
            session.Arrivals++;
            await Task.Delay(500);
            Expect(session.Race?.Step == RacingSystem.Step.SpawnVehicle && await Drain() == 2, "the vehicle comes with the player");
            Expect(await Race(7) == 1 && await Race(9) == 1 && await Race(1) == 1 && session.Race?.Step == RacingSystem.Step.Ready, "countdown of the race");
            await Task.Delay(TimeSpan.FromSeconds(RacingSystem.ReadySeconds + 0.5));
            Expect(session.Race?.Step == RacingSystem.Step.Gaming && await Drain() == 2, "the race begins, with its clock");
            Expect(await Race(2) == 1 && await Race(0x10) == 1 && session.Race is null, "the race is left");
            // A dungeon (F-253): the enemies wait for the player, and those that fall in the fight are counted.
            var visitor = Player();
            Task<int> Dungeon(int type, params Wrapper[] values) => Call(4, CloneSystem.RequestFn, w => OpActivitySystem.HottaMessage(CloneSystem.RequestFn, type, values).Args(w));
            Expect(await Dungeon(0x4C, Wrapper.Name("DLC_talent_001"), Wrapper.Int32(1), Wrapper.Enum(3)) == 1 && Player().Transform.StartsWith("-60632", StringComparison.Ordinal) && CloneSystem.Of(Player()).Inside == "DLC_talent_001", "into a dungeon");
            await Task.Delay(500);
            Expect(server._clone is { Step: CloneSystem.Step.Entering, Arrived: false }, "the enemies wait for the player");
            session.Arrivals++;
            await Task.Delay(500);
            Expect(server._clone is { Arrived: true } && await Dungeon(0x52) == 3 && server._clone is { Step: CloneSystem.Step.Fighting }, "the enemies come out");
            await Task.Delay(3200);
            Expect(await Drain() == 0, "the enemies come out once");
            await server.CountCloneAsync(session, data, 5);
            Expect(server._clone is { Step: CloneSystem.Step.Fighting } && await Drain() == 0, "one enemy is left");
            await server.CountCloneAsync(session, data, 1);
            Expect(server._clone is { Step: CloneSystem.Step.Won } && await Drain() >= 2 && CloneSystem.Of(Player()).Beaten.Contains("DLC_talent_001"), "dungeon won");
            Expect(await Dungeon(0x50, Wrapper.Bool(false)) > 2 && server._clone is { Paid: true } && await Dungeon(0x50, Wrapper.Bool(false)) == 0, "reward of the dungeon, once");
            Expect(await Call(4, CloneSystem.ExitFn, _ => { }) == 2 && server._clone is null && CloneSystem.Of(Player()).Inside == "" && Player().Transform.StartsWith("-60654", StringComparison.Ordinal), $"out of the dungeon {Player().Transform}");
            options.Database.Update("check", _ => visitor); // its reward would raise the account level
            options.Database.SaveTransform("check", parked);
            // The abyss (F-254): its team takes the place of the active one and the own team comes back at the end.
            Task<int> Abyss(int type, params Wrapper[] values) => Call(4, AbyssSystem.RequestFn, w => w.Enum(type, 5).Wrappers(values));
            options.Database.Update("check", p => p with { RoleLevel = Math.Max(p.RoleLevel, 12) });
            var home = session.Party;
            string[] halves = [.. (Player().Characters ?? []).Select(c => c.CharacterId).Where(id => session.SerialOf(id) != 0).Take(1)];
            var lone = new[] { new PlayerAbyssTeam([new(0, halves[0])], "None", 1) };
            Expect(await Abyss(1, Wrapper.Name("Abyss_Common"), Wrapper.Int32(1), AbyssSystem.Teams(lone)) >= 4 && session.Abyss is not null && AbyssSystem.Of(Player()).Inside && session.Party.SequenceEqual(halves), "into the abyss");
            Expect(session.Layers.ContainsKey(data.World.LayerNames[AbyssSystem.FirstLayer]), "place of the abyss");
            await Task.Delay(1200);
            await Drain();
            Expect(await Abyss(4) >= 1 && await Abyss(3) >= 4 && session.Abyss is { Fighting: true }, "the abyss begins");
            session.Abyss!.Ends = 0;
            await Task.Delay(1100);
            Expect(session.Abyss is { Over: true, Won: false } && await Drain() >= 2, "time of the abyss over");
            Expect(await Abyss(12) >= 2 && session.Abyss is null && !AbyssSystem.Of(Player()).Inside && session.Party.SequenceEqual(home), "out of the abyss");
            session.Arrivals++;
            await Task.Delay(1200);
            Expect(!session.Layers.ContainsKey(data.World.LayerNames[AbyssSystem.FirstLayer]), "the place is taken away");
            await Drain();
            options.Database.Update("check", _ => visitor);
            options.Database.SaveTransform("check", parked);
            foreach (string failure in SampleFailures()) failures.Add(failure);
            // An official update of the controller's clock, bit by bit (F-203).
            const string officialClock = "58805B2946EBCD31820000";
            var sample = new BitReader(Convert.FromHexString(officialClock)) { Position = 9 };
            double officialTime = BitConverter.Int64BitsToDouble((long)sample.ReadBits(64));
            var clock = new BitWriter();
            ActorPropertyPacket.WriteActorContentBlock(clock, [(ControllerClockHandle, w => w.WriteDouble(officialTime))]);
            var written = new BitReader(clock.ToRawBytes());
            static string Bits(BitReader r, int count) => string.Concat(Enumerable.Range(0, count).Select(_ => r.ReadBit() ? '1' : '0'));
            Expect(Bits(written, clock.Position).EndsWith(Bits(new BitReader(Convert.FromHexString(officialClock)), 81), StringComparison.Ordinal), "controller clock");

            await Drain();
            session.LastInputMs = Environment.TickCount64;
            var ticking = server.SendClockAsync(session);
            await Task.Delay(450);
            session.LastInputMs = Environment.TickCount64 - ClientGoneMs - 1; // the client is gone: the clock stops
            await ticking;
            Expect(await Drain() is >= 4 and <= 12, "clock packets");
            session.LastInputMs = Environment.TickCount64;

            // The place where the player leaves is where they enter; not while falling, and only once per change.
            string start = QuestSystem.Entry(data, Player(), options.SpawnTransform);
            var walker = new WorldSession((IPEndPoint)sink.Client.LocalEndPoint!, session.Control, 1);
            void Step(float time, double x, double z, bool standing) => walker.Reported(new MoveReport(time, (x, 152695.06, z), 22.083537, standing));
            for (int i = 0; i < 4; i++) Step(i * 0.1f, -92726.44 + i, 5554.11, true);
            for (int i = 4; i < 20; i++) Step(i * 0.1f, -92726.44 + i * 20, 9000 - i * 150, false);
            server.SavePlace(walker);
            string entered = QuestSystem.Entry(data, Player() with { Quests = [] }, options.SpawnTransform);
            Expect(entered.StartsWith("-92723.440000,152695.060000,5474.130000|0.000000,22.083537,", StringComparison.Ordinal), $"saved place: {entered}");
            Expect(Open().GetOrCreatePlayer("check").Transform == Player().Transform, "place on disk");
            Expect(walker.TakeGround() is null, "same place twice");
            for (int i = 0; i < 30; i++) Step(3 + i * 0.1f, -90000 + i * 200, 5600, false);
            Expect(walker.TakeGround() is not null, "place on a vehicle");
            walker.Transferred(leaving: true);
            for (int i = 0; i < 5; i++) Step(7 + i * 0.1f, 18454, 436, true);
            Expect(walker.TakeGround() is null, "place on another map");
            // Nanally walks on walls (F-313): the request as the client sent it, and the same one towards a wall.
            byte[] usual = Convert.FromHexString("01000000000000000000000000000000000000000000E07FD3");
            var wall = new BitWriter(); wall.WriteBit(true);
            foreach (double axis in new[] { 1.0, 0, 0 }) { ulong v = BitConverter.DoubleToUInt64Bits(axis); wall.WriteUInt32((uint)v); wall.WriteUInt32((uint)(v >> 32)); }
            wall.WriteBit(false);
            Expect(WorldRpcRouter.ReadsDown(usual, 0, 194) is true && WorldRpcRouter.ReadsDown(wall.ToRawBytes(), 0, 194) is false, "gravity");
            walker.Transferred(false);
            void Rest(float from) { for (int i = 0; i < 4; i++) Step(from + i * 0.1f, 9000, 700, true); }
            walker.OnWall = true; Rest(500); Expect(walker.TakeGround() is null, "a wall is not ground");
            walker.OnWall = false; Rest(501); Expect(walker.TakeGround() is not null, "ground again");

            // Abilities: one answer with the confirmation and the cooldown; the ultimate also spends the energy.
            session.FormationPawns = [new(5, 6, "1051", 1, 1)];
            session.PawnSubobjects[6] = (1200, 1202, 1204);
            session.Abilities[1202] = new AbilitySystem.State("1051", 6, 100, [new("GA_Female051_Skill", 2, 1301), new("GA_Female051_UltraSkill", 3, 1303)]);
            async Task<int> Use(int handle, ushort key)
            {
                var w = new BitWriter();
                w.WriteBits(49, 6); w.WritePackedUInt32(53); // 49 of 86 fields takes 6 bits
                w.WriteBit(true); w.WriteInt32(handle); w.WriteBit(true); w.WriteBit(true); w.WriteBit(true); w.WriteBit(false); w.WriteUInt16(key);
                await server.HandleAbilitiesAsync(session, 1202, AbilitySystem.ReadCalls(w.ToRawBytes(), 0, w.Position));
                return await Drain();
            }
            float full = options.GetCharacterStats("1051").ChargeMax;
            await Drain();
            int used = await Use(100, 2);
            Expect(used == 1, $"skill: {used} packets");
            session.Energy.Load([KeyValuePair.Create("1051", full)]);
            used = await Use(101, 3);
            Expect(used == 2 && session.Energy.Of("1051", full) == 0, $"ultimate: {used} packets, energy {session.Energy.Of("1051", full)}");
            var raven = new CombatSystem.NetCharacter([1], 8, null, "enemy");
            var melee5 = new CombatSystem.Hit(10, 100, 100, false, false, 1, new([2], 8, "1051", null), raven, Attack: 1757);
            session.FormationPawns = [new(5, 6, "1051", 1, 1), new(8, 12, "1019", 1, 2)];
            session.PawnSubobjects[12] = (1300, 1302, 1304);
            await server.AddEnergyAsync(session, [melee5, melee5]); // two enemies, one attack
            used = await Drain();
            Expect(used == 1 && Math.Abs(session.Energy.Of("1019", 100) - 0.529f) < 0.001f, $"energy of the party: {session.Energy.Of("1019", 100)}");
            server.SaveEnergy(session);
            Expect(Player().Characters!.First(c => c.CharacterId == "1051").Energy is > 0.88f and < 0.89f, "energy saved");
            session.FormationPawns = [new(5, 6, "1051", 1, 1)];
            Expect(session.Energy.Of("1051", full) is > 0.88f and < 0.89f, $"energy of a hit: {used} packets, {session.Energy.Of("1051", full)}");
            foreach (string failure in await NamedComponentFailuresAsync()) failures.Add(failure);
            foreach (string failure in await EntryFailuresAsync(data)) failures.Add(failure);
            foreach (string failure in await PlaceFailuresAsync(data)) failures.Add(failure);
            foreach (string failure in await StoryEffectFailuresAsync(data)) failures.Add(failure);
            var twice = new AbilitySystem.State("1051", 6, 0, []);
            Expect(!twice.Dodged(1000) && twice.Dodged(1620) && !twice.Dodged(2270), "dodge pause rule");
            AbilitySystem.Cooldown Cool(int id) => new(id, 1, 5, ["A"], 6, 1, 1, 1, 0);
            int older = twice.Start(2, Cool).Id, newer = twice.Start(2, Cool).Id;
            Expect(twice.End(2, older) is null && twice.End(2, newer) is not null && twice.End(2, newer) is null, "cooldown replaced");
            // The second skill of Hathor (0.3 s) does not take away the rest of the first one, and Nitsa's rests with its own tag (E-66).
            string hathor = data.AbilityAssets.First(a => a.Value.Prefix == "GA_Hathor").Key;
            session.FormationPawns = [new(5, 6, hathor, 1, 1)];
            var both = session.Abilities[1202] = new AbilitySystem.State(hathor, 6, 100, [new("GA_Hathor_Skill", 2, 1301), new("GA_Hathor_Skill2", 2, 1303), new("GA_Hathor_Melee", 0, 1305)]);
            await Use(100, 4); await Use(101, 5); await Use(102, 6);
            Expect(both.Resting.Count == 2 && both.Resting.Contains(AbilitySystem.SkillInput), $"rests of Hathor: {string.Join(",", both.Resting)}");
            session.FormationPawns = [];
            // Each character receives the whole list of its sheet, in its order, and the keys G and jump of those that have them (E-135).
            string Given(string id) => string.Join(" ", server.GetCharacterAbilitySpecs(id).Select(a => a.PackagePath[(a.PackagePath.LastIndexOf('/') + 1)..].Split('_', 3)[^1] + ":" + a.InputId));
            foreach (var (id, list) in new[] { ("1036", "Melee:0 Evade:1 Skill:2 UltraSkill:3 InvisibleSkill:35 SpawnTimeActor:255 Appear:255 PerfectEvade:255 QTE:255"),
                ("1042", "Melee:0 Evade:1 Skill:2 UltraSkill:3 GSkill:35 SpawnTimeActor:255 Appear:255 PerfectEvade:255 QTE:255") })
                Expect(Given(id) == list, $"abilities of {id}: {Given(id)}");
            foreach (var (id, key) in new[] { ("1004", "SwitchSkill:35"), ("1044", "GSkill:35"), ("1057", "Skill_Gitar:35"), ("1070", "SwimJump:41"), ("1071", "WorldTransport:35"), ("1078", "GSkill:35"), ("1008", "ShadowEvade:255"), ("1023", "SkillA:2"), ("1076", "RageMove:255") })
                Expect(Given(id).Contains(key), $"abilities of {id}: {Given(id)}");
            Expect(data.AbilityAssets.Keys.All(id => server.GetCharacterAbilitySpecs(id) is { Count: > 5 and <= 14 } all && all.DistinctBy(a => a.PackagePath).Count() == all.Count && (id == "1091" || all.Any(a => a.InputId == 0))), "every character has its abilities");

            // What the object of a character gives reaches who it must, with its own figure and time (E-136).
            (ulong keptPawn, var keptStates) = (session.ActivePawnGuid, session.Abilities.ToArray());
            session.FormationPawns = [new(5, 6, "1044", 1, 1), new(7, 8, "1052", 1, 2), new(9, 10, "1054", 1, 3)];
            session.PawnSubobjects[6] = (1200, 1202, 1204); session.PawnSubobjects[8] = (1210, 1212, 1214); session.PawnSubobjects[10] = (1220, 1222, 1224);
            session.Abilities.Clear();
            var singer = session.Abilities[1202] = new AbilitySystem.State("1044", 6, 100, [new("GA_Eri044_UltraSkill", 3, 1303)]);
            var mate = session.Abilities[1212] = new AbilitySystem.State("1052", 8, 200, [new("GA_Jin_QTE", 255, 1304)]);
            var helper = session.Abilities[1222] = new AbilitySystem.State("1054", 10, 300, [new("GA_Daffodill_Skill", 2, 1305)]);
            session.ActivePawnGuid = 8;
            foreach (var pawn in session.FormationPawns) await server.OpenGaugeAsync(session, pawn);
            Expect(session.Gauges.Count == 3, $"{session.Gauges.Count} objects of the team");
            await Drain();
            server.TellGauges(session, g => { g.SetFight(true); g.Began("GA_Eri044_UltraSkill"); }, 6);
            await server.SendGaugesAsync(session);
            Expect(mate.BuffOf("Buff_Player_Eri044_Q_Spotlight") is { Seconds: > 24 and <= 25, Mods: [{ Value: 50 }, ..] } && singer.BuffOf("Buff_Player_Eri044_Q_Spotlight") is null, "the light goes to who plays");
            session.FightUntil = server.FightClock(session) + 30;
            session.ActivePawnGuid = 6;
            await server.TickGaugesAsync(session); await Task.Delay(30); await server.TickGaugesAsync(session);
            Expect(mate.BuffOf("Buff_Player_Eri044_Q_Spotlight") is null && singer.BuffOf("Buff_Player_Eri044_Q_Spotlight") is { Seconds: < 25 }, "the light follows the player");
            {
                var w = new BitWriter();
                w.WriteBits(49, 6); w.WritePackedUInt32(53);
                w.WriteBit(true); w.WriteInt32(200); w.WriteBit(true); w.WriteBit(true); w.WriteBit(true); w.WriteBit(false); w.WriteUInt16(9);
                await server.HandleAbilitiesAsync(session, 1212, AbilitySystem.ReadCalls(w.ToRawBytes(), 0, w.Position));
                await server.SendGaugesAsync(session);
            }
            Expect(helper.BuffOf("Buff_Daffodill_SkillCount") is { Stack: 1 } && mate.BuffOf("Buff_Daffodill_SkillCount") is null, "the support of a mate reaches Daffodill");
            {
                // A blow of Eri marks the enemy, and the message leaves (F-367).
                var body = new BitWriter(); for (int i = 0; i < 3; i++) body.WriteBit(false); for (int i = 0; i < 28; i++) body.WriteByte((byte)(i + 1));
                var enemy = CombatSystem.ReadCharacter(new BitReader(body.ToRawBytes()));
                await Drain();
                await server.AddGaugeAsync(session, [new CombatSystem.Hit(10, 100, 100, false, false, 1, CombatSystem.Named("1044"), enemy, Attack: data.Gauges.IndexOf("GE_Player_Eri044_Skill1_Damage"))], []);
                Expect(session.Fighters.ContainsKey(enemy.Key) && !session.MustExport(-1, session.PlacedGuid($"{data.Gauges.PackageOf("Buff_Player_Eri044_AudienceTarget")}.Default__Buff_Player_Eri044_AudienceTarget_C")), "the mark of Eri leaves for the enemy");
            }
            session.Gauges.Clear(); session.Abilities.Clear(); session.Fighters.Clear();
            foreach (var (component, kept) in keptStates) session.Abilities[component] = kept;
            session.PawnSubobjects.TryRemove(8, out _); session.PawnSubobjects.TryRemove(10, out _);
            session.ActivePawnGuid = keptPawn; session.FormationPawns = []; await Drain();

            int teleports = Player().Teleports!.Count;
            Expect(await Call(3, ExplorationSystem.ActivateTeleportFn, w => w.Name("MapTransfer_00302")) == 3 && // with its achievement
                Player().Achievements!.Any(a => a.AchievedTicks != 0) &&
                Player().Teleports!.Count == teleports + 1 && Player().RoleExp == 60, "teleport");
            Expect(await Call(3, ExplorationSystem.ActivateTeleportFn, w => w.Name("MapTransfer_00302")) == 0 && Player().RoleExp == 60, "teleport twice");
            Expect(await Call(3, ExplorationSystem.ActivateTeleportFn, w => w.Name("Nowhere")) == 0, "unknown teleport");
            session.Scenes.Clear(); // a chest whose scene nobody answered would open by itself during the next steps
            session.FormationPawns = [new(5, 6, "1051", 1, 1)];
            await Task.Delay(700); await Drain(); // what the steps before left on its way, such as the end of a cooldown
            string place = Player().Transform ?? "";
            Expect(await Call(4, TutorialSystem.MapTravelFn, w => w.Text("MapTransfer_00302").Bool(false)) is var moved && (moved > 0 ? moved : await Drain(due: true)) == 1 && Player().Transform is { } arrived && arrived != place && arrived.StartsWith("-10", StringComparison.Ordinal),
                $"travel from the map: {answered} {place} -> {Player().Transform}");
            session.Battle.SetHealth("1051", 5, options.GetCharacterStats("1051").Hp);
            await Call(4, TutorialSystem.MapTravelFn, w => w.Text("MapTransfer_00302").Bool(false)); await Drain();
            Expect(session.Battle.HealthOf("1051", options.GetCharacterStats("1051").Hp) >= options.GetCharacterStats("1051").Hp, "a trip heals");
            Expect(await Call(4, TutorialSystem.MapTravelFn, w => w.Text("MapTransfer_00901").Bool(false)) == 0, "travel to a point that is not active");
            session.FormationPawns = [];

            long owned = Has("OrdinaryMonMaterial_03_lv1");
            Expect(await Call(4, ExplorationSystem.AddDropItemFn, w => w.Name("drop_mon_025_BP_World").Name("OrdinaryMonMaterial_03_lv1")) == 0 && Has("OrdinaryMonMaterial_03_lv1") == owned, $"loot that nobody left: {answered}");
            session.TakenStones.Add("loot/A/drop_mon_025_BP_World/OrdinaryMonMaterial_03_lv1/2");
            Expect(await Call(4, ExplorationSystem.AddDropItemFn, w => w.Name("drop_mon_025_BP_World").Name("OrdinaryMonMaterial_03_lv1")) == 2 &&
                Has("OrdinaryMonMaterial_03_lv1") > 0, "enemy loot");
            Expect(await Call(4, ExplorationSystem.AddDropItemFn, w => w.Name("drop_mon_025_BP_World").Name("Annulith")) == 0 && Has("Annulith") == 15, "loot of another group");
            Expect(await Call(4, ExplorationSystem.AddDropItemFn, w => w.Name("drop_a01_strongholdtreasure_lv2").Name("gold")) == 0, "chest group as loot");

            // Rewards of achievements, claimed through their component as the client does (F-228).
            var feat = data.World.Achievements.First(a => a.Value.Awards.Count > 0);
            int kind = Enumerable.Range(0, 16).First(k => AchievementSystem.CategoryAt(k) == feat.Value.Category);
            options.Database.Update("check", p => p with { Achievements = [.. p.Achievements ?? [], new(feat.Key, 1, DateTime.UtcNow.Ticks)] });
            await router.DispatchPacketAsync(session, ClientRpcCheck.BuildComponentRequest(sequences[4] = sequences.GetValueOrDefault(4) + 1, AchievementSystem.RequestFn, w => w.HottaInts(103, 3, kind)));
            Expect(await Drain() > 0 && Player().Achievements!.Any(a => a.Id == feat.Key && a.Claimed), "achievement claimed");

            // Quests: the account starts those that follow the skipped prologue; the chain advances and survives a restart.
            await server.SendQuestsAsync(session, CancellationToken.None);
            await Drain();
            bool Active(string id) => Player().Quests!.Any(q => q.QuestId.Equals(id, StringComparison.OrdinalIgnoreCase));
            Expect(Active("q110150") && Active("B110001") && !Active("q110101"), $"first quests: {string.Join(",", Player().Quests!.Select(q => q.QuestId))}");
            int started = Player().Quests!.Count;
            await server.SendQuestsAsync(session, CancellationToken.None);
            int limited = OpActivitySystem.Login(data, Player(), DateTimeOffset.UtcNow).OfType<StateRpc>().Sum(m =>
                ActorRpcPacket.Parts(ActorRpcPacket.Block(m.Function, CharacterSystem.PlayerStateFunctionCount, w => m.Args(new RpcWriter(w)))));
            int lastDrain = await Drain();
            Expect(limited > 2 && lastDrain == 18 + limited + CosmeticSystem.Login(data, Player()).Count + SceneSystem.Login(data, Player(), DateTimeOffset.UtcNow).Count() && // zones of the map (F-357); clocks (F-356); tycoon ranking (F-341); what the account has unlocked (F-321); the notice beside the UID (F-268); the seasons of the abyss (F-254); tycoon balance (F-238); limited events in parts (F-233); events: saved claims, hunter's path and the two of the combat pass (F-231); the quests in progress go before (F-217): two profile lists, affinity, dice boards, garage, quick bar, achievement component, activity and its record
                 Player().Quests!.Count == started, $"nothing to start at the second login ({lastDrain}, {limited} of limited events)");
            Expect(await Call(4, QuestSystem.AcceptFn, w => w.Name("q110102")) == 0, "quest without its previous one");
            Expect(await Call(4, QuestSystem.SetTrackFn, w => w.Name("B110001").Bool(false)) == 1 && Player().TrackedQuest == "B110001", "tracking");
            Expect(await Call(4, QuestSystem.CancelTrackFn, _ => { }) == 1 && Player().TrackedQuest is null, "tracking cancelled");
            Expect(await Call(4, QuestSystem.SetTrackFn, w => w.Name("None").Bool(true)) == 1 && Player().TrackedQuest == "q110150", $"main quest restored: {Player().TrackedQuest}");
            Expect(await Call(4, QuestSystem.SetTrackFn, w => w.Name("B110001").Bool(false)) == 1 && Player().TrackedQuest == "B110001", "tracking after restoring");
            Expect(await Call(4, ShopSystem.QueryLimitsFn, _ => { }) == 1, "store limits without purchases");
            Expect(PlayerRecords.LiveRows("quest", Player(), data).Count == 0 && PlayerRecords.LiveRows("BigWorld", Player() with { WorldFlags = null }, data).Count == 0 &&
                PlayerRecords.BuildMain(Player(), data: data).Length < PlayerRecords.BuildMain(Player(), QuestProgress.Diagnostic.AllQuestsAndWorld, data: data).Length, "no quest marked as done");
            Expect(await Call(4, QuestSystem.UpdateProgressFn, w => w.Name("B110001").Name("99").Int32(1).Bool(true)) == 0, "unknown objective");
            Expect(await Call(4, QuestSystem.UpdateProgressFn, w => w.Name("B110001").Name("1").Int32(1).Bool(true)) >= 6 && !Active("B110001") &&
                Player().CompletedQuests!.Contains("B110001") && Active("B110002"), "quest chain");
            Expect(await Call(4, QuestSystem.UpdateProgressFn, w => w.Name("B110001").Name("1").Int32(1).Bool(true)) == 0, "finished quest again");

            // Account level: 200 exp leave level 1; its reward waits until it is claimed (F-231); level 9 opens the main story.
            options.Database.Update("check", p => p with { RoleExp = data.RoleLevels[1].UpgradeExp - 50 });
            long fons = Has("Fons");
            int sent = await Call(3, ExplorationSystem.ActivateTeleportFn, w => w.Name(data.TeleportPoints.Values.First(t =>
                t.RewardId == "drop_MapTransfer" && Player().Teleports!.All(o => o.PointId != t.Id)).Id));
            Expect(sent >= 2 && Player().RoleLevel == 2, $"account level: {sent} messages, level {Player().RoleLevel}");
            fons = Has("Fons");
            Expect(EventSystem.ReadyLevels(data, Player()).SequenceEqual([1, 2]) && await Call(4, EventSystem.LevelFn, w => w.Int32(3).EmptyArray()) >= 2 && Has("Fons") > fons, "account level reward");
            fons = Has("Fons");
            Expect(await Call(4, EventSystem.LevelFn, w => w.Int32(3).EmptyArray()) == 0 && Has("Fons") == fons, "account level reward twice");
            options.Database.Update("check", p => QuestSystem.StartPending(data, p with { RoleLevel = 9 }, []));
            Expect(Active("q110101"), "main story at level 9");

            // What was collected must be in the login records: they grow with it.
            bool Bit(string table, Collectible c, int column) => PlayerRecords.LiveRows(table, Player(), data)
                .Any(r => r[0].Int == c.Index / 64 && (r[column].Int >> (c.Index % 64) & 1) == 1);
            Expect(Bit($"StaticOracleStoneDataRec_{stone.Item.AreaId}", stone.Item, 1), "stone record");
            Expect(chest.Item.Kind == "Common" && Bit($"StaticTreasureBoxDataRec_{chest.Item.AreaId}", chest.Item, 1) &&
                Bit($"StaticTreasureBoxDataRec_{chest.Item.AreaId}", chest.Item, 2), "chest record");
            Expect(PlayerRecords.BuildMain(Player(), data: data).Length > PlayerRecords.BuildMain(Player() with { Collected = [] }, data: data).Length, "login records");
            var before = Player();
            options.Database = Open();
            Expect(Differences(before, Player()) == "", $"account after reopening: {Differences(before, Player())}");
            if (failures.Count > 0) foreach (string line in lines.TakeLast(40)) log($"    {line}");
        }
        finally { File.Delete(path); }
        foreach (string failure in failures) log($"  {failure}");
        log($"{(failures.Count == 0 ? "PASS" : "FAIL")} stones, chests, teleports, loot, quests and account level (with refusals)");
        return failures.Count == 0;
    }

    /// <summary>The client names the state component by path; the abilities behind it in the same bunch must still be read (F-198).</summary>
    static async Task<IReadOnlyList<string>> NamedComponentFailuresAsync()
    {
        var failures = new List<string>();
        var confirmed = new List<(ulong Pawn, ushort Key)>();
        int abilities = 0;
        var router = new WorldRpcRouter(_ => { }, clock: _ => 100,
            onAbilities: (_, _, calls) => { abilities += calls.Count(c => AbilitySystem.Activation(c) is { Handle: 100, Key: 9 }); return Task.CompletedTask; },
            onKeys: (_, pawn, keys) => { confirmed.AddRange(keys.Select(k => (pawn, k))); return Task.CompletedTask; });
        var session = new WorldSession(new IPEndPoint(IPAddress.Loopback, 1), null!, 1) { FormationPawns = [new(5, 6, "1051", 1, 1)] };
        session.Abilities[1202] = new AbilitySystem.State("1051", 6, 100, []);
        static void State(BitWriter w, ushort? key)
        {
            var body = new BitWriter();
            body.WriteBit(true); body.WriteBits(3, 7); body.WriteBits(0, 62);
            body.WriteUInt32(BitConverter.SingleToUInt32Bits(99.5f));
            body.WriteBits(0b10, 2); body.WriteBit(key is not null); body.WriteBit(false);
            if (key is { } value) body.WriteUInt16(value);
            body.WriteBit(true);
            w.WriteBits((ulong)TutorialSystem.EnterStateToServerFn, 3); w.WritePackedUInt32((uint)body.Position); w.WriteBitsFrom(body.ToRawBytes(), body.Position);
        }
        var states = new BitWriter();
        State(states, 7); State(states, null); State(states, 0x2345);
        var use = new BitWriter();
        use.WriteBits(49, 6); use.WritePackedUInt32(53);
        use.WriteBit(true); use.WriteInt32(100); use.WriteBits(0b11, 2); use.WriteBit(true); use.WriteBit(false); use.WriteUInt16(9);
        var w = new BitWriter();
        w.WriteBits(0, 2); w.WritePackedUInt64(1); w.WriteByte(5); w.WritePackedUInt64(6);
        byte[] name = System.Text.Encoding.UTF8.GetBytes(TutorialSystem.StateComponentName + "\0");
        w.WriteInt32(name.Length); w.WriteBytes(name); w.WriteUInt32(0x12345678);
        w.WritePackedUInt32((uint)states.Position); w.WriteBitsFrom(states.ToRawBytes(), states.Position);
        w.WriteBits(0, 2); w.WritePackedUInt64(1202);
        w.WritePackedUInt32((uint)use.Position); w.WriteBitsFrom(use.ToRawBytes(), use.Position);
        await router.HandlePayloadAsync(session, w.ToRawBytes(), 0, w.Position, 5, true);
        if (!confirmed.SequenceEqual(new (ulong, ushort)[] { (6, 7), (6, 0x2345) })) failures.Add($"state keys: {string.Join(", ", confirmed)}");
        if (abilities != 1) failures.Add("ability behind a component named by path");
        return failures;
    }

    /// <summary>Official bits of the raven messages and stamina values of the capture, against what Mint writes.</summary>
    /// <summary>Weapons, balance and the clock of the fight against official messages of the MANISH fight (F-222 to F-224).</summary>
    static IEnumerable<string> FightFailures(GameDataManager data)
    {
        const string Stop = "050000000208000000020000000C08000000060000000000", Go = "050000000208000000000000000C08000000060000000000";
        bool? Pause(string hex) => HybridClock.ReadPause(new BitReader(Convert.FromHexString(hex)), 177);
        if (Pause(Stop) != true || Pause(Go) != false) yield return "pause messages";
        var clock = new HybridClock();
        clock.Set(true, 10);
        if (clock.Now(12) != 10) yield return "the clock of the fight runs while stopped";
        clock.Set(true, 12); clock.Set(false, 14); clock.Set(false, 15);
        if (clock.Now(20) != 16) yield return $"clock after a stop: {clock.Now(20)}";
        clock.Set(true, 20);
        if (clock.Now(100) != 81) yield return $"clock that nobody starts again: {clock.Now(100)}";

        string Weapon(ulong pawn, ulong mesh, bool hidden) { var w = new BitWriter(); ActorPropertyPacket.WriteActorContentBlock(w, WeaponSystem.Fields(pawn, mesh, hidden)); return $"{w.Position}:{Hex(w)}"; }
        if (Weapon(505380, 505460, false) != "216:370A50084352360F04928C8CCC223D9B4723299B87632449D93C00") yield return $"weapon: {Weapon(505380, 505460, false)}";
        if (Weapon(505398, 505456, true) != "225:7F0A20A81086B66C1E08241919994578368F465B360FC748DAB2790000") yield return $"weapon put away: {Weapon(505398, 505456, true)}";
        if (data.PlayableCharacters.Where(c => !data.Weapons.ContainsKey(c.CharacterId)).Select(c => c.CharacterId).ToList() is var bare && bare.Any(c => c != "1020")) yield return $"without weapon: {string.Join(",", bare)}";

        var asked = BalanceSystem.ReadTargets(new BitReader(Convert.FromHexString("030000003E08000000060000000600A08927CB3EE587726836F1A8A6D1BBB70F000000000000000000000000")), 349);
        if (asked.Count != 1 || data.Balance.Boss(["q110083"]) is not { Max: 70 } boss) { yield return $"boss asked: {asked.Count}"; yield break; }
        var state = new BalanceSystem.State();
        string Said(BalanceSystem.Change? change) { var w = new BitWriter(); if (change is not null) BalanceSystem.Write(w, change); return $"{w.Position}:{Hex(w)}"; }
        var met = state.Meet(asked[0], boss);
        if (Said(met) != "3904:05000A00000040134F967DCA0FE5D06CE2514DA3776F1F0000000000000000000000800B00008020B134B634BABCA9BC39BAB2B6A1B736B837B732373A000000008003000000060000004D6178485000000000000400000000401C4A00000000140000009AC2F090A0A8CADAE000000000000800000000803894000000001000000004D1AD010000000010000000000080060100000048000000A872130B636B0AC30300000000200000000000601402000000D000000050E52616C6D614864755D6060700000000400000000000C02804000000A0010000A0CA4D2C8C6DA84E4EAECC8D0E00000000800000000000805108000000C002000040959B5818DB145C59191900000000000100000058393E10000000400100000068E2C9B24FF9A11C9A4D3CAA69F4EEED0300000000000000000000000001000030859656C64636F4D606F7E656E646070000000040000000C0010000A0290C6F0A2DAD8C8D8C288C2E0C0000000080000000000000000000000000050000405318DE145A5A191B9910DBDBD8DAD05B9D1B1D000000000001000000000000000000000009000080A630BC24B734BA29B4B4323632A230BA300000000000020000000000000000000000120000004D6178496E6974426C6F636B436F756E740000000000040000000000000000000000") yield return $"boss met: {Said(met)}";
        if (state.Meet(asked[0], boss) is not null) yield return "boss met twice";
        if (Math.Abs(data.Balance.AttackValue(1761) - 0.194f) > 1e-4 || state.Hit(asked[0], data.Balance.AttackValue(1761), 0).Change is not { Current: > 69.80f and < 69.81f }) yield return "balance of a hit";
        var (fall, broke) = state.Hit(asked[0], 70, 100);
        if (!broke || fall is not { Broken: true, Current: 0 } || state.Hit(asked[0], 5, 100).Change is not null) yield return "broken enemy";
        // The official message carries 0.729 already recovered.
        if (fall is not null && Said(fall with { Current = BitConverter.UInt32BitsToSingle(0x3F3AAC08) }) != "1073:03000A00000040134F967DCA0FE5D06CE2514DA3776F1F0000000000000000000000800B00008020B134B634BABCA9BC39BAB2B6A1B736B837B732373A0000000000010000000E00000042616C616E636564537461746500000000000100000001000000001A000000AADCC4C2D886EAE4E4CADCE80000000000080000001058757E0000000000") yield return $"broken: {Said(fall)}";
        if (fall is not null && (state.Recover(fall.Foe, 101) is not { Broken: null, Current: > 7.7f and < 7.8f } || state.Recover(fall.Foe, 110) is not { Broken: false, Current: 70 } || state.Recover(fall.Foe, 111) is not null)) yield return "recovery";
        if (data.Balance.Find(320_000, ["q110083"]) is not { Max: 25, Speed: 5 } || data.Balance.Find(100_000, []) is not { Max: 8 } || data.Balance.Find(816, []) is not { Max: 8, Speed: 1.6f }) yield return "enemies by health";

        static string Hex(BitWriter w) => Convert.ToHexString(w.ToRawBytes().AsSpan(0, (w.Position + 7) / 8));
    }

    static IEnumerable<string> SampleFailures()
    {
        string Bits(Action<RpcWriter> write) { var w = new BitWriter(); write(new RpcWriter(w)); return $"{w.Position}:{Convert.ToHexString(w.ToRawBytes())[..((w.Position + 7) / 8 * 2)]}"; }
        if (Bits(w => w.HottaInts(83).Object(147391)) != "106:010000000000A6000000FEFD4300") yield return $"message 83: {Bits(w => w.HottaInts(83).Object(147391))}";
        if (Bits(w => w.Object(147391).Int32(0)) != "26:FFFE2100") yield return $"interaction finished: {Bits(w => w.Object(147391).Int32(0))}";
        if (Bits(w => w.Name("001").Name("OracleStone")) != "260:11000000C0C0C40000000000C4000000F0241736C6563645F7E656060000000000") yield return $"tip: {Bits(w => w.Name("001").Name("OracleStone"))}";

        // The path that Mint exports must read back as the one the client sent.
        var request = new BitWriter();
        new RpcWriter(request).Actor("/Game/Cell", "World", "PersistentLevel", "BP_Stone_C_1");
        var reader = new RpcReader(new BitReader(request.ToRawBytes()), request.Position);
        reader.Actor();
        var export = new BitWriter();
        ulong next = 1001;
        reader.Target!.Export(export, _ => next += 2);
        var back = new BitReader(export.ToRawBytes());
        for (int i = 0; i < 4; i++) if (back.ReadPackedUInt64() != 1003u + 2u * (ulong)i || back.ReadByte() != 7) yield return "exported path";
        if (back.ReadPackedUInt64() != 0 || back.ReadInt32() != 11) yield return "exported path end";

        // One dodge: 130 to 115, still for a moment, then 14.06 per second running and twice as much walking.
        var stamina = new StaminaSystem.State();
        long at = 100_000;
        if (!stamina.Spend(15, at) || stamina.Spend(2, at) || stamina.Tick(at).Value != 113) yield return "stamina cost";
        if (Math.Abs(stamina.Tick(at + 1100).Value - 127.06f) > 1.5f) yield return $"stamina running: {stamina.Tick(at + 1100).Value}";
        if (!stamina.Tick(at + 5000).Full || !stamina.Spend(15, at + 6000)) yield return "stamina full";
        byte[] call = Convert.FromHexString("D101864801000028B22B73A373697A73A30B3B2B7381620BCB2B9373197A6B6B7B737399A2932B733BA3431B7A9BA303000000004880B07F150000000300000000006400000020547696E60600000000800100000000000000000000B067808D6FA144");
        if (StaminaSystem.Cost(call, 0, 792) != 2) yield return "stamina event of the capture";
        if (StaminaSystem.Cost(Convert.FromHexString("CA5985324B0200012C00000018C9BDB9D115D9859195010000000038256A7A704F0CE20CFCD7DADF15D9256CFD97EC20313EFC4DF61700000000000000000000000000000000000000000000FE27447F01550000803F0DC4F2A22B027041"), 0, 752) != 15) yield return "dodge of the capture";
    }
}
