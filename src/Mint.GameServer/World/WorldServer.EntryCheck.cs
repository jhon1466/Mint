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
    /// A whole entry while the client already asks for things (E-41), the tutorials of the account in both lists (F-270),
    /// the radio (F-271) and the weapon of the tank (F-272).
    /// </summary>
    static async Task<IReadOnlyList<string>> EntryFailuresAsync(GameDataManager data)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add("entry: " + what); }
        string path = Path.Combine(Path.GetTempPath(), $"mint-entry-{Guid.NewGuid():N}.json");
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
            string[] finished = [.. data.GuideIds.Take(26)], seen = [.. data.GuideIds.Skip(26).Take(20)];
            const string Record = "disc_0004";
            options.Database.Update("check", p => p with
            {
                TutorialSkipped = false, Sandbox = false, FinishedGuides = [.. finished], Events = (p.Events ?? PlayerEvents.Empty) with { Guides = seen },
                Items = [.. p.Items ?? [], new PlayerItem(Record, 2, (p.Items ?? []).Select(i => i.Serial).DefaultIfEmpty(0u).Max() + 1)],
            });
            var server = new WorldServer(0, l => { lock (lines) lines.Add(l); }, options) { _udp = udp, _pawnLoadDelay = TimeSpan.Zero, EntryDelay = TimeSpan.FromMilliseconds(600) };
            var endpoint = (IPEndPoint)sink.Client.LocalEndPoint!;
            var state = new ControlSessionState(1, 1, 1, new byte[16]);
            server._connected[endpoint] = new byte[20];
            server._controlStates[endpoint] = state;
            Task AskAsync(WorldSession session, int channel, int function, Action<RpcWriter> args)
            {
                var w = new BitWriter();
                args(new RpcWriter(w));
                return server.HandleRequestAsync(session, channel, function, new RpcReader(new BitReader(w.ToRawBytes()), w.Position));
            }
            var entry = server.SendInitialReplicationAsync(endpoint, state, CancellationToken.None);
            WorldSession? session;
            while (!server._sessions.TryGetValue(endpoint, out session)) { await Task.Delay(5); if (entry.IsCompleted) break; }
            if (session is null) { Expect(false, $"it stops: {string.Join(" | ", Lines().TakeLast(3))}"); return failures; }
            // The map loads for 6.5 s, and the client asks meanwhile; it goes on asking until the end of the entry.
            int asked = 0;
            while (!entry.IsCompleted)
            {
                await AskAsync(session, 4, MusicSystem.RequestFn, w => w.Default().Wrappers());
                await server.SendOutgoingAsync(session, [new ControllerRpc(CharacterSystem.ClientSetCameraModeFn, w => { w.Raw.WriteBit(true); CharacterSystem.WriteCameraModeArgs(w.Raw); })], CancellationToken.None);
                asked++;
                await Task.Delay(40);
            }
            await entry;
            await Task.Delay(50);
            Expect(asked > 10, $"only {asked} requests during the entry");

            var bunches = new Dictionary<(int Channel, int Sequence), string>();
            var sent = new List<(int Channel, string Payload)>();
            async Task<List<(int Channel, string Payload)>> TakeAsync()
            {
                sent.Clear();
                while (sink.Available > 0)
                    if (ReadBunch((await sink.ReceiveAsync()).Buffer) is { } bunch)
                    {
                        if (bunches.TryGetValue((bunch.Channel, bunch.Sequence), out string? other))
                        {
                            if (other != bunch.Payload) Expect(false, $"channel {bunch.Channel} uses the number {bunch.Sequence} twice");
                            continue; // sent again
                        }
                        bunches[(bunch.Channel, bunch.Sequence)] = bunch.Payload;
                        sent.Add((bunch.Channel, bunch.Payload));
                    }
                return sent;
            }
            static string Bits(BitWriter w) { var r = new BitReader(w.ToRawBytes()); return string.Concat(Enumerable.Range(0, w.Position).Select(_ => r.ReadBit() ? '1' : '0')); }
            static string StateCall(StateRpc rpc) => Bits(ActorRpcPacket.Block(rpc.Function, CharacterSystem.PlayerStateFunctionCount, w => rpc.Args(new RpcWriter(w))));
            await TakeAsync();
            foreach (int channel in new[] { 3, 4 })
            {
                var numbers = bunches.Keys.Where(k => k.Channel == channel).Select(k => k.Sequence).ToHashSet();
                int first = numbers.FirstOrDefault(n => !numbers.Contains((n - 1) & 0x3FF), -1), length = 0;
                while (first >= 0 && numbers.Contains((first + length) & 0x3FF)) length++;
                Expect(first >= 0 && length == numbers.Count && length > asked, $"channel {channel} has holes: {length} of {numbers.Count} in a row");
            }
            string Guides(string[] done, string[] up) => StateCall(new StateRpc(FunctionUnlockSystem.ClientSyncFinishAndTrigGuideDataFn, w =>
            {
                foreach (string[] list in new[] { done, up })
                {
                    w.Raw.WriteBit(list.Length > 0);
                    if (list.Length == 0) continue;
                    w.Raw.WriteUInt16((ushort)list.Length);
                    foreach (string guide in list) RpcWriter.RawName(w.Raw, guide);
                }
            }));
            foreach (string call in finished.Chunk(18).Select(c => Guides(c, [])).Concat(seen.Chunk(18).Select(c => Guides([], c))))
                Expect(sent.Count(b => b == (4, call)) == 1, "tutorials of the account that do not arrive");

            // A tutorial that comes up is remembered, once.
            string next = data.GuideIds[60];
            for (int i = 0; i < 2; i++) await AskAsync(session, 4, TutorialSystem.AddGuideFn, w => w.Name(next));
            var player = options.GetPlayerProfile()!;
            Expect(player.Events!.Guides!.Count(g => g == next) == 1 && player.FinishedGuides!.Count == 26, "a tutorial that came up is not noted");

            // Radio: the songs of everybody, a record, a favourite.
            string[] own = ["House001", "Bass001", "HipHop001"];
            string Radio(int type, IEnumerable<string> songs, params string[] liked) => StateCall(new StateRpc(MusicSystem.ReplyFn, w =>
            { if (type == 0) w.Default(); else w.Int32(type); w.Wrappers([.. songs.SelectMany(s => new[] { Wrapper.Name(s), Wrapper.Bool(liked.Contains(s)) })]); }));
            Expect(sent.Count(b => b == (4, Radio(0, own))) == asked, "radio during the entry");
            // Official answer of 27/12, with the eight songs of that account.
            var written = new BitWriter();
            new RpcWriter(written).Default().Wrappers([.. own.Concat(["MissionEleven", "NightRun", "Elysium", "dreamland", "tidegravity"]).SelectMany(s => new[] { Wrapper.Name(s), Wrapper.Bool(false) })]);
            Expect(written.Position == 1826 && Convert.ToHexString(written.ToRawBytes()) == OfficialSongs, "radio different from the official one");
            await TakeAsync();
            uint serial = player.Items!.First(i => i.ItemId == Record).Serial;
            Task UseAsync() => AskAsync(session, 4, QuickBarSystem.UseFn, w => w.ItemId(InventorySystem.StackSolt, serial).Int64(1).Wrappers());
            await UseAsync();
            Expect((await TakeAsync()).Contains((4, Radio(1, [.. own, "MissionEleven"]))), "record used");
            await UseAsync();
            Expect(options.GetPlayerProfile()!.Items!.First(i => i.ItemId == Record).Amount == 1, "a record whose song is active is not spent");
            await TakeAsync();
            await AskAsync(session, 4, MusicSystem.RequestFn, w => w.Int32(2).Wrappers(Wrapper.Name("Bass001")));
            Expect((await TakeAsync()).Contains((4, Radio(2, [.. own, "MissionEleven"], "Bass001"))), "favourite song");
            await AskAsync(session, 4, MusicSystem.RequestFn, w => w.Int32(2).Wrappers(Wrapper.Name("Champion")));
            await AskAsync(session, 4, MusicSystem.RequestFn, w => w.Default().Wrappers());
            Expect((await TakeAsync()).Contains((4, Radio(0, [.. own, "MissionEleven"], "Bass001"))), "favourite kept, and one that is not owned refused");
            await AskAsync(session, 4, MusicSystem.RequestFn, w => w.Int32(3).Wrappers(Wrapper.Name("Bass001")));
            Expect((await TakeAsync()).Contains((4, Radio(3, [.. own, "MissionEleven"]))), "favourite taken away");
            options.Database.Update("check", p => p with { Events = p.Events! with { Songs = [.. data.Progression.Records.Values.SelectMany(r => r)] } });
            await AskAsync(session, 4, MusicSystem.RequestFn, w => w.Default().Wrappers());
            Expect((await TakeAsync()).Count(b => b.Channel == 4) > 1, "the whole list travels in pieces");
            Expect(MusicSystem.Owned(data, options.GetPlayerProfile()!).Count == data.Progression.Songs.Count(s => s.Listed), "a song that no record gives");

            // Tank: the state of the client brings the ability to shoot, and it goes with the state or with the vehicle.
            var pawn = session.FormationPawns[0];
            var mine = session.Abilities.Values.First(a => a.Pawn == pawn.ActorGuid);
            const string Shell = "Buff_CarWeapon_Tank_RPG";
            var router = new WorldRpcRouter(_ => { }, clock: server.FightClock, onVehicleCombat: server.HandleVehicleCombatAsync);
            async Task StateAsync(int function, int id)
            {
                var body = new BitWriter();
                body.WriteBit(true); body.WriteBits((uint)id, 7);
                var call = new BitWriter();
                call.WriteBits((ulong)function, 3); call.WritePackedUInt32((uint)body.Position); call.WriteBitsFrom(body.ToRawBytes(), body.Position);
                var w = new BitWriter();
                w.WriteBits(0, 2); w.WritePackedUInt64(1); w.WriteByte(5); w.WritePackedUInt64(pawn.ActorGuid);
                byte[] name = System.Text.Encoding.UTF8.GetBytes(TutorialSystem.StateComponentName + "\0");
                w.WriteInt32(name.Length); w.WriteBytes(name); w.WriteUInt32(0x12345678);
                w.WritePackedUInt32((uint)call.Position); w.WriteBitsFrom(call.ToRawBytes(), call.Position);
                await router.HandlePayloadAsync(session, w.ToRawBytes(), 0, w.Position, pawn.ChannelIndex, true);
            }
            bool Armed() => mine.BuffOf(Shell) is not null && mine.CanUse("GA_Tank_RPG");
            Task BoardAsync(string vehicle) => AskAsync(session, 3, GotOnFn, w => { w.Raw.WriteBit(true); w.Raw.WriteBits(1, 2); w.Name(vehicle); });
            await BoardAsync("Vehicle045");
            Expect(session.Vehicle == "Vehicle045" && !Armed(), "driving the tank");
            await StateAsync(TutorialSystem.EnterStateToServerFn, TutorialSystem.VehicleCombatState);
            Expect(Armed(), "the tank does not shoot");
            Expect((await TakeAsync()).Count(b => b.Channel == pawn.ChannelIndex) >= 2, "the shot is not sent");
            await StateAsync(TutorialSystem.EnterStateToServerFn, TutorialSystem.VehicleCombatState);
            Expect((await TakeAsync()).Count == 0, "the shot is given twice");
            await StateAsync(TutorialSystem.BreakStateToServerFn, 3);
            Expect(Armed(), "another state takes the shot away");
            await StateAsync(TutorialSystem.BreakStateToServerFn, TutorialSystem.VehicleCombatState);
            Expect(mine.BuffOf(Shell) is null && !mine.CanUse("GA_Tank_RPG"), "the shot stays");
            await StateAsync(TutorialSystem.EnterStateToServerFn, TutorialSystem.VehicleCombatState);
            Expect(Armed(), "second time");
            await AskAsync(session, 3, GettingOffFn, w => w.Raw.WriteBits(3, 3));
            Expect(session.Vehicle is null && !Armed(), "the shot stays after getting off");
            await BoardAsync("vehicle010");
            await StateAsync(TutorialSystem.EnterStateToServerFn, TutorialSystem.VehicleCombatState);
            Expect(!Armed(), "a car without weapon shoots");
            // Official requests of 27/12: the car and the way of getting on.
            foreach (var (hex, bits) in OfficialBoarding)
            {
                await server.HandleRequestAsync(session, 3, GotOnFn, new RpcReader(new BitReader(Convert.FromHexString(hex)), bits));
                Expect(session.Vehicle == "vehicle010", $"official request read as {session.Vehicle}");
            }
            foreach (string vehicle in new[] { "Vehicle045", "Vehicle045_game" })
                Expect(VehicleSystem.WeaponOf(vehicle) is { } name && data.Kits.Of(name) is { Grants.Count: 1, Seconds: < 0 }, $"weapon of {vehicle}");
            Expect(Lines().All(l => !l.Contains("not understood") && !l.Contains("Exception")), string.Join(" | ", Lines().Where(l => l.Contains("not understood") || l.Contains("Exception")).Take(3)));
        }
        finally { File.Delete(path); }
        return failures;
    }

    const string OfficialSongs = "420000003C340000002400000020BDD5CD95C1C0C4000410000000000000003C30000000200000000885CDCDC1C0C4000410000000000000003C380000002800000020A5C121BDC1C1C0C4000410000000000000003C480000003800000034A5CDCDA5BDB915B195D995B9010410000000000000003C340000002400000038A59DA1D149D5B9010410000000000000003C300000002000000014B1E5CDA5D5B5010410000000000000003C380000002800000090C99585B5B185B991010410000000000000003C4000000030000000D0A591959DC985D9A5D1E50104100000000000000000";
    static readonly (string Hex, int Bits)[] OfficialBoarding = [("6B010000C0AE0C2D6D8CAD0C2606060000000000", 157), ("5A000000B02B434B1B632B838981010000000000", 155)];

    /// <summary>Channel, number and content of a reliable message of the server. Null for those that open or close a channel.</summary>
    static (int Channel, int Sequence, string Payload)? ReadBunch(byte[] packet)
    {
        var r = new BitReader(packet);
        r.ReadBits(6);
        int words = (int)(r.ReadUInt32() & 0xF) + 1;
        for (int i = 0; i < words; i++) r.ReadUInt32();
        if (r.ReadBit()) { r.ReadBits(10); if (r.ReadBit()) r.ReadByte(); }
        if (r.ReadBit()) return null;
        r.ReadBit();
        if (!r.ReadBit()) return null;
        int channel = (int)r.ReadPackedUInt32();
        r.ReadBits(2);
        bool partial = r.ReadBit();
        int sequence = (int)r.ReadBits(10);
        if (partial) r.ReadBits(3);
        if (!r.ReadBit()) return null;
        r.ReadPackedUInt32();
        int size = 0;
        for (int mask = 1; size + mask < 8192; mask <<= 1) if (r.ReadBit()) size |= mask;
        return (channel, sequence, string.Concat(Enumerable.Range(0, size).Select(_ => r.ReadBit() ? '1' : '0')));
    }
}
