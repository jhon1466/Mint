using System.Net;
using System.Net.Sockets;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Gate;
using Mint.GameServer.Systems;
using Mint.Protocol.Gate;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

public sealed partial class WorldServer
{
    /// <summary>
    /// Offline check of the anomaly system: tables, all the ways of completing one, rewards once, comments, radar,
    /// advanced anomalies over the dungeon protocol, records, achievements, tasks, marks, an old account and the red door (F-273).
    /// </summary>
    internal static async Task<bool> RunVisionCheckAsync(GameDataManager data, Action<string> log)
    {
        string path = Path.Combine(Path.GetTempPath(), $"mint-vision-{Guid.NewGuid():N}.db");
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        try
        {
            Expect(data.Vision.Visions.Count == 48 && data.Vision.Advanced.Count == 13 && data.Vision.Awards.Count == 9, $"vision tables: {data.Vision.Visions.Count} normal, {data.Vision.Advanced.Count} advanced, {data.Vision.Awards.Count} rewards");
            Expect(data.Vision.Souls.Count == 29 && data.Vision.Comments.Count == 42, $"souls {data.Vision.Souls.Count}, comments {data.Vision.Comments.Count}");
            Expect(data.World.Achievements.Values.Count(a => a.Type == "VisionComplete") == 49, "49 achievements of anomalies");
            var guide = data.World.GuideTasks.Where(t => t.Objective == "VisionCompleted" || (t.Objective == "CloneCompleted" && t.Target == "AdvVision")).ToList();
            Expect(guide.Count == 11, $"guide tasks of anomalies: {guide.Count}");
            Expect(data.Clones.Clones.Count == 27 && data.Vision.Dungeons.Count == 13 && data.Vision.Advanced.Values.All(a => data.Vision.Dungeons.TryGetValue(a.Id, out var c) && c.Kind == "AdvVision" && c.Nodes.Count == a.Difficulties), "advanced anomalies in the dungeon tables");
            var unresolved = data.Vision.Visions.Values.Where(v => v.DropId.Length > 0 && v.DropId != "None" &&
                RewardSystem.Resolve(data, v.DropId, 60, data.WorldLevel(60), new Random(1)) is not { Count: > 0 }).ToList();
            Expect(unresolved.Count == 0, $"every anomaly reward resolves (all 48): {string.Join(",", unresolved.Select(v => $"{v.Id}={v.DropId}"))}");
            var boss08Drop = RewardSystem.Resolve(data, "drop_Vision_Boss08", 60, data.WorldLevel(60), new Random(1));
            Expect(boss08Drop is not null && boss08Drop.Any(r => r.ItemId == "fork_Butterfly" && r.Amount == 1), "Vision_Boss08 resolves fork_Butterfly x1");
            Expect(RewardSystem.Resolve(data, "drop_DoesNotExist", 60, data.WorldLevel(60), new Random(1)) is null, "unknown drop still refused");
            Expect(VisionSystem.PockmonOf(data, "BP_HTPockmonActor_C_1") is null, "generic BP_HTPockmonActor_C is not mapped");
            // Names that the level gives to its actors: they do not always repeat their class (E-50).
            Expect(VisionSystem.PockmonOf(data, "BP_HTPockmonActor_C_UAID_B082E23FEE726CF902_1377869477") == "Vision_Mirror" &&
                VisionSystem.PockmonOf(data, "BP_HTPockmonActor_C_UAID_B082E23FEE722DF502_1720379163") == "Vision_Mirror" &&
                VisionSystem.PockmonOf(data, "BP_HTPockmonActor_C_1") is null, "the two mirrors by their name in the level, and no other actor of that name");
            Expect(VisionSystem.PockmonOf(data, "BP_Projector_Anomaly_C_1") == "Vision_Projector_01" &&
                VisionSystem.PockmonOf(data, "BP_Projector_Time_Anomaly_C_1") == "Vision_Projector_Time_01", "projector anomalies stay distinct");

            PlayerDatabase Open() => new("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, starter: RewardSystem.DefaultStarter);
            var options = new WorldReplicationOptions { GameData = data, Database = Open() };
            options.SetPlayerUid("check");
            var lines = new List<string>();
            var server = new WorldServer(0, lines.Add, options) { _udp = udp };
            options.GetPlayerProfile();
            PlayerProfile Player() => options.GetPlayerProfile()!;
            long Has(string id) => Player().Items?.FirstOrDefault(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase))?.Amount ?? 0;
            // An account that finished the red door before Mint had the system, with the marks that the log shows.
            options.Database.Update("check", p => p with
            {
                RoleLevel = 60,
                Characters = [.. (p.Characters ?? []).Select(c => c with { Level = 60 })],
                WorldFlags = new Dictionary<string, WorldFlag> { ["Door_Room1-2_Load"] = new(0), ["Door_LastCorridor_Load"] = new(0), ["Door_Step_10"] = new(0) },
            });
            var session = new WorldSession((IPEndPoint)sink.Client.LocalEndPoint!, new ControlSessionState(1, 1, 1, new byte[16]), 1)
            {
                Roster = options.GetOwnedCharacters(), Formations = options.GetFormations(), ActivePawnGuid = 6, FormationPawns = [new(5, 6, "1004", 1, 1)],
            };
            var router = new WorldRpcRouter(lines.Add, onRequest: server.HandleRequestAsync);
            var sequences = new Dictionary<int, int>();
            byte[] last = [];
            var received = new List<byte[]>();
            async Task<int> Drain()
            {
                await Task.Delay(15);
                int sent = 0;
                received.Clear();
                while (sink.Available > 0) { sent++; received.Add(last = (await sink.ReceiveAsync()).Buffer); Expect(last.Length <= 1200, "packet size"); }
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
            Action<RpcWriter> Hit(byte[] enemy, float damage, float current, bool lethal, int number = 0, bool helper = false) => rpc =>
            {
                var w = rpc.Raw;
                void Float(float v) { w.WriteByte(12); w.WriteInt32(4); w.WriteUInt32(BitConverter.SingleToUInt32Bits(v)); }
                w.WriteBit(true); w.WriteInt32(1); w.WriteByte(31); w.WriteInt32(4); w.WriteInt32(0);
                w.WriteBit(true); w.WriteUInt16(1); w.WriteByte(8);
                w.WriteInt32(10); w.WriteByte(17); w.WriteInt32(24); w.WriteBytes(new byte[24]);
                Float(damage); Float(current); Float(500); Float(0); Float(0); Float(damage);
                w.WriteByte(8); w.WriteInt32(1); w.WriteByte((byte)(lethal ? 1 : 0));
                for (int i = 0; i < 2; i++) { w.WriteByte(1); w.WriteInt32(4); w.WriteInt32(1); }
                w.WriteInt32(0); w.WriteUInt64(7);
                w.WriteBit(true); w.WriteBits(0, 2); RpcWriter.RawName(w, "1051");
                w.WriteBit(false); w.WriteBit(helper); w.WriteBit(false); w.WriteBytes(enemy); w.WriteInt32(number); w.WriteBytes(new byte[8]);
                if (helper) w.WriteInt32(1);
            };
            async Task<int> Kill(string spawner)
            {
                byte[] enemy = Convert.FromHexString(VisionSystem.SpawnerHex(spawner));
                int packets = await Call(3, CombatSystem.HitFn, Hit(enemy, 400, 500, false));
                packets += await Call(3, CombatSystem.HitFn, Hit(enemy, 400, 100, false));
                packets += await Call(3, CombatSystem.HitFn, Hit(enemy, 1, 1, true));
                return packets;
            }
            // E-117: what an enemy leaves on the ground, from its death to the bag.
            async Task LootAsync()
            {
                int with = 0;
                var unknown = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var (point, waves) in data.Spawners.Points)
                    foreach (string name in waves.SelectMany(w => w))
                    {
                        if (data.LootOf(new FallenEnemy(point, data.Balance.HealthsOf(name).FirstOrDefault())) is not { } group) continue;
                        with++;
                        for (int world = 0; world <= 7; world++)
                            if (RewardSystem.Resolve(data, group, 60, world, new Random(1)) is not { Count: > 0 }) unknown.Add(group);
                    }
                log($"  enemy loot: {with} enemies of {data.Spawners.Count} points leave something; without content: {string.Join(", ", unknown)}");
                Expect(with > 200 && unknown.All(g => g.StartsWith("drop_prisonfight_", StringComparison.Ordinal) || g.StartsWith("drop_DefendAthena_", StringComparison.Ordinal)), $"loot groups without content: {string.Join(", ", unknown)}");

                const string Camp = "5B41C437D248B54E8959424B7501EAE4"; // the one of the report
                List<string[]> Ground() => [.. session.TakenStones.Where(s => s.StartsWith("loot/", StringComparison.Ordinal)).Select(s => s.Split('/'))];
                byte[] enemy = Convert.FromHexString(Camp);
                // Enemies of the steps before this one left theirs too.
                foreach (var old in Ground()) session.TakenStones.Remove(string.Join('/', old));
                for (int i = 0; i < 2; i++)
                {
                    await Call(3, CombatSystem.HitFn, Hit(enemy, 600, 500, false, i));
                    Expect(Ground().Select(g => g[1]).Distinct().Count() == i, "loot before it falls");
                    await Call(3, CombatSystem.HitFn, Hit(enemy, 1, 1, true, i));
                }
                var left = Ground();
                Expect(left.Select(g => g[1]).Distinct().Count() == 2 && left.All(g => g[2] == "drop_Mon_OrdinaryMonMaterial_01") && left.Any(g => g[3].StartsWith("OrdinaryMonMaterial_01", StringComparison.Ordinal)), $"two enemies leave {left.Count} things");
                if (left.Count == 0) return;
                string first = left[0][1];
                foreach (var thing in left.Where(g => g[1] == first))
                {
                    long before = Has(thing[3]);
                    Expect(await Call(4, ExplorationSystem.AddDropItemFn, w => w.Name(thing[2]).Name(thing[3])) >= 1 && Has(thing[3]) > before, $"pick up {thing[3]} x{thing[4]}: {Has(thing[3]) - before}");
                }
                foreach (var thing in Ground()) await Call(4, ExplorationSystem.LeaveDropItemFn, w => w.Text(thing[1]).Name(thing[3]));
                Expect(Ground().Count == 0, "what is left behind is still on the ground");
                long had = Has(left[0][3]);
                await Call(4, ExplorationSystem.AddDropItemFn, w => w.Name(left[0][2]).Name(left[0][3]));
                Expect(Has(left[0][3]) == had, "the same loot twice");

                if (!File.Exists("temp/loot_official.json")) return;
                using var sample = System.Text.Json.JsonDocument.Parse(File.ReadAllText("temp/loot_official.json"));
                var o = sample.RootElement;
                var items = o.GetProperty("Items").EnumerateArray().Zip(o.GetProperty("Amounts").EnumerateArray(), (n, a) => (n.GetString()!, a.GetInt64())).ToList();
                var bits = new BitWriter();
                ExplorationSystem.WriteLoot(new RpcWriter(bits), items, new CombatSystem.NetCharacter(Convert.FromHexString(o.GetProperty("Target").GetString()!), o.GetProperty("TargetBits").GetInt32(), null, null), o.GetProperty("Id").GetString()!);
                Expect(bits.Position == o.GetProperty("Bits").GetInt32() && Convert.ToHexString(bits.ToRawBytes()).Equals(o.GetProperty("Message").GetString(), StringComparison.OrdinalIgnoreCase), $"loot message: {bits.Position} bits, not as the official one");
                log("  loot message compared with the official one, bit by bit");
            }

            // E-53: a guarded chest opens only after all its guards fall; until then nothing said so to the client.
            // E-130, E-131: the door of every boss, the way in, its box and the reward.
            async Task WorldBossesAsync()
            {
                byte[] visit = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];
                var now = DateTimeOffset.UtcNow;
                var visits = new GameplayVisits();
                Outcome? Ask(PlayerProfile p, int function, Action<RpcWriter> args, IReadOnlyCollection<string>? on = null)
                {
                    var b = new BitWriter(); args(new RpcWriter(b));
                    return WorldBossSystem.Handle(data, p, 4, function, new RpcReader(new BitReader(b.ToRawBytes()), b.Position), visits, on ?? [], now);
                }
                Action<RpcWriter> Visit(string id) => w => { w.Name(id); w.Raw.WriteBit(true); w.Raw.WriteBytes(visit); };
                Action<RpcWriter> Leave(string id, bool pending) => w => { Visit(id)(w); w.Bool(pending); };
                List<int> Actions(Outcome? o) => [.. (o?.Messages ?? []).OfType<LayerRpc>().Select(l => l.Action)];
                bool Answers(Outcome? o, int function, string id, bool overlap)
                {
                    if ((o?.Messages ?? []).OfType<StateRpc>().FirstOrDefault(m => m.Function == function) is not { } rpc) return false;
                    var b = new BitWriter(); rpc.Args(new RpcWriter(b));
                    var expected = new BitWriter(); var w = new RpcWriter(expected); Visit(id)(w); if (overlap) w.Bool(true);
                    return b.Position == expected.Position && b.ToRawBytes().SequenceEqual(expected.ToRawBytes());
                }
                var fresh = Player() with { Events = PlayerEvents.Empty, WorldFlags = [] };
                Expect(data.World.Gameplays.Count == 36 && data.World.BossBoxes.Count == 7, $"bosses: {data.World.Gameplays.Count} doors, {data.World.BossBoxes.Count} boxes");
                foreach (var place in data.World.Gameplays.Values)
                    Expect(place.Entry.Length == 0 || data.World.Transfers.ContainsKey(place.Entry), $"{place.Id}: its way in {place.Entry} is not in the tables");
                int doors = 0;
                foreach (var place in data.World.Gameplays.Values.Where(g => g.Id.StartsWith("WorldBoss_", StringComparison.Ordinal)))
                {
                    doors++;
                    var open = fresh;
                    if (place.Conditions.Count > 0)
                    {
                        Expect(Ask(fresh, WorldBossSystem.VisitFn, Visit(place.Id)) is { Player: null } && visits.Open.Count == 0, $"{place.Id} opens before its anomaly");
                        Expect(place.Entry.Length == 0 || Ask(fresh, WorldBossSystem.EnterFn, w => w.Name(place.Id)) is { Player: null }, $"{place.Id}: in before its anomaly");
                        foreach (var c in place.Conditions) open = VisionSystem.Complete(data, open, c.Flag, "check", now, new Random(1)).Player!;
                    }
                    var came = Ask(open, WorldBossSystem.VisitFn, Visit(place.Id));
                    Expect(Actions(came).SequenceEqual([39]) && Answers(came, 205, place.Id, true), $"{place.Id}: its place does not load");
                    Expect(Actions(Ask(open, WorldBossSystem.VisitFn, Visit(place.Id))).Count == 0, $"{place.Id}: loaded twice");
                    Expect(Ask(open, WorldBossSystem.LeaveFn, Leave(place.Id, true)) is { Messages.Count: 0 } && visits.Open.Count == 1, $"{place.Id}: only what was pending");
                    if (place.Entry.Length > 0)
                    {
                        Expect(Ask(open, WorldBossSystem.EnterFn, w => w.Name(place.Id)) is { } into && into.Messages is [TransferOrder { LoadingType: 4 } way] && way.Id == place.Entry, $"{place.Id}: no way in");
                        var kept = Ask(open, WorldBossSystem.LeaveFn, Leave(place.Id, false));
                        Expect(Actions(kept).Count == 0 && Answers(kept, 299, place.Id, false) && visits.Open.Count == 1, $"{place.Id}: its place goes away with the player inside");
                        Expect(WorldBossSystem.Sent(data, open, visits, place.Entry, now).Count == 0 && WorldBossSystem.Sent(data, open, visits, "WorldBoss_19_Exit", now).Count == 1 && visits.Open.Count == 0, $"{place.Id}: its place stays after the player comes out");
                        Ask(open, WorldBossSystem.VisitFn, Visit(place.Id));
                    }
                    var gone = Ask(open, WorldBossSystem.LeaveFn, Leave(place.Id, false));
                    Expect(Actions(gone).SequenceEqual([40]) && Answers(gone, 299, place.Id, false) && visits.Open.Count == 0, $"{place.Id}: its place does not go away");
                    string layer = place.Layers.First(l => l.Map.Equals(QuestSystem.BigWorld, StringComparison.OrdinalIgnoreCase)).Layer;
                    Expect(Actions(Ask(open, WorldBossSystem.VisitFn, Visit(place.Id), [layer])).Count == 0 && Actions(Ask(open, WorldBossSystem.LeaveFn, Leave(place.Id, false))).Count == 0, $"{place.Id}: takes a layer that was not its own");
                }
                Expect(doors == 6, $"{doors} doors of bosses");

                // By the network, boss by boss.
                Action<RpcWriter> Yes(ulong box) => w => { w.Raw.WriteBit(true); w.Raw.WriteUInt16(0); w.Raw.WriteInt32(0); w.Raw.WriteInt32(75); w.Object(box); };
                int Energy() => (int)CityStaminaSystem.Now(data, Player(), "Stamina", DateTimeOffset.UtcNow).Value;
                string Rows(string table) => string.Join(",", PlayerRecords.LiveRows(table, Player(), data).Select(r => r[0].Text));
                Expect(Rows("MonsterDropBoxRecord") == "" && Rows("MapExploreBossRec") == "", "bosses already counted");
                foreach (var info in data.World.BossBoxes.Values)
                {
                    options.Database!.Update("check", p => CityStaminaSystem.Give(data, p, "Stamina", 100, DateTimeOffset.UtcNow, []));
                    await Kill(info.Point);
                    if (!session.BossBoxes.TryGetValue(info.Id, out var box)) { Expect(false, $"{info.Id} leaves no box"); continue; }
                    int before = Energy();
                    int value = ExplorationProgress.Areas(Player(), data).First(a => a.Area == info.Area).Value;
                    Expect(await Call(4, WorldBossSystem.CommonFn, Yes(999999)) == 0 && Energy() == before, $"{info.Id}: a box that is not there");
                    Expect(await Call(4, WorldBossSystem.CommonFn, Yes(box.Actor)) >= 3 && Energy() == before - 60, $"{info.Id}: energy {before} -> {Energy()}");
                    Expect(await Call(4, WorldBossSystem.CommonFn, Yes(box.Actor)) == 0 && Energy() == before - 60, $"{info.Id}: paid twice");
                    Expect(Rows("MonsterDropBoxRecord").Contains(WorldBossSystem.RecordId(info), StringComparison.Ordinal) && Rows("MapExploreBossRec").Contains(info.Point, StringComparison.Ordinal), $"{info.Id}: records");
                    Expect(ExplorationProgress.Areas(Player(), data).First(a => a.Area == info.Area).Value == value + 20, $"{info.Id}: exploration");
                }
                Expect(ExplorationProgress.Counts(Player(), data).Any(c => c is ("003Boss_15_BP_WorldBoss", 1)), "the official count of the boss 15");
                Expect(GuideTasks.Progress(Player(), data).First(t => t.Task.Id == "AD4005").Done == 1, "guide task of the bosses");
                // Without energy nothing is paid, and the box is still there.
                var last = data.World.BossBoxes.Values.First();
                await Kill(last.Point);
                options.Database!.Update("check", p => CityStaminaSystem.Consume(data, p, "Stamina", Energy(), DateTimeOffset.UtcNow, []).Player);
                var poor = Player();
                Expect(await Call(4, WorldBossSystem.CommonFn, Yes(session.BossBoxes[last.Id].Actor)) >= 1 && TycoonSystem.Count(Player(), "BossBox:" + last.Id) == TycoonSystem.Count(poor, "BossBox:" + last.Id) && session.BossBoxes[last.Id].Taken == 0, "a box without energy");
                log($"  bosses of the world: {doors} doors and {data.World.BossBoxes.Count} boxes");
            }

            Action<RpcWriter> Common(int type, string? actor) => w =>
            {
                w.Raw.WriteBit(true); w.Raw.WriteUInt16(0); w.Raw.WriteInt32(0); w.Raw.WriteInt32(type);
                if (actor is null) w.Default(); else w.Actor("/Game/Maps/Cell", "XL_map_bigworld_test", "PersistentLevel", actor);
            };

            // E-134: scenes of the objects that take time to open.
            async Task ScenesAsync()
            {
                // The official order (27/12, 1312.19), bit by bit: 229 bits from the 19th of the message.
                var official = System.Numerics.BigInteger.Parse("08a463ed8c800000000000000000a0600000050000000002000000018e8165d", System.Globalization.NumberStyles.HexNumber) >> 19;
                var order = new BitWriter();
                ExplorationSystem.WriteScene(order, 6, BitConverter.UInt32BitsToSingle((uint)((official >> 192) & 0xffffffff)));
                byte[] raw = order.ToRawBytes();
                Expect(order.Position == 229 && Enumerable.Range(0, 229).All(i => (raw[i / 8] >> (i % 8) & 1) == (int)((official >> i) & 1)), $"scene of the official server: {order.Position} bits");
                foreach (var c in data.World.Collectibles.Values.Where(c => c.Actor.Length > 0))
                    Expect(ExplorationSystem.SceneSeconds(c.Actor) == (c.Kind != "Common" ? 0 : c.Actor.Contains("SafeBox", StringComparison.Ordinal) ? 5 : 6), $"{c.Actor}: scene of {ExplorationSystem.SceneSeconds(c.Actor)} s");
                var before = Player();
                var chest = data.World.Collectibles["Lv2_TreasureBox_003_011"];
                options.Database!.Update("check", p => p with { Collected = [ExplorationSystem.UnlockedMark + chest.Id] });
                await Call(3, ExplorationSystem.InteractFn, At(chest.Actor));
                var begun = session.Scenes[chest.Actor];
                session.SceneBroken(begun.StartedMs + 100);
                Expect(session.Scenes.ContainsKey(chest.Actor), "a scene that did not begin still opens the chest");
                session.SceneBroken(begun.StartedMs + 5900);
                Expect(session.Scenes.ContainsKey(chest.Actor), "a scene that is over still opens the chest");
                session.SceneBroken(begun.StartedMs + 3000);
                Expect(session.Scenes.IsEmpty && Player().Collected!.All(c => c != chest.Id), "a scene left half way leaves the chest shut");
                // A client that never asks: the chest opens by itself, once.
                server.SceneMarginMs = 100;
                await Call(3, ExplorationSystem.InteractFn, At(chest.Actor));
                for (int i = 0; i < 450 && Player().Collected?.Contains(chest.Id) != true; i++) await Task.Delay(20);
                await Drain();
                Expect(Player().Collected?.Count(c => c == chest.Id) == 1 && session.Scenes.IsEmpty, "a chest without an answer opens by itself");
                server.SceneMarginMs = 2500;
                options.Database!.Update("check", _ => before);
            }

            // E-133: the character bends down to take what the game marks as "pick up" (EHTPlayerInteractAnimType), never for ravens or the big chests.
            async Task PickUpAnimationAsync()
            {
                var official = new BitWriter();
                ExplorationSystem.WritePickUp(new RpcWriter(official), 177535);
                byte[] bits = official.ToRawBytes();
                Expect(official.Position == 29 && bits.Take(3).SequenceEqual(new byte[] { 0xff, 0xab, 0x29 }) && (bits[3] & 0x1f) == 0x0a, $"order of the official server: {official.Position} bits {Convert.ToHexString(bits)}");
                int Orders(string end) => received.Select(p => ReadCall(p, 5, CharacterSystem.PawnFunctionCount - 1)).Count(c => c.StartsWith("170 ", StringComparison.Ordinal) && c.EndsWith(end, StringComparison.Ordinal));
                var before = Player();
                foreach (string family in (string[])["ChameleonBox_", "CharacterUpBox_", "FurnitureBox_", "HunterBox_", "PropBox_Geft_"])
                {
                    string actor = data.World.ByActor.First(x => x.Value.Kind == "Envir" && x.Key.StartsWith(family, StringComparison.OrdinalIgnoreCase) && Player().Collected?.Contains(x.Value.Id) != true).Key;
                    await Call(3, ExplorationSystem.InteractFn, At(actor));
                    Expect(received.Count(p => ReadControllerCall(p).StartsWith("105 ", StringComparison.Ordinal)) == 1 && Orders("/" + actor) == 1 &&
                        received.Select(p => ReadControllerCall(p) is var c && c == "another channel" ? ReadCall(p, 5, CharacterSystem.PawnFunctionCount - 1) : c).Select(c => c.Split(' ')[0]).Where(c => c is "105" or "135" or "128" or "170")
                            .SequenceEqual(["105", "135", "128", "170"]), $"{actor}: picked up with {Orders("")} animations: {string.Join(" | ", received.Select(p => ReadControllerCall(p) is var c && c == "another channel" ? "pawn " + ReadCall(p, 5, CharacterSystem.PawnFunctionCount - 1) : c))}");
                    await Call(3, ExplorationSystem.InteractFn, At(actor));
                    Expect(Orders("") == 0, $"{actor}: refused, without animation");
                }
                string raven = data.World.ByActor.First(x => x.Value.Kind == "OracleStone").Key;
                foreach (string actor in (string[])[raven])
                {
                    await Call(3, ExplorationSystem.InteractFn, At(actor));
                    Expect(received.Count > 2 && Orders("") == 0, $"{actor}: {Orders("")} animations");
                }
                options.Database!.Update("check", _ => before);
            }

            async Task GuardedChestsAsync()
            {
                var guarded = data.World.Collectibles.Values.Where(c => c.NeedUnlock).ToList();
                Expect(guarded.Count == 89 && data.World.GuardedBy.Count == 89 && guarded.All(c => c.Guards.Length == 32 && c.GuardCount is >= 1 and <= 5 && c.Cell.Length > 0 && c.Actor.Length > 0),
                    "each of the 89 guarded chests knows its guards");
                bool Bit(Collectible c, int column) => Gate.PlayerRecords.LiveRows("StaticTreasureBoxDataRec_" + c.AreaId, Player(), data)
                    .Any(r => r[0].Int == c.Index / 64 && (r[column].Int >> (c.Index % 64) & 1) == 1);
                async Task KillOne(Collectible c, int number, bool helper = false)
                {
                    byte[] group = Convert.FromHexString(c.Guards);
                    await Call(3, CombatSystem.HitFn, Hit(group, 600, 500, false, number, helper));
                    await Call(3, CombatSystem.HitFn, Hit(group, 1, 1, true, number, helper));
                }
                async Task<int> Notices(bool due = false)
                {
                    await Task.Delay(ChestNoticeMs + 60);
                    for (int i = 0; due && sink.Available == 0 && i < 100; i++) await Task.Delay(20); // a busy PC sends it later
                    return await Drain();
                }
                // The chest of the report (four guards), one of a single guard whose flag says no automatic unlock, and one that hides.
                foreach (string id in new[] { "Lv2_TreasureBox_003_011", "Lv2_TreasureBox_002_023", "Lv3_TreasureBox_004_007" })
                {
                    var chest = data.World.Collectibles[id];
                    Expect(await Call(3, ExplorationSystem.InteractFn, At(chest.Actor)) == 1 && Player().Collected?.Contains(id) != true, $"{id} is locked at first");
                    for (int i = 0; i < chest.GuardCount - 1; i++) await KillOne(chest, i);
                    if (chest.GuardCount > 1)
                    {
                        await KillOne(chest, 0); // the same one again
                        await KillOne(chest, 0, helper: true);
                    }
                    Expect(!ExplorationSystem.IsUnlocked(Player(), chest) && await Notices() == 0, $"{id} stays locked with a guard alive");
                    await KillOne(chest, chest.GuardCount - 1);
                    Expect(ExplorationSystem.IsUnlocked(Player(), chest) && Bit(chest, 2) && !Bit(chest, 1), $"{id} unlocked and not open");
                    Expect(await Notices(due: true) == 1, $"{id}: one notice");
                    string read = ReadControllerCall(last);
                    Expect(read == $"106 {chest.Cell}/XL_map_bigworld_test/PersistentLevel/{chest.Actor}", $"{id}: the game reads the notice as '{read}'");
                    session.Battle.Respawned(chest.Guards);
                    for (int i = 0; i < chest.GuardCount; i++) await KillOne(chest, i);
                    Expect(await Notices() == 0, $"{id}: no second notice");
                    options.Database = Open(); // it is still unlocked after leaving the game
                    // E-134: the interaction only begins the scene of the die; the game asks to open the chest when it is over.
                    Expect(await Call(3, ExplorationSystem.InteractFn, At(chest.Actor)) == 2 && ReadControllerCall(received[0]) == "128 alone" && ReadControllerCall(received[1]) == "another channel" &&
                        session.Scenes.ContainsKey(chest.Actor) && Player().Collected?.Contains(id) != true, $"{id}: scene told as {string.Join(",", received.Select(ReadControllerCall))}");
                    Expect(await Call(4, WorldFlagSystem.CommonFn, Common(ExplorationSystem.TurnEndType, null)) == 0 && Player().Collected?.Contains(id) != true, $"{id}: the turn of the die opens nothing");
                    Expect(await Call(4, WorldFlagSystem.CommonFn, Common(ExplorationSystem.OpenChestType, chest.Actor)) > 4 && Player().Collected!.Count(c => c.EndsWith(id, StringComparison.Ordinal)) == 1 &&
                        Bit(chest, 1) && Bit(chest, 2) && session.Scenes.IsEmpty, $"{id} opened once");
                    // E-55: it opens and dissolves when told; the official chest of 1317.98: opened and finished, without another confirmation.
                    var order = received.Select(ReadControllerCall).Select(c => c.Split(' ')[0]).Where(c => c is "105" or "135" or "128").ToList();
                    Expect(order.SequenceEqual(["105", "135"]) && received.Select(ReadControllerCall).Any(c => c.StartsWith("105 ", StringComparison.Ordinal) && c.EndsWith("/" + chest.Actor, StringComparison.Ordinal)),
                        $"{id}: opening told as {string.Join(",", received.Select(ReadControllerCall))}");
                    var paid = Player();
                    Expect(await Call(3, ExplorationSystem.InteractFn, At(chest.Actor)) == 1 && Differences(paid, Player()) == "" &&
                        !received.Any(p => ReadControllerCall(p).StartsWith("105", StringComparison.Ordinal)), $"{id} pays once");
                    Expect(await Call(4, WorldFlagSystem.CommonFn, Common(ExplorationSystem.OpenChestType, chest.Actor)) == 0 && Differences(paid, Player()) == "", $"{id} asked to open twice");
                }
                // A change of a table that the login did not give is lost: every area of the map has its own (the chest of the report had none).
                foreach (var c in data.World.Collectibles.Values)
                {
                    string table = (c.Kind switch { "OracleStone" => "StaticOracleStoneDataRec_", "Envir" => "StaticTreasureBoxDataRec_Envir_", _ => "StaticTreasureBoxDataRec_" }) + c.AreaId;
                    int columns = c.Kind == "OracleStone" ? 2 : 3;
                    Expect(Gate.RecordSchemas.Main.Count(t => t.Name == table && t.Columns.Length == columns) == 1 && Gate.PlayerRecords.LiveTables.Contains(table), $"table {table} at login");
                }
                var fresh = Player() with { Collected = [] };
                foreach (var c in guarded)
                {
                    var sent = new RecordSync(fresh, data).Update(fresh with { Collected = [ExplorationSystem.UnlockedMark + c.Id] }, data);
                    Expect(sent.Count == 1 && sent[0].MessageId == RecordUpdate.AddRow, $"{c.Id}: its unlocking reaches the game ({sent.Count} changes)");
                }
                // The notice: function 106 of the controller, about the actor by its full path.
                var notice = (ActorReply)ExplorationSystem.UnlockNotice(data.World.Collectibles["Lv2_TreasureBox_003_011"]);
                Expect(notice.Channel == 3 && notice.Function == 106 && notice.Target.Key(4) ==
                    "/Game/Maps/Map_bigworld/XL_map_bigworld_test/_Generated_/BV901824MZWZZYXWBBWQ1TLDC.XL_map_bigworld_test.PersistentLevel.Lv2_TreasureBox_003_C_UAID_CC28AA799B2ACF2D02_1469136501", "actor of the notice");
            }
            // Reads a call to the controller with the rules of the game and none of Mint's constants (E-53): number, and names of the exported path.
            static string ReadControllerCall(byte[] packet) => ReadCall(packet, 3, 229);
            static string ReadCall(byte[] packet, int channel, int fields)
            {
                int GameFields = fields; // net fields of the class of the game (229 the controller); the number is written with one more
                var r = new BitReader(packet);
                static int Int(BitReader r, int max) { int v = 0; for (int m = 1; v + m < max; m <<= 1) if (r.ReadBit()) v |= m; return v; }
                try
                {
                    r.ReadBits(6); r.ReadUInt32(); r.ReadUInt32();
                    if (r.ReadBit()) { Int(r, 1024); if (r.ReadBit()) r.ReadByte(); }
                    r.ReadBit(); r.ReadBit(); bool reliable = r.ReadBit();
                    if (r.ReadPackedUInt32() != channel) return "another channel";
                    bool exports = r.ReadBit(); r.ReadBit(); r.ReadBit();
                    if (reliable) { r.ReadBits(10); r.ReadBit(); r.ReadPackedUInt32(); }
                    int end = Int(r, 8192); end += r.Position;
                    var names = new List<string>(); ulong named = 0;
                    if (exports)
                    {
                        r.ReadBit(); int count = r.ReadInt32();
                        ulong Object()
                        {
                            ulong guid = r.ReadPackedUInt64();
                            if (guid == 0) return 0;
                            int flags = r.ReadByte();
                            if ((flags & 1) == 0) return guid;
                            Object();
                            names.Add(System.Text.Encoding.UTF8.GetString(r.ReadBytes(r.ReadInt32())).TrimEnd('\0'));
                            if ((flags & 4) != 0) r.ReadUInt32();
                            return guid;
                        }
                        for (int i = 0; i < count; i++) named = Object();
                    }
                    if (r.ReadBit() || !r.ReadBit()) return "not a call of the actor";
                    if (r.ReadPackedUInt32() + r.Position != end) return "wrong block size";
                    int function = Int(r, GameFields + 1), bits = (int)r.ReadPackedUInt32();
                    if (r.Position + bits != end) return $"{function} with a wrong size";
                    if (bits == 0) return $"{function} alone";
                    if (!r.ReadBit() || r.ReadPackedUInt64() != named) return $"{function} with another actor";
                    if (channel == 5 && function == 170 && (r.Position + 4 != end || !r.ReadBit() || r.ReadBits(3) != ExplorationSystem.PickUpAnimation)) return $"{function} with another animation";
                    if (r.Position != end) return $"{function} with another actor";
                    if (names.Count > 0) names[0] = names[0].Split('/')[^1];
                    return $"{function} {string.Join('/', names)}";
                }
                catch (Exception e) { return e.GetType().Name; }
            }
            Task<int> Dungeon(int type, params Wrapper[] values) => Call(4, CloneSystem.RequestFn, w => OpActivitySystem.HottaMessage(CloneSystem.RequestFn, type, values).Args(w));

            var untouched = Player();
            await GuardedChestsAsync();
            await PickUpAnimationAsync();
            await ScenesAsync();
            options.Database.Update("check", _ => untouched); // the rest of the check counts from zero

            // Radar and the gameplay of the red door (the order of the user's log).
            Expect(await Call(4, VisionSystem.EntryRadarFn, _ => { }) >= 1 && await Call(4, VisionSystem.ExitRadarFn, _ => { }) >= 1, "radar entry and exit answered");
            // Check exact 205 payload on entry (Anomaly_Door, GUID, false) and exit (None, GUID, false).
            static (string Name, bool FromOverlap) Decode205(StateRpc rpc)
            {
                var bw = new BitWriter();
                rpc.Args(new RpcWriter(bw));
                var br = new BitReader(bw.ToRawBytes());
                var rr = new RpcReader(br, bw.Position);
                string name = rr.Name();
                bool hasGuid = br.ReadBit();
                if (hasGuid) br.ReadBytes(16);
                bool fromOverlap = rr.Bool();
                return (name, fromOverlap);
            }
            {
                var bwIn = new BitWriter(); new RpcWriter(bwIn).Name("Anomaly_Door");
                var entered = VisionSystem.Handle(data, Player(), 4, VisionSystem.EntryGameplayFn, new RpcReader(new BitReader(bwIn.ToRawBytes()), bwIn.Position), null, DateTimeOffset.UtcNow, new Random(1));
                var in205 = Decode205((StateRpc)entered!.Value.Outcome.Messages[0]);
                Expect(in205.Name == "Anomaly_Door" && !in205.FromOverlap, $"205 on entry sends (Anomaly_Door, GUID, false), got ({in205.Name}, {in205.FromOverlap})");
                var bwOut = new BitWriter(); new RpcWriter(bwOut).Int32(1).Name("Anomaly_Door");
                var left = VisionSystem.Handle(data, Player(), 4, VisionSystem.ExitGameplayFn, new RpcReader(new BitReader(bwOut.ToRawBytes()), bwOut.Position), entered.Value.State, DateTimeOffset.UtcNow, new Random(1));
                var out205 = Decode205((StateRpc)left!.Value.Outcome.Messages[0]);
                Expect(out205.Name == "None" && !out205.FromOverlap, $"205 on exit sends (None, GUID, false), got ({out205.Name}, {out205.FromOverlap})");
            }
            Expect(await Call(4, VisionSystem.EntryGameplayFn, w => w.Name("Anomaly_Door")) >= 1 && session.VisionGameplay?.Id == "Anomaly_Door", "gameplay Anomaly_Door entered");
            Expect(await Call(4, VisionSystem.ExitGameplayFn, w => w.Int32(1).Name("Anomaly_Door")) >= 1 && session.VisionGameplay is null, "gameplay Anomaly_Door left");
            await Task.Delay(100); await Drain(); // what the previous one left in the background
            Expect(await Call(4, VisionSystem.EntryGameplayFn, w => w.Name("NotAGameplay")) == 0 && session.VisionGameplay is null, "unknown gameplay refused");

            // E-77: an object without a system of its own only gets "finished" when a step of the story asks to interact with it.
            const string Lift = "BP_ElevatorController_TrinityOut_C_UAID_C87F54D06F732C0002_1";
            var idle = Player();
            Expect(await Call(3, ExplorationSystem.InteractFn, At(Lift)) == 1, "lift without a step: only confirmed");
            options.Database.Update("check", p => p with { Quests = [new PlayerQuest("q112004", [], 0)] });
            Expect(await Call(3, ExplorationSystem.InteractFn, At(Lift)) >= 2 && received.Select(ReadControllerCall).Select(c => c.Split(' ')[0]).Where(c => c is "135" or "128").SequenceEqual(["135", "128"]), "lift of q112004 finished");
            Expect(await Call(3, ExplorationSystem.InteractFn, At("BP_Other_C_UAID_1")) == 1, "another object during q112004: only confirmed");
            options.Database.Update("check", _ => idle);

            // The red door exactly as the user lived it: it was completed without the system and its actor is used once.
            const string Door = "BP_AnomalyDoor_PKMInteract_C_UAID_C87F54D06F732C0002_1339332012";
            var before = Player();
            long roleExp = before.RoleExp, gold = Has("Gold");
            int doorPackets = await Call(3, ExplorationSystem.InteractFn, At(Door));
            var afterDoor = Player();
            log($"[vision-check] door: gold {Has("Gold")} before {gold}, Annulith {Has("Annulith")}, BlueTicket {Has("Equipment_BlueTicket")}, Ob {Has("Ob-00NE")}, Selectbox {Has("OrdinaryMonMaterial_Selectbox")}, RoleExp {afterDoor.RoleExp} before {roleExp}, RoleLevel {afterDoor.RoleLevel}");
            Expect(doorPackets >= 4 && afterDoor.Events?.Visions?.Rows.Any(r => r.Id == "Vision_TheDoor" && r.State == 4) == true, "red door completed by its Pockmon actor");
            Expect(afterDoor.WorldFlags?.ContainsKey("Door_Step_10") == true && afterDoor.WorldFlags?.Count == 3, "the Door marks survive");
            var doorDrop = RewardSystem.Resolve(data, "drop_Vision_lv2", 60, data.WorldLevel(60), new Random(1));
            Expect(Has("Gold") - gold == 4000 && Has("Fons") == 8000 && Has("Annulith") == 20 && Has("Equipment_BlueTicket") == 80 && Has("Ob-00NE") == 15 &&
                Has("OrdinaryMonMaterial_Selectbox") == 3 && doorDrop?.Any(r => r.ItemId == "HunterLvExp" && r.Amount == 160) == true, "the exact reward of the red door");
            Expect(afterDoor.Achievements?.Any(a => a.Id == "explore_7" && a.Progress >= 1) == true, "achievement of the red door");
            Expect(afterDoor.Events!.Visions!.Rows.Count == 48 && afterDoor.Events.Visions.Rows.Count(r => r.State == 4) == 1, "the 48 rows and one completed");
            long again = Has("Gold");
            Expect(await Call(3, ExplorationSystem.InteractFn, At(Door)) >= 1 && Has("Gold") == again && Player().Events!.Visions!.Rows.Count(r => r.State == 4) == 1, "the red door is paid once");
            await LootAsync();
            await WorldBossesAsync();

            // The archive comment (607) after completing the anomaly.
            Expect(await Call(4, VisionSystem.CommentFn, w => w.Name("Vision_TheDoor").Int32(0)) >= 0 && Player().Events!.Visions!.Categories.Any(c => c.Id == "Vision_TheDoor" && c.State == 2 && c.Comment == 0), "comment of the completed category");
            Expect(await Call(4, VisionSystem.CommentFn, w => w.Name("Vision_TheDoor").Int32(0)) == 0, "the comment is chosen once");
            Expect(await Call(4, VisionSystem.CommentFn, w => w.Name("Vision_Boxing_01").Int32(0)) == 0, "another comment before completing");
            Expect(await Call(4, VisionSystem.CommentFn, w => w.Name("Vision_TheDoor").Int32(99)) == 0, "a comment that does not exist");

            // A MonsterTag anomaly completed by the death of its enemy, a second one to reach the reward of 2.
            Expect(await Kill("64A6E471-47E132AD-62D297A2-B8B196CD") >= 1 && Player().Events!.Visions!.Rows.Any(r => r.Id == "Vision_Boxing_01" && r.State == 4), "Boxing_01 completed by a death");
            Expect(Player().Achievements!.Any(a => a.Id == "explore_1") && GuideTasks.Progress(Player(), data).First(t => t.Task.Id == "AD4004").Done == 2, "achievement and guide task follow the anomalies");
            Expect(RedPointSystem.Marks(data, Player(), DateTimeOffset.UtcNow).Any(m => m.Type == "Redpoint.VisionAwardReceiveState"), "red mark of a reward to take");
            var records = new RecordSync(Player() with { Events = Player().Events! with { Visions = null } }, data).Update(Player(), data);
            Expect(records.Any(m => m.MessageId == RecordUpdate.AddRow) && records.Count > 0, "records of the anomalies change with the account");
            Expect(PlayerRecords.LiveTables.Contains("VisionDataRec") && PlayerRecords.LiveRows("VisionDataRec", Player(), data).Count == 48 &&
                PlayerRecords.LiveRows("AdvVisionDataRec", Player(), data).Count == 78 && PlayerRecords.LiveRows("VisionDifficultyAwardRec", Player(), data).Count == 9, "vision record tables");

            // 743: only when the number is reached, only once.
            long fonsAward = Has("Fons");
            Expect(await Call(4, VisionSystem.ReceiveAwardFn, w => w.Name("NewRow")) >= 1 && Player().Events!.Visions!.Awards.Any(a => a.Id == "NewRow" && a.State == 2), "reward for 2 completed anomalies");
            Expect(await Call(4, VisionSystem.ReceiveAwardFn, w => w.Name("NewRow")) == 0 && Has("Fons") == fonsAward + 15000, "the reward is taken once");
            Expect(await Call(4, VisionSystem.ReceiveAwardFn, w => w.Name("NewRow_0")) == 0 && Player().Events!.Visions!.Awards.Any(a => a.Id == "NewRow_0" && a.State == 0), "reward that still needs more anomalies");
            Expect(await Call(4, VisionSystem.ReceiveAwardFn, w => w.Name("NotAReward")) == 0, "unknown reward");
            Expect(RedPointSystem.Marks(data, Player(), DateTimeOffset.UtcNow).All(m => m.Type != "Redpoint.VisionAwardReceiveState"), "the red mark goes when the reward is taken");

            // A soul: complete a Get anomaly, the soul waits and is taken once.
            var souls = data.Vision.Visions.Values.Where(v => v.SoulId.Length > 0).ToList();
            Expect(souls.Count == 2 && data.Vision.Souls.ContainsKey(souls[0].SoulId), "two anomalies with souls");
            // Take the souls directly through their public function after completing their anomaly; no reward is invented.
            options.Database.Update("check", p => VisionSystem.Complete(data, p, souls[0].Id, "check", DateTimeOffset.UtcNow, new Random(1)).Player!);
            Expect(Player().Events!.Visions!.Souls?.Any(s => s.Id == souls[0].SoulId && !s.Claimed) == true, "soul dropped with the completion");
            long soulBefore = Player().Forks?.Count(f => f.ForkId == "fork_lingganzhongjiezhe") ?? 0;
            Expect(await Call(4, VisionSystem.SoulFn, w => w.Name(souls[0].SoulId)) >= 1 && (Player().Forks?.Count(f => f.ForkId == "fork_lingganzhongjiezhe") ?? 0) == soulBefore + 1 &&
                Player().Events!.Visions!.Souls!.Any(s => s.Id == souls[0].SoulId && s.Claimed), "soul taken");
            Expect(await Call(4, VisionSystem.SoulFn, w => w.Name(souls[0].SoulId)) == 0, "soul taken once");

            // Pockmon anomaly that unlocks the first advanced one.
            Expect(await Call(3, ExplorationSystem.InteractFn, At("BP_RainLiyuuQi_Pockmon_C_UAID_BCFCE7626E2DBC6C02_1144901681")) >= 4 &&
                Player().Events!.Visions!.Rows.Any(r => r.Id == "Vision_RainLiyuuQi_01" && r.State == 4), "RainLiyuuQi_01 by its Pockmon");
            Expect(VisionSystem.Effective(data, Player(), DateTimeOffset.UtcNow).Advanced.Any(a => a.Id == "advvision_rainliyuuqi_01_1" && a.State == 2), "first advanced difficulty unlocked");

            async Task<bool> StartFight(string advId, int level)
            {
                int enemies = data.Clones.Enemies[data.Vision.Dungeons[advId].Nodes[level - 1].Spawn];
                int sent = await Dungeon(0x4C, Wrapper.Name(advId), Wrapper.Int32(level), Wrapper.Enum(9));
                log($"[vision-check] enter {advId} {level}: {sent} packets, run {server._clone?.Clone.Id} difficulty {server._clone?.Node.Level}");
                if (sent == 0) return false;
                await Task.Delay(550);
                session.Arrivals++;
                await Task.Delay(550);
                sent += await Dungeon(0x52);
                log($"[vision-check] scene {advId} {level}: {sent} packets, step {server._clone?.Step}, arrived {server._clone?.Arrived}");
                return sent > 0 && server._clone is { Step: CloneSystem.Step.Fighting, Node.Level: var l } && l == level;
            }

            Expect(await Dungeon(0x4C, Wrapper.Name("AdvVision_RainLiyuuQi_01"), Wrapper.Int32(2), Wrapper.Enum(9)) == 0, "advanced difficulty 2 locked until 1 is cleared");
            bool rainStarted = await StartFight("AdvVision_RainLiyuuQi_01", 1);
            Expect(rainStarted, $"advanced difficulty 1 starts over the dungeon protocol: {server._clone?.Step} / {string.Join(" | ", lines.TakeLast(10))}");
            if (!rainStarted)
            {
                log($"VISION CHECK FAILED before the fight: rows {string.Join(",", VisionSystem.Effective(data, Player(), DateTimeOffset.UtcNow).Advanced.Where(a => a.Id.StartsWith("advvision_rainliyuuqi", StringComparison.Ordinal)).Select(a => $"{a.Id}:{a.State}"))}, completed {string.Join(",", Player().Events?.Visions?.Rows.Where(r => r.State == 4).Select(r => r.Id) ?? [])}, logs {string.Join(" | ", lines.TakeLast(8))}");
                return false;
            }
            int firstEnemies = data.Clones.Enemies[server._clone!.Group];
            await server.CountCloneAsync(session, data, firstEnemies);
            log($"[vision-check] count: group {server._clone?.Group}, enemies {firstEnemies}, fallen {server._clone?.Fallen}, step {server._clone?.Step}");
            var won = VisionSystem.Effective(data, Player(), DateTimeOffset.UtcNow).Advanced.First(a => a.Id == "advvision_rainliyuuqi_01_1");
            Expect(won.State == 4 && won.Best > 0 && won.First == 0 && server._clone is { Step: CloneSystem.Step.Won }, $"advanced won: state {won.State}, best {won.Best}");
            Expect(VisionSystem.Effective(data, Player(), DateTimeOffset.UtcNow).Advanced.Any(a => a.Id == "advvision_rainliyuuqi_01_2" && a.State == 2), "difficulty 2 unlocked after clearing 1");
            long tickets = Has("AdvVision_ticket"), fons = Has("Fons");
            Expect(await Dungeon(0x50, Wrapper.Bool(false)) >= 1 && Has("AdvVision_ticket") == tickets + 25 && Has("Fons") == fons + 2400 &&
                VisionSystem.Effective(data, Player(), DateTimeOffset.UtcNow).Advanced.First(a => a.Id == "advvision_rainliyuuqi_01_1").First == 1, "advanced first-clear reward");
            Expect(await Dungeon(0x50, Wrapper.Bool(false)) == 0 && Has("AdvVision_ticket") == tickets + 25, "advanced reward asked twice");
            Expect(await Call(4, CloneSystem.ExitFn, _ => { }) >= 1 && server._clone is null, "out of the advanced anomaly");

            // The same advanced again: it is won but its first reward is not paid again.
            Expect(await StartFight("AdvVision_RainLiyuuQi_01", 1), "advanced started again");
            await server.CountCloneAsync(session, data, firstEnemies);
            tickets = Has("AdvVision_ticket");
            Expect(await Dungeon(0x50, Wrapper.Bool(false)) >= 1 && Has("AdvVision_ticket") == tickets, "advanced reward only the first time");
            Expect(await Call(4, CloneSystem.ExitFn, _ => { }) >= 1 && server._clone is null, "out again");

            // YaoDao_01 (a death) unlocks its advanced one; it loses the time and stays not cleared.
            Expect(await Kill("8284D867-48E10FB5-DAC99B88-837B08DF") >= 1 && Player().Events!.Visions!.Rows.Any(r => r.Id == "Vision_YaoDao_01" && r.State == 4), "YaoDao_01 completed by a death");
            Expect(await StartFight("AdvVision_YaoDao_01", 1), "YaoDao advanced starts");
            server._clone!.Ends = -1; // the 300 seconds are over
            await server.CountCloneAsync(session, data, data.Clones.Enemies[server._clone.Group]);
            var late = VisionSystem.Effective(data, Player(), DateTimeOffset.UtcNow).Advanced.First(a => a.Id == "advvision_yaodao_01_1");
            Expect(late.State == 3 && late.First == 0 && server._clone is { Step: CloneSystem.Step.Lost }, "advanced out of time is not cleared and pays nothing");
            Expect(await Call(4, CloneSystem.ExitFn, _ => { }) >= 1 && server._clone is null, "out after the time");

            // Abandon in the middle of the fight, with the 658 exit.
            Expect(await StartFight("AdvVision_YaoDao_01", 1), "YaoDao starts again");
            Expect(await Call(4, CloneSystem.ExitFn, _ => { }) >= 1 && server._clone is null &&
                VisionSystem.Effective(data, Player(), DateTimeOffset.UtcNow).Advanced.First(a => a.Id == "advvision_yaodao_01_1").State == 3, "advanced abandoned");

            // Disconnection: on the next login the fight that is not won is left as not cleared and Inside is cleared.
            Expect(await StartFight("AdvVision_YaoDao_01", 1), "YaoDao starts for the disconnection");
            await server.SendQuestsAsync(session, CancellationToken.None);
            Expect(server._clone is null && CloneSystem.Of(Player()).Inside.Length == 0 &&
                VisionSystem.Effective(data, Player(), DateTimeOffset.UtcNow).Advanced.First(a => a.Id == "advvision_yaodao_01_1").State == 3, "advanced cut by a disconnection stays not cleared");

            // Complete all 48 normal anomalies one by one over the network (death for MonsterTag, 203 for PockmonID) and verify exact rewards and no double payment.
            var pockmonActors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Vision_PillowDreams"] = "BP_CommonPockmonActor_C_UAID_CC28AA799B2A40F202_UAID_CC28AA799B2A7F0003_1173633953",
                ["Vision_BuildingDrawing_01"] = "BP_CommonPockmonActor_C_071dcec3d4fc1ded_1",
                ["Vision_ColorsMerge"] = "BP_CommonPockmonActor_C_UAID_CC28AA799B2A3EAB02_1808572456",
                ["Vision_ShadowChase"] = "BP_CommonPockmonActor_C_UAID_CC28AA799B2A40F202_UAID_CC28AA799B2A51F202_1177902310",
                ["Vision_TheDoor"] = Door,
                ["Vision_BusStop"] = "BP_Anomaly_Bus_PockmonActor_C_UAID_60CF84EB60DA840003_1963738442",
                ["Vision_NiKanDao"] = "Anomaly_ParallaxPuzzle_PockmonActor_C_UAID_60CF84EB60DA0DA902_1202350491",
                ["Vision_Mirror"] = "BP_HTPockmonActor_C_UAID_B082E23FEE726CF902_1377869477",
                ["Vision_LiyuuQi_01"] = "BP_HTPockmonActor_LiyuuqiBase_C_UAID_C87F54D06F668A7402_1729584371",
                ["Vision_PaperCastle01"] = "BP_PaperCastle_Pockmon_C_UAID_BCFCE7626E2D049902_1976533810",
                ["Vision_RainLiyuuQi_01"] = "BP_RainLiyuuQi_Pockmon_C_UAID_BCFCE7626E2DBC6C02_1144901681",
                ["Vision_Sadbear_02"] = "BP_SadBear_WithSoldier_Pockmon_C_UAID_BCFCE76BD61693F202_2075492926",
                ["Vision_Lamp_01"] = "Vision_Lamp_01_C_UAID_CC28AAD1573C9B6802_1277281729",
                ["Vision_RainMan_01"] = "Vision_RainMan_01_C_UAID_C87F54A88710863102_1410914889",
                ["Vision_RedFlower"] = "Bp_Anomaly_RedFlowers_PockmonActor_C_UAID_60CF84EB60DA53F102_1364410665",
                ["Vision_Elevator_01"] = "Bp_ElevatorAnomaly_PockmonActor_C_UAID_60CF84EB60DADBB002_1817501167",
                ["Vision_ChasingDeer"] = "BP_ChasingDeer_Pockmon_C_UAID_BCFCE76D277740F202_1931260504",
                ["Vision_Projector_Time_01"] = "BP_Projector_Time_Anomaly_C_1",
                ["Vision_Projector_01"] = "BP_Projector_Anomaly_C_1",
                ["Vision_ColorsWearOff"] = "BP_CWO_Pokemon_C_1",
                ["Vision_Peekaboo"] = "BP_Peekaboo_Pokemon_C_1",
                ["Vision_SchoolDoll"] = "BP_School_Pokemon_C_1",
                ["Vision_Hospital"] = "BP_Hospital_Pokemon_C_1",
                ["Vision_Scaled"] = "BP_Scaled_Pokemon_C_1",
                ["Vision_SpookyHouse"] = "BP_LSpookyPokemon_C_1",
                ["Vision_MagicBox_Cube_01"] = "BP_MagicBox_Manager_Rise_C_1",
                ["Vision_MagicBox_Tower_01"] = "BP_MagicBox_Manager_C_UAID_C87F540C37558F3C02_1789898404",
            };
            // Unlock quest-gated visions and advanced anomalies for full 48+13 sweep.
            options.Database.Update("check", p =>
            {
                var done = (p.CompletedQuests ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
                done.Add("B110011"); done.Add("q1105992"); done.Add("L110047");
                var rows = VisionSystem.Effective(data, p, DateTimeOffset.UtcNow).Rows.Select(r => r.Id == "Vision_TuyaGuai_01" && r.State == 1 ? r with { State = 3 } : r).ToList();
                return p with { CompletedQuests = [.. done], Events = EventSystem.Of(p) with { Visions = VisionSystem.Effective(data, p, DateTimeOffset.UtcNow) with { Rows = rows } } };
            });
            foreach (var v in data.Vision.Visions.Values)
            {
                bool already = VisionSystem.IsCompleted(data, Player(), v.Id, DateTimeOffset.UtcNow);
                long goldBefore = Has("Gold");
                if (!already)
                {
                    var expected = RewardSystem.Resolve(data, v.DropId, Player().RoleLevel, data.WorldLevel(Player().RoleLevel), new Random(1))!;
                    // Every stack whose amount does not depend on luck, not only the gold.
                    var other = RewardSystem.Resolve(data, v.DropId, Player().RoleLevel, data.WorldLevel(Player().RoleLevel), new Random(7))!;
                    Dictionary<string, long> Sums(IEnumerable<RewardSystem.Reward> list) => list.GroupBy(r => r.ItemId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Sum(r => r.Amount), StringComparer.OrdinalIgnoreCase);
                    var second = Sums(other);
                    var stacks = Sums(expected).Where(r => second.GetValueOrDefault(r.Key) == r.Value && (Player().Items?.Any(i => i.ItemId.Equals(r.Key, StringComparison.OrdinalIgnoreCase)) ?? false))
                        .Select(r => (Id: r.Key, Amount: r.Value, Before: Has(r.Key))).ToList();
                    long expectedGold = expected.Where(r => r.ItemId.Equals("Gold", StringComparison.OrdinalIgnoreCase)).Sum(r => r.Amount);
                    if (v.Spawner.Length > 0 && !v.Spawner.StartsWith("00000000-00000000-00000000-00000000", StringComparison.Ordinal))
                        await Kill(v.Spawner);
                    else
                    {
                        Expect(pockmonActors.TryGetValue(v.Id, out var actorName), $"actor mapped for {v.Id}");
                        if (actorName is not null) await Call(3, ExplorationSystem.InteractFn, At(actorName));
                    }
                    Expect(VisionSystem.IsCompleted(data, Player(), v.Id, DateTimeOffset.UtcNow), $"all-48: {v.Id} completed");
                    foreach (var stack in stacks)
                        Expect(Has(stack.Id) - stack.Before == stack.Amount, $"all-48: {v.Id} pays {stack.Id} x{stack.Amount}, got {Has(stack.Id) - stack.Before}");
                    Expect(Has("Gold") - goldBefore == expectedGold, $"all-48: {v.Id} exact Gold reward ({Has("Gold") - goldBefore} == {expectedGold})");
                }
                // Asking a second time must not pay again.
                long goldAfter = Has("Gold");
                if (v.Spawner.Length > 0 && !v.Spawner.StartsWith("00000000-00000000-00000000-00000000", StringComparison.Ordinal))
                    await Kill(v.Spawner);
                else if (pockmonActors.TryGetValue(v.Id, out var actorName))
                    await Call(3, ExplorationSystem.InteractFn, At(actorName));
                Expect(Has("Gold") == goldAfter, $"all-48: {v.Id} does not pay twice");
            }
            Expect(VisionSystem.CompletedCount(data, Player(), DateTimeOffset.UtcNow) == 48, "all 48 normal anomalies completed");

            // Complete all 13 advanced anomalies (difficulty 1) one by one, verify first-clear reward and no double payment.
            foreach (var adv in data.Vision.Advanced.Values)
            {
                var rowBefore = VisionSystem.Effective(data, Player(), DateTimeOffset.UtcNow).Advanced.First(a => a.Id == VisionSystem.Key(adv.Id, 1));
                if (rowBefore.State != 4)
                {
                    Expect(await StartFight(adv.Id, 1), $"all-13: {adv.Id} diff 1 starts");
                    await server.CountCloneAsync(session, data, data.Clones.Enemies[server._clone!.Group]);
                    var rowWon = VisionSystem.Effective(data, Player(), DateTimeOffset.UtcNow).Advanced.First(a => a.Id == VisionSystem.Key(adv.Id, 1));
                    Expect(rowWon.State == 4, $"all-13: {adv.Id} diff 1 won");
                    long fonsBefore = Has("Fons");
                    var expectedAdv = RewardSystem.Resolve(data, adv.ClearDrops[0], Player().RoleLevel, data.WorldLevel(Player().RoleLevel), new Random(1))!;
                    long expectedFons = expectedAdv.Where(r => r.ItemId.Equals("Fons", StringComparison.OrdinalIgnoreCase)).Sum(r => r.Amount);
                    Expect(await Dungeon(0x50, Wrapper.Bool(false)) >= 1 && Has("Fons") - fonsBefore == expectedFons, $"all-13: {adv.Id} diff 1 exact first-clear reward");
                    Expect(await Dungeon(0x50, Wrapper.Bool(false)) == 0 && Has("Fons") - fonsBefore == expectedFons, $"all-13: {adv.Id} diff 1 does not pay twice");
                    Expect(await Call(4, CloneSystem.ExitFn, _ => { }) >= 1 && server._clone is null, $"all-13: {adv.Id} exit");
                }
            }
            Expect(VisionSystem.AdvancedWon(data, Player(), [], 1, DateTimeOffset.UtcNow) == 13, "all 13 advanced anomalies cleared on difficulty 1");

            // Save, close and come back: the same account, the same rows and no payment again.
            options.Database = Open();
            var saved = Player();
            Expect(saved.Events!.Visions!.Rows.Count(r => r.State == 4) == 48 && Has("Annulith") >= 20, "all 48 survive a new database handle");
            Expect(VisionSystem.Complete(data, saved, "Vision_Boss08", "check", DateTimeOffset.UtcNow, new Random(1)).Player is null, "Vision_Boss08 does not pay again after reopen");
            Expect(PlayerRecords.BuildMain(saved, data: data).Length > 0, "records of a saved account");

            // An old account copy (temp/mail-copy.db copied to temp, never touching the real DB) opens without losing anything.
            if (File.Exists("temp/mail-copy.db"))
            {
                string copyPath = Path.Combine(Path.GetTempPath(), $"mint-mail-copy-{Guid.NewGuid():N}.db");
                File.Copy("temp/mail-copy.db", copyPath, overwrite: true);
                try
                {
                    var copyDb = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", copyPath, starter: RewardSystem.DefaultStarter);
                    var uids = copyDb.ListPlayers();
                    Expect(uids.Count > 0, "mail-copy.db has players");
                    foreach (var (uidKey, p) in uids)
                    {
                        var vState = VisionSystem.Effective(data, p, DateTimeOffset.UtcNow);
                        Expect(vState.Rows.Count == 48 && vState.Advanced.Count == 78, $"mail-copy player {uidKey} gets 48+78 vision rows");
                        Expect(PlayerRecords.BuildMain(p, data: data).Length > 0, $"mail-copy player {uidKey} builds records");
                    }
                }
                finally { try { File.Delete(copyPath); } catch { } }
            }

            // An old account, with no anomaly data at all, opens without losing anything.
            string old = Path.Combine(Path.GetTempPath(), $"mint-vision-old-{Guid.NewGuid():N}.db");
            var oldDb = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", old, initialTeleportPoint: "WertheimerTower_001", starter: RewardSystem.DefaultStarter);
            oldDb.GetOrCreatePlayer("old");
            var oldPlayer = oldDb.GetOrCreatePlayer("old");
            var fresh = VisionSystem.Effective(data, oldPlayer, DateTimeOffset.UtcNow);
            Expect(oldPlayer.Teleports?.Any(t => t.PointId == "WertheimerTower_001") == true && fresh.Rows.Count == 48 && fresh.Rows.Count(r => r.State == 3) == 47 &&
                fresh.Rows.First(r => r.Id == "Vision_TuyaGuai_01").State == 1, "an old account gets the 48 rows and keeps its data");
            var boss08Completed = VisionSystem.Complete(data, oldPlayer, "Vision_Boss08", "check", DateTimeOffset.UtcNow, new Random(1));
            Expect(boss08Completed.Messages.OfType<StateRpc>().Any(m => m.Function == ProgressionSystem.Popup([]).Function), "an anomaly pays without its window (E-145)");
            Expect(boss08Completed.Player is not null && boss08Completed.Player.Forks?.Any(f => f.ForkId == "fork_Butterfly") == true, "Vision_Boss08 completes and pays fork_Butterfly");
            Expect(PlayerRecords.LiveRows("VisionDataRec", oldPlayer, data).Count == 48 && PlayerRecords.LiveRows("AdvVisionDataRec", oldPlayer, data).Count == 78, "an old account has the record tables");
            var furniture = RewardSystem.Apply(data, oldPlayer, [new("Visions_furniture_03_unlock", 1), new("Visions_furniture_05_unlock", 1)]);
            furniture = furniture with { Events = EventSystem.Of(furniture) with { Home = HomeSystem.Of(furniture) with { Houses = ["bigword_L_1"] } } };
            Outcome ActivateFurniture(PlayerProfile owner, string id)
            {
                var writer = new BitWriter();
                new StateRpc(HomeSystem.RoomFn, w => w.Int32(HomeSystem.ActivateSpecial).Wrappers(Wrapper.Name(id))).Args(new RpcWriter(writer));
                return HomeSystem.Handle(data, owner, 4, HomeSystem.RoomFn, new RpcReader(new BitReader(writer.ToRawBytes()), writer.Position), "", DateTimeOffset.UtcNow, new Random(1))!.Value.Outcome;
            }
            var sf3 = ActivateFurniture(furniture, "SF_0003");
            Expect(sf3.Player is not null && HomeSystem.Of(sf3.Player).Special.Any(s => s.Id == "SF_0003" && s.Level > 0) &&
                sf3.Player.Items?.Any(i => i.ItemId == "Visions_furniture_03_unlock") != true, "SF_0003 activated with its item");
            var sf5 = ActivateFurniture(sf3.Player!, "SF_0005");
            Expect(sf5.Player is not null && HomeSystem.Of(sf5.Player).Special.Any(s => s.Id == "SF_0005" && s.Level > 0) &&
                sf5.Player.Items?.Any(i => i.ItemId == "Visions_furniture_05_unlock") != true, "SF_0005 activated with its item");
            if (failures.Count == 0) log("VISION CHECK OK (offline loopback; the game was not opened)"); else log($"VISION CHECK FAILED: {string.Join("; ", failures)}");
            return failures.Count == 0;
        }
        catch (Exception ex)
        {
            log($"VISION CHECK FAILED: {ex}");
            return false;
        }
    }
}
