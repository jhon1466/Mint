using System.Net.Sockets;
using System.Text.Json;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.Gate;

namespace Mint.GameServer.Gate;

/// <summary>Offline check of the protagonist choice: official bytes, and the whole exchange over a real gate connection.</summary>
internal static class RoleCheck
{
    /// <param name="login">A 0x452 message.</param>
    public static async Task<bool> RunAsync(GameDataManager data, byte[] login, string uid, string? capture, Action<string> log)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }

        if (capture is not null)
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(capture));
            var official = doc.RootElement.EnumerateArray().Where(m => m[1].GetUInt32() is GateMessageId.RoleList or GateMessageId.CreateRole)
                .Select(m => (Id: m[1].GetUInt32(), Bytes: Convert.FromHexString(m[2].GetString()!))).ToList();
            Expect(official.Count == 3, $"official messages: {official.Count}");
            // 0x45D: one login and the two changes of map (into the studio and back).
            var entries = doc.RootElement.EnumerateArray().Where(m => m[1].GetUInt32() == GateMessageId.EnterWorld).Select(m => Convert.FromHexString(m[2].GetString()!)).ToList();
            Expect(entries.Count >= 3, $"official entries: {entries.Count}");
            foreach (var (bytes, i) in entries.Select((b, i) => (b, i)))
            {
                var t = FbTable.Root(bytes);
                ulong U64(int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at));
                byte[] mine = GateReplies.EnterWorld(t.GetString(1)!, t.GetString(4)!, t.GetString(5) ?? "", t.GetString(8)!, U64(96), U64(88), t.GetString(3)!, changingMap: i > 0);
                Expect(bytes.AsSpan().SequenceEqual(mine), $"entry {i} differs:\n    {Convert.ToHexString(bytes)}\n    {Convert.ToHexString(mine)}");
            }
            foreach (var (id, bytes) in official)
            {
                byte[] mine;
                if (id == GateMessageId.CreateRole) mine = CreateRoleRequest.Parse(bytes).Serialize();
                else
                {
                    var t = FbTable.Root(bytes);
                    string account = t.GetString(0)!, hash = t.GetString(1) ?? "";
                    mine = hash.Length == 0 ? RoleList.Empty(account)
                        : RoleList.Single(account, hash, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(0x80)), 0);
                }
                Expect(bytes.AsSpan().SequenceEqual(mine), $"0x{id:x} differs: official {bytes.Length} B, Mint {mine.Length} B {Convert.ToHexString(mine)}");
            }
        }

        foreach (int sex in new[] { 0, 1 })
        {
            string hero = data.Protagonists[sex], path = Path.Combine(Path.GetTempPath(), $"mint-role-{Guid.NewGuid():N}.json");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                PlayerDatabase Open() => new("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, skipTutorialForNewPlayers: false, starter: RewardSystem.DefaultStarter);
                var db = Open();
                var server = new GateServer(new GateOptions { Port = 0, GameData = data }, _ => { }, players: db);
                server.Start();
                _ = server.RunAsync(cts.Token);
                async Task<(TcpClient Tcp, NetworkStream Stream)> Login()
                {
                    var tcp = new TcpClient();
                    await tcp.ConnectAsync("127.0.0.1", server.Port, cts.Token);
                    await GateFrame.WriteAsync(tcp.GetStream(), login, cts.Token);
                    return (tcp, tcp.GetStream());
                }
                async Task<List<GateEnvelope>> Read(NetworkStream s, int count)
                {
                    var list = new List<GateEnvelope>();
                    while (list.Count < count) list.Add(GateEnvelope.Parse(await GateFrame.ReadAsync(s, cts.Token) ?? throw new EndOfStreamException()));
                    return list;
                }
                uint[] entry = [GateMessageId.EnterWorld, GateMessageId.HeartbeatReply, GateMessageId.PlayerData, GateMessageId.PlayerData];

                var (first, stream) = await Login();
                var got = await Read(stream, 3);
                Expect(got.Select(e => e.MessageId).SequenceEqual([GateMessageId.ServerInfo, GateMessageId.SessionHash, GateMessageId.RoleList]) &&
                    got[2].Payload.AsSpan().SequenceEqual(RoleList.Empty(uid)), "a new account gets an empty role list");
                Expect(db.MustChooseRole(uid), "nothing is stored before choosing");
                // Another account and an unknown value are ignored; the valid choice is answered.
                foreach (var request in new[] { new CreateRoleRequest("someone", sex), new CreateRoleRequest(uid, 7), new CreateRoleRequest(uid, sex) })
                    await GateFrame.WriteAsync(stream, new GateEnvelope(GateMessageId.CreateRole, null, request.Serialize()).Serialize(), cts.Token);
                got = await Read(stream, 5);
                Expect(got.Select(e => e.MessageId).SequenceEqual([GateMessageId.RoleList, .. entry]), "answer to the choice");
                var travel = FbTable.Root(got[1].Payload);
                Expect(travel.GetString(8) == data.Characters[hero].BlueprintPath && travel.GetString(3) == RoleList.SaveInfo(sex), $"enters as {travel.GetString(8)}");
                first.Dispose();

                var player = Open().GetOrCreatePlayer(uid);
                Expect(player.Sex == sex && player.Characters is [{ } only] && only.CharacterId == hero && player.Formation!.SequenceEqual([hero]) &&
                    player.ActiveCharacterId == hero && player.Forks is [{ } fork] && fork.CharacterId == hero && player.Quests is { Count: > 0 }, $"stored account of {hero}");
                Expect(data.GetCharacterStats(hero, 1, 0) is { Hp: > 0 } && data.CharacterAbilities[hero].Count > 0 && data.AbilityAssets.ContainsKey(hero), $"game data of {hero}");

                var (second, again) = await Login();
                got = await Read(again, 6);
                Expect(got.Select(e => e.MessageId).SequenceEqual([GateMessageId.ServerInfo, GateMessageId.SessionHash, .. entry]), "the second login does not ask");
                // The door to another map: the same messages again, without a place and marked as a change of map.
                db.SaveMap(uid, "DLC_FilmOrbit_map_WP", data.World.Transfers["DLC_FilmOrbit_Entrance"].Transform);
                await server.TravelAsync(uid, cts.Token);
                got = await Read(again, 4);
                Expect(got.Select(e => e.MessageId).SequenceEqual(entry) && FbTable.Root(got[0].Payload) is var door && door.GetString(5) == "" && door.GetUInt32(11) == 3 &&
                    door.GetString(3) == "TagOthers", "change of map");
                await server.TravelAsync("nobody", cts.Token);
                second.Dispose();
            }
            finally { cts.Cancel(); File.Delete(path); }
        }

        // An account that played before Mint asked keeps its progress.
        string oldPath = Path.Combine(Path.GetTempPath(), $"mint-role-{Guid.NewGuid():N}.json");
        try
        {
            var db = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", oldPath, starter: RewardSystem.DefaultStarter);
            string from = data.Protagonists[0], to = data.Protagonists[1], ability = data.MaleAbilities.Keys.First();
            var before = db.Update("old", p => RewardSystem.Apply(data, p, [new("Gold", 500), new("CharacterCard_1019", 1)]) with
            {
                RoleLevel = 9, CompletedQuests = ["q100001"],
                Characters = [p.Characters![0] with { Level = 20, Abilities = new() { [ability] = 3 } }, new PlayerCharacter("1019", 5)],
            });
            Expect(db.MustChooseRole("old"), "an account without choice is asked once");
            var after = db.Update("old", p => AccountSystem.ChooseRole(data, p, 1));
            Expect(!db.MustChooseRole("old") && after.RoleLevel == 9 && after.CompletedQuests!.Count == 1 && after.Items!.SequenceEqual(before.Items!) &&
                after.Characters!.Select(c => (c.CharacterId, c.Level)).SequenceEqual([(to, 20), ("1019", 5)]) &&
                after.Characters![0].AbilityLevel(data.MaleAbilities[ability]) == 3 && after.Forks!.All(f => f.CharacterId != from), "progress kept after choosing");
            // E-142: the sex can be changed later, there and back, a day apart, and nothing is lost.
            var day = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var changed = AccountSystem.ChangeSex(data, after, day);
            Expect(changed is not null && changed.Sex != after.Sex && changed.Characters![0] is { Level: 20 } other && other.CharacterId == from && changed.Characters!.Count == 2 &&
                changed.Forks!.Count == after.Forks!.Count && changed.Items!.SequenceEqual(after.Items!) && changed.Events!.SexChanged == day.UtcTicks, "change of sex");
            Expect(changed is null || AccountSystem.ChangeSex(data, changed, day.AddHours(23)) is null, "changed twice in a day");
            Expect(changed is null || AccountSystem.ChangeSex(data, changed, day.AddHours(25)) is { } back && back.Sex == after.Sex && back.Characters![0].CharacterId == to &&
                back.Characters[0].AbilityLevel(data.MaleAbilities[ability]) == 3, "back to the first one");
        }
        finally { File.Delete(oldPath); }

        foreach (string failure in failures) log($"  FAIL {failure}");
        log($"{(failures.Count == 0 ? "PASS" : "FAIL")} protagonist choice (official bytes, both options, refusals, second login, existing account)");
        return failures.Count == 0;
    }
}
