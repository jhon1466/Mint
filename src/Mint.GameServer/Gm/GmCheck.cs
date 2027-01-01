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
    /// <summary>
    /// Whether this copy works on this PC: tables, account file and GM API. It has no time limits and hardly writes, because it
    /// also runs on slow disks; the whole check runs before each release is published (E-123).
    /// </summary>
    public static async Task<bool> InstalledAsync(GameDataManager data, Action<string> log)
    {
        string folder = Directory.CreateTempSubdirectory("mint-gm-").FullName, path = Path.Combine(folder, "players.db"), step = "account file";
        const string token = "test-token-0123456789-abcdef";
        try
        {
            PlayerDatabase Open() => new("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, skipTutorialForNewPlayers: false, starter: RewardSystem.DefaultStarter);
            var db = Open();
            db.GetOrCreatePlayer("a");
            db.Update("a", p => QuestSystem.BeginStory(data, AccountSystem.ChooseRole(data, p, 0)));
            step = "GM API";
            await using var api = new GmApi(data, db, new WorldServer(0, _ => { }, new WorldReplicationOptions { GameData = data, Database = db }), token);
            await api.StartAsync(0);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{api.Port}/api/gm/"), Timeout = Timeout.InfiniteTimeSpan };
            bool closed = (await http.GetAsync("status")).StatusCode == HttpStatusCode.Unauthorized;
            http.DefaultRequestHeaders.Add("X-GM-Token", token);
            step = "game tables";
            var catalog = await http.GetFromJsonAsync<JsonElement>("catalog");
            bool tables = catalog.GetProperty("items").GetArrayLength() > 1000 && catalog.GetProperty("characters").GetArrayLength() > 15 && data.World.Quests.Count > 1000;
            step = "gift";
            bool given = (await http.PostAsJsonAsync("accounts/a/items", new { id = "Gold", amount = 5 })).IsSuccessStatusCode;
            bool kept = Open().FindPlayer("a")?.Items?.Any(i => i is { ItemId: "Gold", Amount: >= 5 }) == true;
            bool ok = closed && tables && given && kept;
            log($"{(ok ? "PASS" : "FAIL")} installed copy: token {closed}, tables {tables}, gift {given}, kept {kept}");
            return ok;
        }
        catch (Exception ex) { log($"FAIL installed copy, {step}: {ex.GetType().Name}: {ex.Message}"); return false; }
        finally { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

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
            // The missions of the journal, not their steps.
            var missions = MissionBook.Build(data);
            string MissionState(string id, IEnumerable<string> done, params string[] doing) => MissionBook.State(missions.First(m => m.Id == id),
                new PlayerProfile(1, 1, "", "", CompletedQuests: [.. done], Quests: [.. doing.Select(q => new PlayerQuest(q, [], 0))]));
            var prologue = missions.First(m => m.Id == "MP01");
            Expect(catalog.GetProperty("missions").GetArrayLength() == missions.Count && missions.Count is > 200 and < 260 && missions.All(m => m.Name.Length > 0 && m.Last.Count > 0) &&
                MissionState("MP01", ["q110027"]) == "done" && MissionState("MP01", prologue.Steps.Where(s => s != "q110027")) == "doing" && MissionState("MP01", [], "q100001") == "doing" &&
                MissionState("MP02", ["q110027"]) == "" && MissionState("MU01_02", ["q110088", "q110150"], "q110154") == "doing", "missions of the journal");
            log("missions: " + string.Join(", ", missions.GroupBy(m => m.Kind).Select(g => $"{g.Key} {g.Count()} ({g.Count(m => m.Doubts.Count > 0)} in doubt)")) +
                "; no way to the end: " + string.Join(",", missions.Where(m => !m.Reachable).Select(m => m.Id)));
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
            // The sheet of a character: abilities are raised as when playing, and its numbers are those of the game.
            string Skill(string part) => data.Progression.Abilities.Keys.First(k => k.Character == "1051" && k.Ability.Contains(part)).Ability;
            db.Update("a", p => p with { Characters = [p.Characters![0] with { SkillLevel = 1, Abilities = null, BreakthroughLevel = 2 }, .. p.Characters.Skip(1)] });
            await Refuses("a", "character-ability", new { id = "1051", ability = Skill("Melee"), level = 10 }); // needs more ascension
            await Does("a", "character-breakthrough", new { id = "1051", breakthrough = 6 }, p => p.Characters![0].BreakthroughLevel == 6);
            await Does("a", "character-ability", new { id = "1051", ability = Skill("Melee"), level = 10 }, p => p.Characters![0].AbilityLevel(Skill("Melee")) == 10);
            await Does("a", "character-ability", new { id = "1051", ability = Skill("Passive"), level = 1 }, p => p.Characters![0].AbilityLevel(Skill("Passive")) == 1);
            foreach (int level in new[] { 0, 5, 10, 11 }) await Refuses("a", "character-ability", new { id = "1051", ability = Skill("Melee"), level });
            await Refuses("a", "character-ability", new { id = "1051", ability = "GA_Nobody", level = 2 });
            await Refuses("a", "character-ability", new { id = other, ability = Skill("Melee"), level = 2 });
            string drive = data.Equipment.Modules.Values.First(m => !m.Core && m.Cells.Count == 3).Id, core = data.Equipment.Modules.Values.First(m => m.Core).Id;
            var board = data.Equipment.Board("1051")!;
            var shape = data.Equipment.Modules[drive].Cells;
            var spot = (from r in Enumerable.Range(0, board.Cells.Length) from c in Enumerable.Range(0, board.Cells[0].Length)
                        where shape.All(x => r + x.Row < board.Cells.Length && c + x.Column < board.Cells[0].Length && board.Cells[r + x.Row][c + x.Column] >= 0) select (Row: r, Column: c)).First();
            db.Update("a", p => p with { Modules = [ModuleSystem.Create(data.Equipment, drive, 9001, 0, new Random(1)) with { CharacterId = "1051", Row = spot.Row, Column = spot.Column, Level = 10 },
                ModuleSystem.Create(data.Equipment, core, 9002, 0, new Random(1)) with { CharacterId = "1051" }] });
            var sheet = (await http.GetFromJsonAsync<JsonElement>("accounts/a")).GetProperty("characters")[0];
            var saved = db.FindPlayer("a")!;
            var expected = AttributeSystem.Total(data, "1051", data.GetCharacterStats("1051", saved.Characters![0].Level, 6)!, saved.Forks!.FirstOrDefault(f => f.CharacterId == "1051"), saved.Modules!, HomeSystem.Attributes(data, saved));
            Expect(sheet.GetProperty("stats").GetProperty("hp").GetDouble() == Math.Round(expected.Hp) && sheet.GetProperty("stats").GetProperty("atk").GetDouble() == Math.Round(expected.Atk), "sheet: totals");
            Expect(sheet.GetProperty("board").EnumerateArray().SelectMany(r => r.EnumerateArray()).Count(c => c.GetInt64() == 9001) == 3, "sheet: the module takes its three cells");
            Expect(sheet.GetProperty("modules").GetArrayLength() == 2 && sheet.GetProperty("modules")[0].GetProperty("core").GetBoolean() &&
                sheet.GetProperty("modules")[1].GetProperty("main").GetArrayLength() == 2 && sheet.GetProperty("modules")[1].GetProperty("extra").GetArrayLength() == ModuleSystem.OpenAttributes(data.Equipment.Modules[drive], 10), "sheet: modules and open attributes");
            Expect(sheet.GetProperty("effects").GetArrayLength() == 6 && sheet.GetProperty("abilities").GetProperty(Skill("Melee")).GetProperty("max").GetInt32() == 10, "sheet: awakening and abilities");
            db.Update("a", p => p with { Modules = null });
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

            // Whole builds: the board that the game recommends fits for every character, and a second time nothing is made again.
            await Does("a", "all-characters", new { }, p => p.Characters!.Count == data.PlayableCharacters.Count - 1);
            var untouched = db.FindPlayer("a")!;
            foreach (var c in untouched.Characters!)
            {
                string who = c.CharacterId;
                if (!data.Cultivation.Guides.TryGetValue(who, out var guide)) { await Refuses("a", "build", new { id = who }); continue; }
                await Does("a", "build", new { id = who }, p =>
                {
                    var now = p.Characters!.First(x => x.CharacterId == who);
                    var on = ModuleSystem.Fitted(p, who);
                    var pieces = on.Where(m => !data.Equipment.Modules[m.ItemId].Core).ToList();
                    foreach (var (key, levels) in data.Progression.Abilities.Where(a => a.Key.Character == who && a.Value.Count > 0)) // none is left out (E-79)
                    {
                        int max = ProgressionSystem.MaxAbility(levels), have = now.AbilityLevel(key.Ability);
                        if (have == max) continue;
                        bool blocked = levels.TryGetValue(have, out var next) && (now.BreakthroughLevel < next.Breakthrough || now.AwakenLevel < next.Awaken);
                        Expect(blocked, $"build {who}: {key.Ability} stays at {have}/{max}");
                        log($"build {who}: {key.Ability} {have}/{max}, needs ascension {next?.Breakthrough} and awakening {next?.Awaken}");
                    }
                    return now.Level == guide.Level && guide.Forks.Count > 0 && p.Forks!.Count(f => f.CharacterId == who) == 1 && p.Forks!.Single(f => f.CharacterId == who) is var fork &&
                        fork.ForkId.Equals(guide.Forks[0], StringComparison.OrdinalIgnoreCase) && fork.Level == guide.ForkLevel && on.Count == guide.Pieces.Count + 1 &&
                        pieces.All(m => guide.Pieces.Contains(new(m.ItemId, m.Row, m.Column)) && m.Level == Math.Min(guide.ModuleLevel, data.Equipment.Modules[m.ItemId].MaxLevel)) &&
                        guide.CoreMain.Contains(on.Single(m => data.Equipment.Modules[m.ItemId].Core).Base[0], StringComparer.OrdinalIgnoreCase);
                });
                int modules = db.FindPlayer("a")!.Modules!.Count, forks = db.FindPlayer("a")!.Forks!.Count;
                await Does("a", "build", new { id = who, parts = new[] { "modules" } }, p => p.Modules!.Count == modules && p.Forks!.Count == forks && ModuleSystem.Fitted(p, who).Count == guide.Pieces.Count + 1);
                await Refuses("a", "build", new { id = who, parts = new[] { "level", "fork" } });
            }
            var built = db.FindPlayer("a")!;
            Expect(built.Modules!.Select(m => m.Serial).Distinct().Count() == built.Modules!.Count && built.Forks!.Select(f => f.Serial).Distinct().Count() == built.Forks!.Count, "build: repeated serials");
            await Refuses("a", "build", new { id = "0000" });

            // One piece at a time, weapons and levels.
            var single = ModuleSystem.Fitted(built, "1051").First(m => !data.Equipment.Modules[m.ItemId].Core);
            var cartridge = ModuleSystem.Fitted(built, "1051").First(m => data.Equipment.Modules[m.ItemId].Core);
            PlayerModule Module(PlayerProfile p, uint serial) => p.Modules!.First(m => m.Serial == serial);
            await Does("a", "remove-module", new { serial = single.Serial }, p => Module(p, single.Serial).CharacterId is null);
            await Refuses("a", "remove-module", new { serial = single.Serial });
            await Does("a", "equip-module", new { id = "1051", serial = single.Serial }, p => Module(p, single.Serial).CharacterId == "1051" && ModuleSystem.Fitted(p, "1051").Count == ModuleSystem.Fitted(built, "1051").Count);
            await Refuses("a", "equip-module", new { id = "1051", serial = single.Serial });
            await Refuses("a", "equip-module", new { id = "1051", serial = single.Serial, row = 0, column = 0 });
            await Refuses("a", "equip-module", new { id = "1051", serial = 4_000_000_000 });
            string second51 = built.Characters!.First(c => c.CharacterId != "1051" && data.Cultivation.Guides.ContainsKey(c.CharacterId)).CharacterId;
            await Does("a", "equip-module", new { id = second51, serial = cartridge.Serial }, p => Module(p, cartridge.Serial).CharacterId == second51 && ModuleSystem.Fitted(p, second51).Count(m => data.Equipment.Modules[m.ItemId].Core) == 1);
            await Does("a", "module-level", new { serial = single.Serial, level = 5 }, p => Module(p, single.Serial).Level == 5);
            foreach (int level in new[] { -1, 5, 99 }) await Refuses("a", "module-level", new { serial = single.Serial, level });
            await Does("a", "clear-modules", new { id = "1051" }, p => ModuleSystem.Fitted(p, "1051").Count == 0);
            await Refuses("a", "clear-modules", new { id = "1051" });
            await Does("a", "modules", new { id = drive, amount = 2, level = 10 }, p => p.Modules!.Count(m => m.ItemId == drive && m.Level == 10) >= 2);
            foreach (var wrong in new object[] { new { id = "none" }, new { id = drive, amount = 21 }, new { id = drive, level = 99 } }) await Refuses("a", "modules", wrong);
            var hers = built.Forks!.First(f => f.CharacterId == second51);
            await Does("a", "equip-fork", new { id = "1051", serial = hers.Serial }, p => p.Forks!.First(f => f.Serial == hers.Serial).CharacterId == "1051" && p.Forks!.Count(f => f.CharacterId == second51) == 1);
            await Refuses("a", "equip-fork", new { id = "1051", serial = hers.Serial });
            await Does("a", "fork-level", new { serial = hers.Serial, level = 25 }, p => p.Forks!.First(f => f.Serial == hers.Serial) is { Level: 25, Breakthrough: 1 });
            foreach (int level in new[] { 0, 25, 999 }) await Refuses("a", "fork-level", new { serial = hers.Serial, level });

            // Teams.
            string[] four = [.. built.Characters!.Take(4).Select(c => c.CharacterId)];
            await Does("a", "team", new { index = 2, characters = four, name = "Prueba" }, p => p.Formations![2] is { Name: "Prueba" } f && f.Characters.SequenceEqual(four));
            await Does("a", "team-active", new { index = 2 }, p => p.ActiveFormation == 2 && p.Formation!.SequenceEqual(four));
            await Refuses("a", "team-active", new { index = 1 });
            await Refuses("a", "team", new { index = 2, characters = Array.Empty<string>() });
            await Refuses("a", "team", new { index = 0, characters = new[] { four[0], four[0] } });
            await Refuses("a", "team", new { index = 0, characters = new[] { "9999" } });
            await Refuses("a", "team", new { index = 6, characters = four });

            // Affinity: the points of the tables, and the limits of the game for real gifts.
            var bond = LikeabilitySystem.Roles(data, built).First(r => data.Likeability.Roles[r.RoleId].Levels.Count > r.Level);
            await Does("a", "bond", new { id = bond.RoleId, amount = 10 }, p => LikeabilitySystem.Roles(data, p).First(r => r.RoleId == bond.RoleId) is var r && (r.Value == bond.Value + 10 || r.Level > bond.Level));
            foreach (int amount in new[] { 0, -5, 1_000_001 }) await Refuses("a", "bond", new { id = bond.RoleId, amount });
            string present = data.Likeability.Gifts.First(g => !g.Value.Unlimited && catalog.GetProperty("giftItems").EnumerateArray().Any(i => i.GetProperty("canGive").GetBoolean() && i.GetProperty("id").GetString()!.Equals(g.Key, StringComparison.OrdinalIgnoreCase))).Key;
            db.Update("a", p => p with { Items = [.. p.Items!.Where(i => !i.ItemId.Equals(present, StringComparison.OrdinalIgnoreCase))] });
            await Refuses("a", "gift", new { id = bond.RoleId, item = present });
            await Does("a", "items", new { id = present, amount = 1 }, p => Has(p, present) == 1);
            await Does("a", "gift", new { id = bond.RoleId, item = present }, p => Has(p, present) == 0 && LikeabilitySystem.Roles(data, p).First(r => r.RoleId == bond.RoleId).Gifts == 1);

            // Materials: once given, nothing is missing, and they are exactly what the game takes for an ascension.
            db.Update("a", p => p with { Characters = [new PlayerCharacter("1051", 20) with { BreakthroughLevel = 0, SkillLevel = 1 }, .. p.Characters!.Where(c => c.CharacterId != "1051")] });
            var step = data.Progression.Breakthroughs[$"{data.Progression.Characters["1051"].BreakthroughPack}_1"].Cost;
            var needs = (await http.GetFromJsonAsync<JsonElement>("accounts/a/needs?ids=1051&level=21")).EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!, n => n.GetProperty("need").GetInt64(), StringComparer.OrdinalIgnoreCase);
            Expect(step.Count > 0 && step.All(c => needs.GetValueOrDefault(c.ItemId) >= c.Amount) && needs.Keys.Any(k => k.StartsWith("CharacterUpMaterial")), $"needs of one ascension: {string.Join(", ", needs)}");
            var all = await http.GetFromJsonAsync<JsonElement>($"accounts/a/needs?ids={string.Join(',', built.Characters!.Select(c => c.CharacterId))}&level=80&ability=10&fork=80&module=20&extras=true");
            var offeredNow = catalog.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToHashSet();
            var ungivable = all.EnumerateArray().Select(n => n.GetProperty("id").GetString()!).Where(id => !offeredNow.Contains(id)).ToList();
            Expect(all.GetArrayLength() > 10 && ungivable.Count == 0, $"materials that cannot be given: {string.Join(", ", ungivable)}");
            Expect((await http.GetFromJsonAsync<JsonElement>("accounts/a/needs?ids=1051&level=1&ability=1")).GetArrayLength() == 0, "needs when there is nothing to raise");
            Expect(!(await http.GetAsync("accounts/zz/needs?ids=1051&level=80")).IsSuccessStatusCode, "needs of an unknown account");
            var full = await http.GetFromJsonAsync<JsonElement>("accounts/a");
            Expect(full.GetProperty("teams").GetArrayLength() == 3 && full.GetProperty("activeTeam").GetInt32() == 2 && full.GetProperty("bonds").GetArrayLength() > 20 &&
                full.GetProperty("modules").GetArrayLength() == db.FindPlayer("a")!.Modules!.Count, "detail: teams, affinity and modules");
            Expect(catalog.GetProperty("guides").EnumerateArray().All(g => g.GetProperty("board").EnumerateArray().SelectMany(r => r.EnumerateArray()).Select(c => c.GetInt64()).Where(c => c > 0).Distinct().Count() == g.GetProperty("pieces").GetArrayLength()), "catalog: boards of the guides");

            // E-95: what the GM tool gives leaves the account as the same prize of the game.
            var unchanged = db.FindPlayer("a")!;
            PlayerProfile Won(string id, long n) => AccountSystem.AfterChange(data, unchanged, new Outcome(RewardSystem.Apply(data, unchanged, [new(id, n)]), id, []), new Random(1)).Player!;
            static string Kept(PlayerProfile p) => JsonSerializer.Serialize(new
            {
                items = p.Items!.OrderBy(i => i.ItemId, StringComparer.Ordinal).Select(i => (i.ItemId + ":" + i.Amount)), obtained = p.Obtained!.OrderBy(o => o.Key, StringComparer.Ordinal),
                modules = p.Modules!.Select(m => m.ItemId), forks = p.Forks!.Select(f => f.ForkId), p.NextItemSerial,
                achievements = p.Achievements?.Select(a => (a.Id + ":" + a.Progress)), p.RoleLevel, p.RoleExp,
            });
            var kinds = catalog.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!)
                .Where(id => data.Progression.Items[id] is { AutoUseDropId: null } info && info.Uses?.Any(u => u.Kind == ItemUseKind.Pack) != true && !unchanged.Items!.Any(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)))
                .GroupBy(id => (data.Progression.Items[id].Type, data.Progression.Items[id].AutoUse)).Select(g => ("items", g.First()))
                .Append(("forks", data.Progression.Forks.Keys.First())).Append(("modules", drive)).ToList();
            foreach (var (operation, id) in kinds)
            {
                db.Update("a", _ => unchanged);
                await Does("a", operation, new { id, amount = 1 }, p => Kept(p) == Kept(Won(id, 1)));
            }
            Expect(kinds.Count > 10, $"only {kinds.Count} kinds of item compared");
            // Missions that ask to buy something take what is given as bought.
            var garage = catalog.GetProperty("vehicles").EnumerateArray().Select(v => (Id: v.GetProperty("id").GetString()!, Vehicle: v.GetProperty("vehicleId").GetString()!)).ToList();
            int asked = 0;
            foreach (var (mission, buy) in data.World.Quests.Values.SelectMany(q => q.Objectives.Where(o => o.Type is "VEHICLE_BUY" or "SHOP_BUY").Select(o => (q, o))))
            {
                string? gift = buy.Type == "VEHICLE_BUY"
                    ? garage.FirstOrDefault(v => buy.Accepts([v.Vehicle, data.Tycoon.VehicleKinds.GetValueOrDefault(v.Vehicle) ?? ""])).Id
                    : buy.Targets.FirstOrDefault(offeredNow.Contains);
                if (gift is null) { Console.WriteLine($"gm: {mission.Id} {buy.Type} [{string.Join(",", buy.Targets)}]: nothing that the tool gives"); continue; }
                asked++;
                db.Update("a", _ => unchanged with { Quests = [new PlayerQuest(mission.Id, new Dictionary<string, int>())], Items = [.. unchanged.Items!.Where(i => !i.ItemId.Equals(gift, StringComparison.OrdinalIgnoreCase))] });
                await Does("a", buy.Type == "VEHICLE_BUY" ? "vehicles" : "items", new { id = gift, amount = buy.Amount }, p => QuestSystem.IsDone(p, mission.Id) || p.Quests!.Any(q => q.QuestId == mission.Id && q.Progress.GetValueOrDefault(buy.Id) > 0));
            }
            Expect(asked > 0, "no mission asks for a purchase");
            db.Update("a", _ => unchanged);

            // Automatic items: packs are opened, the ones Mint cannot use are neither listed nor accepted.
            var offered = catalog.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToList();
            Expect(offered.All(id => data.Progression.Items[id] is { AutoUse: false } or { AutoUseDropId: not null } or { Unlock: not null } or { Uses.Count: > 0 } || id.Equals(RewardSystem.RoleExpItem, StringComparison.OrdinalIgnoreCase)), "catalog offers items that would be lost");
            foreach (string pack in offered.Where(id => data.Progression.Items[id].AutoUseDropId is not null).Take(5))
                await Does("a", "items", new { id = pack, amount = 1 }, p => Has(p, pack) == 0);
            await Refuses("a", "items", new { id = data.Progression.Items.First(i => i.Value is { AutoUse: true, AutoUseDropId: null, AppearanceId: null, Unlock: null } && i.Value.Uses is not { Count: > 0 } && !i.Key.Equals(RewardSystem.RoleExpItem, StringComparison.OrdinalIgnoreCase)).Key, amount = 1 });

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
            // Builds, modules, teams and affinity while playing.
            string player2 = db.FindPlayer("b")!.Characters!.First(c => c.CharacterId != "1051" && data.Cultivation.Guides.ContainsKey(c.CharacterId)).CharacterId;
            await Does("b", "build", new { id = player2 }, p => ModuleSystem.Fitted(p, player2).Count == data.Cultivation.Guides[player2].Pieces.Count + 1, live: true);
            Expect(await Drain() > 3, "live build not sent");
            uint live2 = ModuleSystem.Fitted(db.FindPlayer("b")!, player2)[0].Serial;
            await Does("b", "remove-module", new { serial = live2 }, p => p.Modules!.First(m => m.Serial == live2).CharacterId is null, live: true);
            Expect(await Drain() > 0, "live module not sent");
            // The story lends characters here: the team is not touched.
            await Refuses("b", "team", new { index = 1, characters = new[] { player2, "1051" } });
            string friend = LikeabilitySystem.Roles(data, db.FindPlayer("b")!)[0].RoleId;
            await Does("b", "bond", new { id = friend, amount = 5 }, p => p.Likeability?.Roles?.Any(r => r.RoleId == friend) == true, live: true);
            Expect(await Drain() > 0, "live affinity not sent");
            await Does("a", "items", new { id = "Gold", amount = 1 }, p => Has(p, "Gold") >= 3001);

            // The client reconnects: gifts go to the new connection, not to the one it left behind.
            using (var second = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                second.Client.ReceiveBufferSize = 4 << 20;
                db.Update("b", p => p with { Quests = null }); // out of the part of the story that lends characters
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
                async Task<int> Sent() { await Task.Delay(150); int n = 0; for (; second.Available > 0; n++) await second.ReceiveAsync(); return n; }
                await Sent();
                await Does("b", "team", new { index = 1, characters = new[] { player2, "1051" }, name = "Dos" }, p => p.Formations![1].Characters.Count == 2 && p.ActiveFormation == 0, live: true);
                Expect(await Sent() > 0, "live team not sent");
                await Does("b", "team-active", new { index = 1 }, p => p.ActiveFormation == 1 && p.Formation!.SequenceEqual(new[] { player2, "1051" }), live: true);
                Expect(await Sent() > 0, "live active team not sent");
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
