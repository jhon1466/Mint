using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Gm;

/// <summary>Offline check of the GM API: real HTTP requests, the stored account, and the packets a connected client gets.</summary>
internal static class GmCheck
{
    public static async Task<bool> RunAsync(GameDataManager data, Action<string> log)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
    string folder = Directory.CreateTempSubdirectory("mint-gm-").FullName, path = Path.Combine(folder, "players.db");
        const string token = "test-token-0123456789-abcdef";
        try
        {
            PlayerDatabase Open() => new("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, skipTutorialForNewPlayers: false, starter: RewardSystem.DefaultStarter);
            var db = Open();
            db.GetOrCreatePlayer("a");
            db.GetOrCreatePlayer("b");
            foreach (string uid in new[] { "a", "b" })
                db.Update(uid, p => QuestSystem.BeginStory(data, AccountSystem.ChooseRole(data, p, 0)));
            var options = new WorldReplicationOptions { GameData = data, Database = db };
            using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            sink.Client.ReceiveBufferSize = 4 << 20;
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var lines = new List<string>();
            var world = new WorldServer(0, line => { lock (lines) lines.Add(line); }, options);
            await using var api = new GmApi(data, db, world, token);
            await api.StartAsync(0);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{api.Port}/api/gm/") };

            foreach (string? wrong in new[] { null, "", "test-token-0123456789-abcdeX" })
            {
                http.DefaultRequestHeaders.Remove("X-GM-Token");
                if (wrong is not null) http.DefaultRequestHeaders.TryAddWithoutValidation("X-GM-Token", wrong);
                Expect((await http.GetAsync("status")).StatusCode == HttpStatusCode.Unauthorized, $"token '{wrong}' accepted");
                Expect((await http.DeleteAsync("accounts/b")).StatusCode == HttpStatusCode.Unauthorized && db.FindPlayer("b") is not null, "delete without token");
            }
            http.DefaultRequestHeaders.Remove("X-GM-Token");
            http.DefaultRequestHeaders.Add("X-GM-Token", token);

            async Task<(bool Ok, JsonElement Body)> Post(string uid, string operation, object body)
            {
                var response = await http.PostAsJsonAsync($"accounts/{uid}/{operation}", body);
                return (response.IsSuccessStatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
            }
            async Task Does(string uid, string operation, object body, Func<PlayerProfile, bool> then, bool live = false)
            {
                var (ok, answer) = await Post(uid, operation, body);
                Expect(ok && answer.GetProperty("live").GetBoolean() == live && then(db.FindPlayer(uid)!), $"{operation} {JsonSerializer.Serialize(body)}: {answer}");
            }
            async Task Refuses(string uid, string operation, object body)
            {
                string before = JsonSerializer.Serialize(db.FindPlayer(uid));
                var (ok, answer) = await Post(uid, operation, body);
                Expect(!ok && answer.TryGetProperty("error", out _) && JsonSerializer.Serialize(db.FindPlayer(uid)) == before, $"{operation} {JsonSerializer.Serialize(body)} accepted: {answer}");
            }
            long Has(PlayerProfile p, string id) => p.Items?.FirstOrDefault(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase))?.Amount ?? 0;

            var catalog = await http.GetFromJsonAsync<JsonElement>("catalog");
            Expect(catalog.GetProperty("items").GetArrayLength() > 1000 && catalog.GetProperty("forks").GetArrayLength() > 50 &&
                catalog.GetProperty("characters").GetArrayLength() > 15 && catalog.GetProperty("fashions").GetArrayLength() > 50 &&
                catalog.GetProperty("vehicles").GetArrayLength() == 35, "catalog");
            Expect(catalog.GetProperty("characters").EnumerateArray().All(c =>
                c.GetProperty("maxBreakthrough").GetInt32() > 0 && c.GetProperty("maxAwaken").GetInt32() > 0), "character limits");
            string other = catalog.GetProperty("characters").EnumerateArray().First(c => !c.GetProperty("protagonist").GetBoolean()).GetProperty("id").GetString()!;
            string fashion = catalog.GetProperty("fashions").EnumerateArray().First(f => f.GetProperty("characterId").GetString() == "1019").GetProperty("id").GetString()!;
            string vehicle = catalog.GetProperty("vehicles").EnumerateArray().First(v => v.GetProperty("id").GetString() == "vehicle026").GetProperty("id").GetString()!;
            Expect((await http.GetFromJsonAsync<JsonElement>("accounts")).GetArrayLength() == 2, "accounts");

            // An account that is not playing.
            await Does("a", "items", new { id = "Gold", amount = 5000 }, p => Has(p, "Gold") == 5000);
            await Does("a", "remove-item", new { id = "Gold", amount = 2000 }, p => Has(p, "Gold") == 3000);
            await Refuses("a", "remove-item", new { id = "Gold", amount = 3001 });
            await Refuses("a", "items", new { id = "Gold", amount = -5 });
            await Refuses("a", "items", new { id = "Gold", amount = long.MaxValue });
            await Refuses("a", "items", new { id = "NoExiste", amount = 1 });
            await Refuses("a", "items", new { id = data.Protagonists[1], amount = 1 });
            await Does("a", "forks", new { id = "fork_PaperPlane", amount = 2 }, p => p.Forks!.Count == 3);
            await Refuses("a", "forks", new { id = "fork_PaperPlane", amount = 1000 });
            await Does("a", "character-level", new { id = "1051", level = 45 }, p => p.Characters![0] is { Level: 45, BreakthroughLevel: > 0 });
            await Refuses("a", "character-level", new { id = "1051", level = 999 });
            await Does("a", "character-breakthrough", new { id = "1051", breakthrough = 5 }, p => p.Characters![0] is { Level: 60, BreakthroughLevel: 5 });
            await Refuses("a", "character-breakthrough", new { id = "1051", breakthrough = 99 });
            await Does("a", "character-awaken", new { id = "1051", awaken = 6 }, p => p.Characters![0].AwakenLevel == 6);
            await Refuses("a", "character-awaken", new { id = "1051", awaken = 7 });
            await Refuses("a", "character-breakthrough", new { id = other, breakthrough = 1 });
            await Refuses("a", "character-level", new { id = other, level = 10 });
            await Does("a", "fashions", new { id = fashion }, p => Has(p, fashion) == 1);
            await Refuses("a", "fashions", new { id = fashion });
            await Refuses("a", "fashions", new { id = "Gold" });
            await Does("a", "all-fashions", new { }, p => p.Items!.Count(i => data.Progression.Items.TryGetValue(i.ItemId, out var item) && item.Type == "FASHION") > 20);
            await Does("a", "vehicles", new { id = vehicle }, p => Has(p, vehicle) == 1);
            await Refuses("a", "vehicles", new { id = vehicle });
            await Refuses("a", "vehicles", new { id = "vehicle031" });
            await Refuses("a", "vehicles", new { id = "Gold" });
            await Does("a", "all-vehicles", new { }, p => p.Items!.Count(i => data.Progression.Vehicles.ContainsKey(i.ItemId)) > 30);
            await Does("a", "characters", new { id = other }, p => p.Characters!.Count == 2);
            await Refuses("a", "characters", new { id = other });
            await Refuses("a", "characters", new { id = data.Protagonists[1] });
            await Does("a", "teleports", new { }, p => p.Teleports!.Count == data.BigWorldTeleports.Count);
            await Refuses("a", "teleports", new { });
            await Does("a", "role-level", new { level = 12 }, p => p is { RoleLevel: 12, RoleExp: 0 } && p.Mails is { Count: > 0 });
            await Refuses("a", "role-level", new { level = 5 });
            await Refuses("a", "role-level", new { level = 999 });
            await Does("a", "finish-quest", new { id = QuestSystem.FirstQuest }, p => p.CompletedQuests!.Contains(QuestSystem.FirstQuest) && p.Quests!.Count > 0);
            await Refuses("a", "finish-quest", new { id = QuestSystem.FirstQuest });
            await Refuses("a", "rename", new { });
            await Refuses("zz", "items", new { id = "Gold", amount = 1 });
            Expect(db.FindPlayer("zz") is null, "unknown account created");

            // Automatic items: packs are opened, the ones Mint cannot use are neither listed nor accepted.
            var offered = catalog.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToList();
            Expect(offered.All(id => data.Progression.Items[id] is { AutoUse: false } or { AutoUseDropId: not null } || id.Equals(RewardSystem.RoleExpItem, StringComparison.OrdinalIgnoreCase)), "catalog offers items that would be lost");
            foreach (string pack in offered.Where(id => data.Progression.Items[id].AutoUseDropId is not null).Take(5))
                await Does("a", "items", new { id = pack, amount = 1 }, p => Has(p, pack) == 0);
            await Refuses("a", "items", new { id = data.Progression.Items.First(i => i.Value is { AutoUse: true, AutoUseDropId: null, AppearanceId: null } && !i.Key.Equals(RewardSystem.RoleExpItem, StringComparison.OrdinalIgnoreCase)).Key, amount = 1 });

            // The account that is in the world gets every change at once.
            options.SetPlayerRoleId(db.FindPlayer("b")!.EntityId);
            options.SetPlayerUid("b");
            world.ClockEnabled = false; // only what each request sends is counted
            await world.EnterForCheckAsync(udp, (IPEndPoint)sink.Client.LocalEndPoint!);
            var calls = new List<int>(); // PlayerState functions received since the last Drain, long ones put together
            async Task<int> Drain()
            {
                calls.Clear();
                await Task.Delay(150);
                int n = 0;
                BitWriter? whole = null;
                while (sink.Available > 0)
                {
                    byte[] packet = (await sink.ReceiveAsync()).Buffer;
                    Expect(packet.Length <= 1200, "packet size");
                    n++;
                    if (AppearanceCheck.StatePiece(packet) is not { } piece) continue;
                    if (piece.First) whole = new BitWriter();
                    whole?.WriteBitsFrom(piece.Bits.ToRawBytes(), piece.Bits.Position);
                    if (!piece.Last || whole is null) continue;
                    if (AppearanceCheck.Function(whole) is { } function) calls.Add(function);
                    whole = null;
                }
                return n;
            }
            Expect(await Drain() > 0 && world.OnlinePlayer == "b", "world entry");
            await Does("b", "items", new { id = "Gold", amount = 10 }, p => Has(p, "Gold") == 10, live: true);
            Expect(await Drain() > 0, "live item not sent");
            await Does("b", "character-level", new { id = "1051", level = 30 }, p => p.Characters![0].Level == 30, live: true);
            Expect(await Drain() > 0 && calls.Contains(243), "live level not sent with ClientCharacterUpgrade (243)");
            await Does("b", "character-breakthrough", new { id = "1051", breakthrough = 3 }, p => p.Characters![0] is { Level: 40, BreakthroughLevel: 3 }, live: true);
            Expect(await Drain() > 0, "live breakthrough not sent");
            await Does("b", "character-awaken", new { id = "1051", awaken = 4 }, p => p.Characters![0].AwakenLevel == 4, live: true);
            Expect(await Drain() > 0 && calls.Contains(238), "live awakening not sent with ClientCharacterAwaken (238)");
            await Does("b", "fashions", new { id = fashion }, p => Has(p, fashion) == 1, live: true);
            Expect(await Drain() > 0 && calls.Contains(AppearanceSystem.UnlockFn), "live outfit not unlocked");
            await Does("b", "vehicles", new { id = vehicle }, p => Has(p, vehicle) == 1, live: true);
            Expect(await Drain() > 0 && calls.Contains(VehicleSystem.ListFn), "live vehicle not in the garage");
            await Does("b", "all-vehicles", new { }, p => p.Items!.Count(i => data.Progression.Vehicles.ContainsKey(i.ItemId)) > 30, live: true);
            Expect(await Drain() > 0 && calls.Contains(VehicleSystem.ListFn), "live vehicle list not sent");
            await Does("b", "all-fashions", new { }, p => AppearanceSystem.Unlocked(data, p).Count > 20, live: true);
            await Drain();
            Expect(calls.Count(c => c == AppearanceSystem.UnlockFn) > 20, $"only {calls.Count(c => c == AppearanceSystem.UnlockFn)} outfits unlocked");
            await Does("b", "all-characters", new { }, p => p.Characters!.Count == data.PlayableCharacters.Count - 1, live: true);
            Expect(await Drain() > 0, "live characters not sent");
            await Does("b", "role-level", new { level = 20 }, p => p.RoleLevel == 20, live: true);
            Expect(await Drain() > 0, "live account level not sent");
            await Does("a", "items", new { id = "Gold", amount = 1 }, p => Has(p, "Gold") >= 3001);

            // The client reconnects: gifts go to the new connection, not to the one it left behind.
            using (var second = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                second.Client.ReceiveBufferSize = 4 << 20;
                await world.EnterForCheckAsync(udp, (IPEndPoint)second.Client.LocalEndPoint!);
                await Task.Delay(150);
                var entry = new List<int>();
                BitWriter? whole = null;
                while (second.Available > 0)
                {
                    if (AppearanceCheck.StatePiece((await second.ReceiveAsync()).Buffer) is not { } piece) continue;
                    if (piece.First) whole = new BitWriter();
                    whole?.WriteBitsFrom(piece.Bits.ToRawBytes(), piece.Bits.Position);
                    if (piece.Last && whole is not null) { if (AppearanceCheck.Function(whole) is { } function) entry.Add(function); whole = null; }
                }
                Expect(entry.Contains(AppearanceSystem.PropertiesFn) && entry.Contains(VehicleSystem.ListFn), "outfits or vehicles missing when entering again");
                await Drain();
                await Does("b", "items", new { id = "Gold", amount = 5 }, p => Has(p, "Gold") >= 15, live: true);
                await Task.Delay(150);
                Expect(second.Available > 0 && sink.Available == 0, "gift sent to the old connection");
            }
            Expect((await http.DeleteAsync("accounts/b")).StatusCode == HttpStatusCode.Conflict && db.FindPlayer("b") is not null, "deleted while playing");

            Expect((await http.DeleteAsync("accounts/a")).IsSuccessStatusCode && db.FindPlayer("a") is null, "delete");
            var backups = Directory.GetFiles(folder, "*.bak");
            Expect(backups.Length == 1 && new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", backups[0]).FindPlayer("a") is not null, "SQLite copy before deleting");
            var memoryB = db.FindPlayer("b")!;
            var reopenedB = Open().FindPlayer("b")!;
            bool sameB = JsonNode.DeepEquals(JsonSerializer.SerializeToNode(reopenedB), JsonSerializer.SerializeToNode(memoryB));
            if (!sameB)
            {
                var before = JsonSerializer.SerializeToNode(memoryB)!.AsObject();
                var after = JsonSerializer.SerializeToNode(reopenedB)!.AsObject();
                foreach (var property in before)
                    if (!JsonNode.DeepEquals(property.Value, after[property.Key]))
                        log($"    DIFF {property.Key}: memory={property.Value?.ToJsonString()} sqlite={after[property.Key]?.ToJsonString()}");
            }
            Expect(sameB, "account after reopening");
            if (failures.Count > 0) lock (lines) foreach (string line in lines.TakeLast(20)) log($"    {line}");
        }
        finally { Directory.Delete(folder, recursive: true); }
        foreach (string failure in failures) log($"  {failure}");
        log($"{(failures.Count == 0 ? "PASS" : "FAIL")} GM API: token, gifts, levels, quests, refusals, live client and deletion with copy");
        return failures.Count == 0;
    }
}
