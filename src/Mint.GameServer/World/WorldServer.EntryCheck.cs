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
            var raw = new List<string>(); // packets that open or close a channel
            async Task<List<(int Channel, string Payload)>> TakeAsync()
            {
                sent.Clear();
                raw.Clear();
                while (sink.Available > 0)
                {
                    byte[] packet = (await sink.ReceiveAsync()).Buffer;
                    if (ReadBunch(packet) is { } bunch)
                    {
                        if (bunches.TryGetValue((bunch.Channel, bunch.Sequence), out string? other))
                        {
                            if (other != bunch.Payload) Expect(false, $"channel {bunch.Channel} uses the number {bunch.Sequence} twice");
                            continue; // sent again
                        }
                        bunches[(bunch.Channel, bunch.Sequence)] = bunch.Payload;
                        sent.Add((bunch.Channel, bunch.Payload));
                    }
                    else
                    {
                        var all = new BitReader(packet);
                        raw.Add(string.Concat(Enumerable.Range(0, packet.Length * 8).Select(_ => all.ReadBit() ? '1' : '0')));
                    }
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
            var router = new WorldRpcRouter(_ => { }, clock: server.FightClock, onVehicleCombat: server.HandleVehicleCombatAsync, onSelfieDrone: server.HandleSelfieDroneAsync);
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

            // Park (E-84): the weapon and the effects come with the game and go with it.
            session.ActivePawnGuid = pawn.ActorGuid;
            foreach (string lent in new[] { "AirGun_01", "DropTower_01" })
            {
                var info = data.Pukaland.Games[lent];
                string shot = PukalandSystem.ToolOf(info)!.Value.Effect, ability = data.Kits.Of(shot)!.Grants[0].Ability.Split('/')[^1];
                await server.CloseWeaponAsync(session, pawn, CancellationToken.None);
                await server.OpenWeaponAsync(session, pawn, CancellationToken.None);
                bool usual = session.Weapons.TryGetValue(pawn.ActorGuid, out var before);
                bool Wears() => info.Effects.All(e => mine.BuffOf(e) is not null);
                session.Pukaland = new PukalandSystem.Game(info, Guid.NewGuid().ToByteArray(), DateTimeOffset.UtcNow, new HashSet<string>());
                await server.FitParkAsync(session);
                Expect(Wears() && mine.BuffOf(shot) is null && session.Weapons.GetValueOrDefault(pawn.ActorGuid) == before, $"{lent}: effects of the game");
                session.Pukaland = session.Pukaland with { Armed = true };
                await server.FitParkAsync(session);
                var held = session.Weapons.GetValueOrDefault(pawn.ActorGuid);
                Expect(mine.BuffOf(shot) is not null && mine.CanUse(ability) && held is not null && held != before, $"{lent}: no weapon ({mine.BuffOf(shot) is not null}, {ability} {mine.CanUse(ability)}, {held is not null}, {held != before})");
                await TakeAsync();
                await server.FitParkAsync(session);
                Expect((await TakeAsync()).Count == 0, $"{lent}: weapon given twice");
                // The drop tower takes its weapon back and lends it again in the same game (E-91).
                session.Pukaland = session.Pukaland with { Armed = false };
                await server.FitParkAsync(session);
                Expect(mine.BuffOf(shot) is null && Wears() && session.Weapons.TryGetValue(pawn.ActorGuid, out var usually) == usual && usually != held, $"{lent}: weapon kept after giving it back");
                session.Pukaland = session.Pukaland with { Armed = true };
                await server.FitParkAsync(session);
                Expect(mine.BuffOf(shot) is not null && mine.CanUse(ability), $"{lent}: weapon not lent again");
                await TakeAsync();
                session.Pukaland = session.Pukaland with { Over = true, Armed = false };
                await server.FitParkAsync(session);
                Expect(mine.BuffOf(shot) is null && !mine.CanUse(ability) && info.Effects.All(e => mine.BuffOf(e) is null), $"{lent}: the weapon stays");
                Expect(session.Weapons.ContainsKey(pawn.ActorGuid) == usual && session.Weapons.GetValueOrDefault(pawn.ActorGuid) != held && session.ParkLent.Pawn == 0, $"{lent}: the usual weapon does not come back");
            }
            session.Pukaland = new PukalandSystem.Game(data.Pukaland.Games["HauntedHouse_01"], Guid.NewGuid().ToByteArray(), DateTimeOffset.UtcNow, new HashSet<string>());
            await server.FitParkAsync(session);
            Expect(mine.BuffOf("GE_HauntedHouse") is not null, "haunted house: its effect is not put");
            session.Pukaland = session.Pukaland with { Over = true };
            await server.FitParkAsync(session);
            Expect(mine.BuffOf("GE_HauntedHouse") is null, "haunted house: its effect stays");
            session.Pukaland = null;
            await TakeAsync();

            // Selfie drone (E-57, F-293): the official requests of 27/12, from the selfie and twice in a row.
            session.ActivePawnGuid = pawn.ActorGuid;
            static string Fields(params (uint Handle, ulong Guid)[] fields)
            {
                var body = new BitWriter();
                body.WriteBit(false);
                foreach (var (handle, guid) in fields) { body.WritePackedUInt32(handle); body.WritePackedUInt64(guid); }
                body.WritePackedUInt32(0);
                var w = new BitWriter();
                w.WriteBits(3, 2); w.WritePackedUInt32((uint)body.Position); w.WriteBitsFrom(body.ToRawBytes(), body.Position);
                return Bits(w);
            }
            string Restart(ulong actor) => Bits(ActorRpcPacket.Block(CharacterSystem.ClientRestartFn, CharacterSystem.PlayerControllerFunctionCount, w => { w.WriteBit(true); w.WritePackedUInt64(actor); }));
            const ulong Player = CharacterSystem.PlayerStateGuid, Controller = CharacterSystem.PlayerControllerGuid;
            await TakeAsync();
            await StateAsync(TutorialSystem.EnterStateToServerFn, TutorialSystem.SelfieWalkState);
            Expect(session.Drone is null && (await TakeAsync()).Count == 0, "the selfie alone opens a drone");
            foreach (var (hex, x, y, z, yaw) in OfficialDrones)
            {
                await server.HandleRequestAsync(session, 3, ChangeToDroneFn, new RpcReader(new BitReader(Convert.FromHexString(hex)), 213));
                var opened = await TakeAsync();
                Expect(session.Drone is not null, "no drone");
                if (session.Drone is not { } drone) break;
                var place = new BitWriter();
                place.WriteBit(true); place.WriteBit(false); place.WriteDouble(x); place.WriteDouble(y); place.WriteDouble(z);
                place.WriteBit(true); place.WriteBit(false); place.WriteBit(true); place.WriteUInt16(yaw); place.WriteBit(false);
                Expect(raw.Count(b => b.Contains(Bits(place))) == 1, "the drone is not where the client asks");
                Expect(opened.Count == 3, $"{opened.Count} messages with the drone, not 3");
                Expect(opened.Contains((3, Restart(drone.ActorGuid))), "the drone is not possessed");
                Expect(opened.Contains((pawn.ChannelIndex, Fields((19, 0), (20, 0)))), "the character is not let go");
                Expect(opened.Contains((3, Fields((18, drone.ActorGuid), (30, drone.ActorGuid)))), "the controller does not take the drone");
                await server.HandleRequestAsync(session, 3, ChangeToDroneFn, new RpcReader(new BitReader(Convert.FromHexString(hex)), 213));
                Expect((await TakeAsync()).Count == 0 && session.Drone == drone, "a second drone");
                await server.HandleRequestAsync(session, 3, RestoreFromDroneFn, new RpcReader(new BitReader([]), 0));
                var closed = await TakeAsync();
                Expect(session.Drone is null && closed.Count == 3 && raw.Count == 1, "the drone is not closed at once");
                Expect(closed.Contains((3, Restart(pawn.ActorGuid))), "the character is not possessed again");
                Expect(closed.Contains((pawn.ChannelIndex, Fields((19, Player), (20, Controller)))), "the character is not given back");
                Expect(closed.Contains((3, Fields((18, pawn.ActorGuid), (30, 0)))), "the controller keeps the drone");
            }
            // E-124: who lives in the house is there when the player comes in, once, and leaves when it is sent away.
            var host = new PlayerProfile(1, 1, "0,0,0|0,0,0|1,1,1", "x") { Events = PlayerEvents.Empty with { Home = PlayerHome.Empty with { Houses = ["bigword_L_1"], Guests = [new PlayerGuest("bigword_L_1", "1075", 0)] } } };
            session.Room = "";
            await server.ReceiveGuestsAsync(session, host);
            Expect(session.Guests.Count == 0 && (await TakeAsync()).Count == 0 && raw.Count == 0, "a guest without a house");
            session.Room = "bigword_L_1";
            await server.ReceiveGuestsAsync(session, host);
            await TakeAsync();
            string body = string.Concat(raw);
            var words = new BitWriter();
            foreach (byte letter in System.Text.Encoding.ASCII.GetBytes("BP_CompanionCharacter_028")) words.WriteBits(letter, 8);
            int Others() => raw.Count(r => !r.Contains(Bits(words))); // a packet that is sent again does not count
            int lodging = session.Guests.GetValueOrDefault("1075").Channel;
            Expect(lodging > 0 && Others() == 0 && body.Contains(Bits(words)), $"guest in the house: {raw.Count} packets");
            await server.ReceiveGuestsAsync(session, host);
            Expect((await TakeAsync()).Count == 0 && Others() == 0 && session.Guests["1075"].Channel == lodging, "the same guest twice");
            session.Room = "";
            await server.ReceiveGuestsAsync(session, host);
            Expect(session.Guests.Count == 1, "the guest leaves with the player");
            await server.ReceiveGuestsAsync(session, host with { Events = PlayerEvents.Empty });
            await TakeAsync();
            Expect(session.Guests.Count == 0 && Others() == 1, $"the guest that was sent away stays: {session.Guests.Count} there, {raw.Count} packets, {sent.Count} messages");
            await StateAsync(TutorialSystem.BreakStateToServerFn, TutorialSystem.SelfieWalkState);
            Expect((await TakeAsync()).Count == 0, "leaving the selfie sends something");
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

    /// <summary>The way into the haunted house and into a lesson: the client knows where it is before its screen opens (E-86).</summary>
    static async Task<IReadOnlyList<string>> PlaceFailuresAsync(GameDataManager data)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add("place: " + what); }
        static string Bits(BitWriter w) { var r = new BitReader(w.ToRawBytes()); return string.Concat(Enumerable.Range(0, w.Position).Select(_ => r.ReadBit() ? '1' : '0')); }
        string path = Path.Combine(Path.GetTempPath(), $"mint-place-{Guid.NewGuid():N}.json");
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        sink.Client.ReceiveBufferSize = 16 << 20;
        try
        {
            var options = new WorldReplicationOptions { GameData = data, Database = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, starter: RewardSystem.DefaultStarter) };
            options.SetPlayerRoleId(1);
            options.SetPlayerUid("check");
            var house = data.Clones.HauntedHouse!;
            options.Database.Update("check", p => p with
            {
                TutorialSkipped = false, Sandbox = false, Quests = [], Map = house.Map, Transform = house.Start,
                Characters = [.. (p.Characters ?? []).Where(c => c.CharacterId != "1051"), new PlayerCharacter("1051")],
                Events = (p.Events ?? PlayerEvents.Empty) with { Clones = CloneSystem.Of(p) with { Inside = house.Id } },
            });
            bool begun = false;
            var server = new WorldServer(0, l => { if (l.Contains("world initial state sent")) begun = true; }, options) { _udp = udp, _pawnLoadDelay = TimeSpan.Zero, EntryDelay = TimeSpan.FromMilliseconds(1500) };
            var run = server._clone = new CloneSystem.Run(house, new CloneNode(-1, 0, "", 0, "", ""));
            var endpoint = (IPEndPoint)sink.Client.LocalEndPoint!;
            var state = new ControlSessionState(1, 1, 1, new byte[16]);
            server._connected[endpoint] = new byte[20];
            server._controlStates[endpoint] = state;
            using var stop = new CancellationTokenSource();
            var entry = server.SendInitialReplicationAsync(endpoint, state, stop.Token);
            while (!begun && !entry.IsCompleted) await Task.Delay(5);
            await Task.Delay(50);
            var place = new BitWriter();
            CloneSystem.WriteState(place, run);
            string wanted = Bits(place);
            bool told = false;
            while (sink.Available > 0) told |= ReadBunch((await sink.ReceiveAsync()).Buffer) is { Channel: 4 } bunch && bunch.Payload.Contains(wanted, StringComparison.Ordinal);
            Expect(begun && told, "the client is not told which dungeon it is in with the first state of the world");
            Expect(options.GetCharacterProgress("1051").Lent && options.IsTemporary("1051"), "the lent character is not marked as temporary");
            // The house does not wait for the menus: it starts with the main screen, once (E-87).
            var inside = server._sessions[endpoint];
            Expect(run.Step == CloneSystem.Step.Entering, "the house starts before its screen is up");
            for (int i = 0; i < 2; i++) await server.HandleRequestAsync(inside, PlayerStateChannel, MainScreenFn, new RpcReader(new BitReader([]), 0));
            Expect(run.Step == CloneSystem.Step.Fighting && run.Tasks.Count == 2 && inside.LoanTold == inside.Trial is not null, "the house does not start with its screen");
            stop.Cancel();
            try { await entry; } catch (OperationCanceledException) { }
            options.Database.Update("check", p => p with { Map = null, Events = p.Events! with { Clones = CloneSystem.Of(p) with { Inside = "" } } });
            Expect(!options.GetCharacterProgress("1051").Lent, "the own character stays marked after leaving");

            // The character is handed over when the client says that it has loaded it, not after a fixed time (E-103).
            begun = false;
            var quick = new WorldServer(0, l => { if (l.Contains("world initial state sent")) begun = true; }, options) { _udp = udp, _pawnLoadDelay = TimeSpan.Zero, EntryDelay = TimeSpan.FromSeconds(30) };
            var quickState = new ControlSessionState(1, 1, 1, new byte[16]);
            quick._connected[endpoint] = new byte[20];
            quick._controlStates[endpoint] = quickState;
            using var stopQuick = new CancellationTokenSource();
            var quickEntry = quick.SendInitialReplicationAsync(endpoint, quickState, stopQuick.Token);
            while (!begun && !quickEntry.IsCompleted) await Task.Delay(5);
            await Task.Delay(500);
            var arriving = quick._sessions[endpoint];
            Expect(!arriving.InitialSyncComplete, "the character is handed over before the client has loaded it");
            await quick.HandleRequestAsync(arriving, 3, CharacterLoadedFn, new RpcReader(new BitReader([]), 0));
            for (int i = 0; i < 100 && !arriving.InitialSyncComplete; i++) await Task.Delay(50);
            Expect(arriving.InitialSyncComplete, "the player waits although the client has loaded the character");
            stopQuick.Cancel();
            try { await quickEntry; } catch (OperationCanceledException) { }
            while (sink.Available > 0) await sink.ReceiveAsync();

            // An effect of the park waits until the client has loaded it: flag in the header, and its number after the names.
            var basis = new byte[16];
            byte[] Named(ulong[] first) => ActorPropertyPacket.CreateSubobject(basis, 1, 1, 0, 5, 1, 77, 6, "AbilitySystemComponent", [], fieldStreamOnly: w => w.WriteBit(true), extraExports: [(901, 902, "Default__A_C", "/Game/A")], mustBeMapped: first);
            var list = new BitWriter();
            list.WriteUInt16(1);
            list.WritePackedUInt64(901);
            Expect(ReadBunch(Named([901]))!.Value.Payload.Length == ReadBunch(Named([]))!.Value.Payload.Length + list.Position && ReadBunch(Named([901]))!.Value.Payload.Contains(Bits(list), StringComparison.Ordinal), "the effect is not asked for before it is used");
            Expect(data.Pukaland.Games.Values.SelectMany(g => g.Effects.Concat(PukalandSystem.ToolOf(g) is { } tool ? [tool.Effect] : [])).All(e => LoadsLate(data.Kits.Of(e)!.Package)), "effects of the park that the client may not have loaded");

            static string End(string trial) { var w = new BitWriter(); QuestSystem.TrialNotice(trial).Args(new RpcWriter(w)); return Bits(w)[^9..]; }
            Expect(End("Trial01_Skia") == "110001100" && End(CloneTables.HouseKind) == "101001100", $"kind of lending: {End("Trial01_Skia")}, {End(CloneTables.HouseKind)}"); // the first, as in N1
        }
        catch (Exception ex) { Expect(false, $"{ex.GetType().Name}: {ex.Message}"); }
        finally { foreach (string file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileNameWithoutExtension(path) + "*")) try { File.Delete(file); } catch (IOException) { } }
        return failures;
    }

    const string OfficialSongs = "420000003C340000002400000020BDD5CD95C1C0C4000410000000000000003C30000000200000000885CDCDC1C0C4000410000000000000003C380000002800000020A5C121BDC1C1C0C4000410000000000000003C480000003800000034A5CDCDA5BDB915B195D995B9010410000000000000003C340000002400000038A59DA1D149D5B9010410000000000000003C300000002000000014B1E5CDA5D5B5010410000000000000003C380000002800000090C99585B5B185B991010410000000000000003C4000000030000000D0A591959DC985D9A5D1E50104100000000000000000";
    // Server_ChangeToDrone and the place where the official server put the drone.
    static readonly (string Hex, double X, double Y, double Z, ushort Yaw)[] OfficialDrones = [("D9F4EDFFBC4F058263658DB99D060182FA14DCF880C27681EA4508", -152827.8124827923, 135273.85780086138, 7009.251898648797, 33886), ("CD02E157F711EC81DF4A1A206F5D058262AB4D00AE156281FA6200", -90255.72947741076, 153046.94533757443, 4362.83984606473, 1583)];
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
