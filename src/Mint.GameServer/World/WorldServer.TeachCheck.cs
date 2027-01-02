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
    /// Whole lessons over a loopback socket: the player enters from the city, connects again inside, does every step and leaves.
    /// The team, the packets and the gauge of the character are looked at on the way.
    /// </summary>
    internal static async Task<bool> RunLessonCheckAsync(GameDataManager data, Action<string> log)
    {
        var results = await Task.WhenAll(data.Teach.Lessons.Values.Select(lesson => Task.Run(() => OneAsync(lesson))));
        return results.Length > 0 && results.All(r => r);

        async Task<bool> OneAsync(TeachLesson lesson)
        {
            var problems = new List<string>();
            void Expect(bool ok, string what) { if (!ok) problems.Add(what); }
            string path = Path.Combine(Path.GetTempPath(), $"mint-lesson-{Guid.NewGuid():N}.json");
            var lines = new List<string>();
            string step = "";
            using var stop = new Timer(_ => { lock (lines) log($"  lesson {lesson.Id} is stuck after {step}: {string.Join(" | ", lines.TakeLast(4))}"); }, null, 70000, 60000);
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var outsideSink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var insideSink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            outsideSink.Client.ReceiveBufferSize = insideSink.Client.ReceiveBufferSize = 16 << 20;
            try
            {
                var options = new WorldReplicationOptions { GameData = data, Database = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, starter: RewardSystem.DefaultStarter) };
                options.SetPlayerRoleId(1);
                options.SetPlayerUid("check");
                options.Database.Update("check", p => AccountSystem.ChooseRole(data, p, lesson.Id.Sum(c => c) % 2) with { RoleLevel = 30 });
                var server = new WorldServer(0, l => { lock (lines) lines.Add(l); }, options) { _udp = udp, _pawnLoadDelay = TimeSpan.Zero, EntryDelay = TimeSpan.FromMilliseconds(20) };
                byte[] cookie = new byte[20];
                async Task<WorldSession> ConnectAsync(UdpClient sink)
                {
                    var endpoint = (IPEndPoint)sink.Client.LocalEndPoint!;
                    var state = new ControlSessionState(1, 1, 1, new byte[16]);
                    server._connected[endpoint] = cookie;
                    server._controlStates[endpoint] = state;
                    await server.SendInitialReplicationAsync(endpoint, state, CancellationToken.None);
                    return server._sessions[endpoint];
                }
                Task SendAsync(WorldSession session, int function, int type, params Wrapper[] values)
                {
                    var w = new BitWriter();
                    if (function == CloneSystem.RequestFn) OpActivitySystem.HottaMessage(function, type, values).Args(new RpcWriter(w));
                    return server.HandleRequestAsync(session, 4, function, new RpcReader(new BitReader(w.ToRawBytes()), w.Position));
                }
                step = "start";
                var outside = await ConnectAsync(outsideSink);
                step = "outside";
                var own = outside.FormationPawns.Select(p => p.CharacterId).ToList();
                await SendAsync(outside, CloneSystem.RequestFn, 0x4C, Wrapper.Name(lesson.CloneId), Wrapper.Int32(-1), Wrapper.Enum(7), Wrapper.Name(lesson.Id));
                Expect(server._lesson is not null, "the lesson was refused");
                if (server._lesson is not { } run) return Done();
                options.Database.SaveMap("check", TeachTables.Map, TeachTables.Start); // what the transfer does
                step = "asked";
                var session = await ConnectAsync(insideSink);
                step = "inside";
                Expect(InLessons(session), $"inside of {session.Map}");
                var lent = QuestSystem.Trial(data, options.GetPlayerProfile()!)!.Characters;
                var team = lent.Select(c => c.CharacterId).ToList();
                Expect(session.FormationPawns.Select(p => p.CharacterId).SequenceEqual(team), $"team {string.Join(",", session.FormationPawns.Select(p => p.CharacterId))} instead of {string.Join(",", team)}");
                Expect(session.Gauges.Count == team.Count(id => data.Gauges.Of(id) is not null || Gauge.Silent.Contains(id)), $"{session.Gauges.Count} gauges");
                foreach (var who in lent)
                    foreach (var skill in data.CharacterAbilities.GetValueOrDefault(who.CharacterId) ?? [])
                        Expect(who.Skills is null || who.Skills.TryGetValue(skill.SkillId, out int level) && options.GetCharacterAbilityLevel(who.CharacterId, skill.SkillId) == level, $"{who.CharacterId}: level of {skill.SkillId}");
                run.Arrived = true;
                await SendAsync(session, CloneSystem.RequestFn, 0x5C);
                Expect(run.Goal is not null, "it does not begin");
                if (problems.Count > 0) return Done();
                var random = new Random(3);
                var limit = DateTime.UtcNow.AddSeconds(40);
                int reached = 0;
                var orders = new HashSet<string>();
                while (!run.Finished && DateTime.UtcNow < limit)
                {
                    step = $"stage {run.Index}";
                    await server.StepLessonAsync(session, data, run);
                    step += " orders";
                    await server.TickGaugesAsync(session);
                    // A stage waits for its team and its orders before the player can do it.
                    if (run.NextAt == double.MaxValue && server.TeamIsReady(session, data))
                    {
                        var work = new List<Task>();
                        TeachCheck.Play(data, run, f => work.Add(server.ApplyAsync(session, "lesson", f)), (part, detail) => work.Add(SendAsync(session, CloneSystem.RequestFn, 0x53, Wrapper.Int32(part), Wrapper.Bool(true), Wrapper.Int32(detail))),
                            server.ServerClock, Environment.TickCount64, DateTimeOffset.UtcNow, random);
                        await Task.WhenAll(work);
                    }
                    reached = Math.Max(reached, run.Index);
                    await Task.Delay(100);
                }
                step = "end";
                Expect(run.Finished, $"stops in stage {run.Index} of {lesson.Stages.Count} ({run.Goal?.Stage.Kind}: {string.Join(",", run.Goal?.Counts() ?? [])})");
                Expect(TeachSystem.Of(options.GetPlayerProfile()!).Finished.Contains(lesson.Id), "not noted in the account");
                await server.StepLessonAsync(session, data, run);
                Expect(session.Abilities.Values.All(s => s.Lesson.Count == 0 || session.FormationPawns.All(p => p.ActorGuid != s.Pawn)), "effects of the lesson that stay");
                // The gauge of the character moves with a real attack.
                if (data.Gauges.Of(lesson.Id) is { } gauge && gauge.Lists.GetValueOrDefault("Gains") is { } gains && gains.FirstOrDefault(g => g.Value > 0 && data.Gauges.IndexOf(g.Key) > 0) is { Key: { } attack })
                {
                    server.TellGauges(session, g => { g.Reset(); g.TakeChanges(); });
                    float before = 0, after = 0;
                    var (guid, mine) = session.Gauges.First(g => g.Value.Gauge.Row.CharacterId == lesson.Id);
                    var hit = new CombatSystem.Hit(10, 100, 100, false, false, 1, new([2], 8, lesson.Id, null), new([1], 8, null, "enemy"), Attack: data.Gauges.IndexOf(attack));
                    int sent = insideSink.Available;
                    await server.AddGaugeAsync(session, [hit, hit], []);
                    await Task.Delay(20);
                    var w = new BitWriter();
                    lock (mine.Gauge) after = mine.Gauge.TakeChanges(all: true).Count;
                    Expect(insideSink.Available > sent && after > before, $"the gauge does not move with {attack}");
                }
                await SendAsync(session, CloneSystem.ExitFn, 0);
                Expect(server._lesson is null && TeachSystem.Of(options.GetPlayerProfile()!).Inside == "", "it does not leave");
                options.Database.SaveMap("check", QuestSystem.BigWorld, options.GetPlayerProfile()!.Transform);
                using var backSink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                backSink.Client.ReceiveBufferSize = 4 << 20;
                var back = await ConnectAsync(backSink);
                Expect(back.FormationPawns.Select(p => p.CharacterId).SequenceEqual(own), $"team outside: {string.Join(",", back.FormationPawns.Select(p => p.CharacterId))}");
                await Task.Delay(50);
                int first = ControlPacket.FirstReliableSequence(cookie);
                var inside = await ReadSinkAsync(insideSink, first, log, together: true);
                Expect(inside.Ok && inside.Packets > 0 && inside.Largest <= 1200, $"packets: {inside}");
                Expect((await ReadSinkAsync(outsideSink, first, log, together: true)).Ok && (await ReadSinkAsync(backSink, first, log, together: true)).Ok, "packets outside");
                lock (lines) problems.AddRange(lines.Where(l => l.Contains("Exception") || l.Contains(" failed") || l.Contains("no ability")).Distinct().Take(5));
                return Done();
            }
            catch (Exception ex) { problems.Add(ex.ToString()); return Done(); }
            finally { try { File.Delete(path); } catch (IOException) { } }

            bool Done()
            {
                foreach (string p in problems) log($"  lesson {lesson.Id}: {p}");
                log($"{(problems.Count == 0 ? "PASS" : "FAIL")} lesson {lesson.Id} over the network");
                return problems.Count == 0;
            }
        }
    }
}
