using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Gate;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>Offline check of new accounts, rewards, account level, attributes and the upgrade of old saves.</summary>
internal static class ProgressCheck
{
    public static bool Run(GameDataManager data, Action<string> log)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }

        // Attributes seen on official characters (capture 28/11) and in the client's own panel (F-153).
        Expect(data.GetCharacterStats("1019", 30, 1) is { Hp: 4120, Atk: >= 221 and < 223 }, "Mint level 30 attributes");
        Expect(data.GetCharacterStats("1039", 60, 6)?.Hp == 14833, $"Fadia level 60 HP {data.GetCharacterStats("1039", 60, 6)?.Hp}");
        foreach (var c in data.PlayableCharacters)
            if (data.GetCharacterStats(c.CharacterId, 1, 0) is { } stats)
                Expect(stats is { Hp: > 0, Atk: > 0, Def: > 0 }, $"{c.CharacterId} has no attributes");
        foreach (string id in new[] { "1036", "1042", "1044", "1057", "1072", "1074", "1078", "1090" })
            Expect(data.PlayableCharacters.Any(c => c.CharacterId == id), $"{id} missing from the character catalog");
        Expect(!data.PlayableCharacters.Any(c => c.CharacterId == "1091"), "incomplete character 1091 in the catalog");
        Expect(data.PlayableCharacters.Count == 29, $"playable characters {data.PlayableCharacters.Count}");
        var giveable = data.PlayableCharacters.Where(c => !data.Protagonists.Contains(c.CharacterId)).ToList();
        var names = giveable.Select(c => data.Progression.Names.GetValueOrDefault(c.CharacterId, c.CharacterId)).ToList();
        Expect(giveable.Count == 27, $"giveable characters {giveable.Count}");
        Expect(names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Count, "duplicate character names in the catalog");

        string path = Path.Combine(Path.GetTempPath(), $"mint-progress-{Guid.NewGuid():N}.db");
        string legacy = Path.ChangeExtension(path, ".json");
        PlayerDatabase Open(StarterKit? kit) => new("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, initialTeleportPoint: "WertheimerTower_001", starter: kit);
        try
        {
            var options = new WorldReplicationOptions { GameData = data, Database = Open(RewardSystem.DefaultStarter) };
            options.SetPlayerUid("new");
            var player = options.GetPlayerProfile()!;
            // A chase counts to 1000, dozens of steps a second: they are saved together, and the last one at once (E-102).
            int? Saved() => Open(RewardSystem.DefaultStarter).FindPlayer("new")?.Quests?.FirstOrDefault(q => q.QuestId == "q110328")?.Progress.GetValueOrDefault("1");
            options.Database!.Update("new", p => p with { Quests = [new PlayerQuest("q110328", new Dictionary<string, int>())] });
            bool step = false;
            for (int i = 0; i < 20; i++)
                options.Database.Update("new", p =>
                {
                    var o = QuestSystem.Report(data, p, data.World.Quests["q110328"].Objectives[0].Type, 1, Random.Shared, "q110328")!;
                    step = o.Step;
                    return o.Player!;
                }, () => step);
            Expect(step && Saved() == 0, $"steps of a chase are not saved together ({Saved()})");
            options.Database.SaveUnsaved();
            Expect(Saved() == 20, $"steps of a chase lost: {Saved()} of 20");
            options.Database.Update("new", p => p with { Quests = player.Quests });

            string leader = RewardSystem.DefaultStarter.CharacterId;
            Expect(player is { Sandbox: false, RoleLevel: 1, RoleExp: 0, Items: null or { Count: 0 }, Teleports.Count: 1 }, "new account state");
            Expect(options.GetOwnedCharacters() is [{ } only] && only.CharacterId == leader, "new account roster");
            Expect(options.CreateBenchFormationActors(0).Count == 0, "one-character party");
            // 1250 of the character and 10 % of the weapon, the same that official 1046 has with it (F-245).
            Expect(options.GetCharacterProgress(leader) is { Level: 1, Breakthrough: 0, ForkSerial: 1, SkillLevel: 1, HpMax: > 1374.9f and < 1375.1f }, $"starter progress: health {options.GetCharacterProgress(leader).HpMax}");
            var open = options.GetUnlockedFunctions();
            Expect(open.Contains("Inventory") && open.Contains("ditu") && !open.Contains("Mail") && !open.Contains("Race"), "menus at level 1");
            Expect(PlayerRecords.UnlockedFog(player, data) is ["WertheimerTower_001"], "map fog");
            PlayerRecords.BuildMain(player, unlockedFogBlocks: PlayerRecords.UnlockedFog(player, data));

            // Rewards: every plain group must resolve; the known exceptions stay refused.
            var random = new Random(1);
            var level1 = RewardSystem.Resolve(data, "drop_hunterlevelreward_lv1", 1, 0, random);
            Expect(level1 is { Count: 3 } && level1.Any(r => r is { ItemId: "Gold", Amount: 10000 }), "level 1 reward");
            Expect(RewardSystem.Resolve(data, "drop_Monopoly_normal", 1, 0, random) is null, "weighted group refused");
            int resolved = data.DropGroups.Keys.Count(id => RewardSystem.Resolve(data, id, 30, 3, random) is not null);
            Expect(resolved > data.DropGroups.Count * 9 / 10, "drop tables");

            options.Database.Update("new", p => RewardSystem.Apply(data, p, [.. level1 ?? [], new("gold", 5), new("fork_PaperPlane", 1), new("1019", 1), new("HunterLvExp", 350)]));
            options.Database = Open(RewardSystem.DefaultStarter); // reopen the file
            player = options.GetPlayerProfile()!;
            Expect(player is { RoleLevel: 3, RoleExp: 50 }, $"account level {player.RoleLevel}/{player.RoleExp}"); // 100 + 200 + 50
            Expect(player.Items!.Single(i => i.ItemId == "Gold").Amount == 10005, "stacks merge ignoring case");

            // E-20: the account enters with the character it was playing, and the team keeps its order.
            options.Database.Update("new", p => p with { Formation = [leader, "1019"], Formations = null, ActiveCharacterId = "1019" });
            Expect(options.GetOwnedCharacters()[0].CharacterId == "1019", "enters with the character in use");
            Expect(options.GetPlayerProfile()!.Formation!.SequenceEqual([leader, "1019"]), "order of the team");
            options.Database.Update("new", p => p with { ActiveCharacterId = "1003" });
            Expect(options.GetOwnedCharacters()[0].CharacterId == leader, "a character out of the team cannot enter");
            options.Database.Update("new", p => p with { Formation = player.Formation, Formations = player.Formations, ActiveCharacterId = player.ActiveCharacterId });
            player = options.GetPlayerProfile()!;
            // E-22: a table left over from an older game is empty and turns off what depends on it.
            Expect(data.Progression.DiceSkins.Count > 1 && data.World.Mails.Count > 1 && data.Progression.VehicleParts.Count > 1000 && data.Lottery.Modules.Count > 10, "outdated or empty tables");
            Expect(player.Forks!.Count == 2 && player.Forks.Select(f => f.Serial).Concat(player.Items!.Select(i => i.Serial)).Distinct().Count() == 5, "item serials");
            Expect(options.GetOwnedCharacters().Count == 2 && options.GetFormations().Formations[0].Characters.Count == 1, "gained character stays out of the party");
            Expect(options.GetUnlockedFunctions().Contains("Mail"), "menu unlocked by level");
            Expect(RewardSystem.Spend(player, [new("Gold", 5), new("Gold", 10001)]) is null, "overspending");
            Expect(RewardSystem.Spend(player, [new("gold", 10005)])?.Items!.Any(i => i.ItemId == "Gold") == false, "spending all");
            Expect(RewardSystem.AddRoleExp(data, player, 100_000_000) is { RoleLevel: 60, RoleExp: 0 }, "level cap");
            Expect(ItemPayloadCheck.StacksDecode(player.Items!, log), "stack payload");
            File.Delete(path);

            // Saves from before v3 keep everything they had.
            File.WriteAllText(legacy, """
                {"SchemaVersion":2,"NextEntityId":100000000001,"Players":{"old":{"EntityId":100000000000,"ObjId":1,"Transform":"0,0,0|0,0,0|1,1,1",
                "Blueprint":"/Game/X.X_C","RoleLevel":60,"Characters":[{"CharacterId":"1075","Level":60},{"CharacterId":"1019","Level":50}],"Formation":["1019"]}}}
                """);
            options.Database = Open(RewardSystem.DefaultStarter);
            options.SetPlayerUid("old");
            var old = options.GetPlayerProfile()!;
            Expect(old is { Sandbox: true, RoleLevel: 60, Characters.Count: 2, Forks.Count: 2 } && old.Characters![1].Level == 50 && old.Formation is ["1019"], "old save");
            Expect(File.Exists(legacy + ".v2.bak"), "old save backup");
            Expect(RpcNames.Describe(4, 589).Contains("ServerCharacterChangeFormation"), "RPC names");
            Expect(options.GetUnlockedFunctions().Count == data.FunctionUnlockIds.Count, "old save menus");
        }
        finally { File.Delete(path); File.Delete(legacy); File.Delete(legacy + ".v2.bak"); File.Delete(legacy + ".v1.bak"); }

        foreach (string failure in failures) log($"  {failure}");
        log($"{(failures.Count == 0 ? "PASS" : "FAIL")} new account, rewards, account level, attributes and old saves");
        return failures.Count == 0;
    }

    /// <summary>Opens a COPY of a save, seeds every player in it and reports what each one has.</summary>
    public static void Migrate(GameDataManager data, string source, Action<string> log)
    {
        string folder = Directory.CreateTempSubdirectory("mint-migrate-").FullName;
        string path = Path.Combine(folder, "players.db");
        string legacy = Path.ChangeExtension(path, ".json");
        File.Copy(source, legacy);
        try
        {
            var options = new WorldReplicationOptions { GameData = data, Database = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path) };
            using var before = System.Text.Json.JsonDocument.Parse(File.ReadAllText(source));
            int sourcePlayers = before.RootElement.GetProperty("Players").EnumerateObject().Count();
            foreach (var p in before.RootElement.GetProperty("Players").EnumerateObject())
            {
                options.SetPlayerUid(p.Name);
                var now = options.GetPlayerProfile()!;
                int Count(string name) => p.Value.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Array ? v.GetArrayLength() : 0;
                bool same = now.EntityId == p.Value.GetProperty("EntityId").GetUInt64() && now.Teleports?.Count == Count("Teleports") &&
                    now.Characters!.Count >= Count("Characters") && (Count("Formation") == 0 || now.Formation!.Count == Count("Formation"));
                log($"{(same ? "PASS" : "FAIL")} player: sandbox={now.Sandbox} level={now.RoleLevel} characters={now.Characters!.Count} forks={now.Forks!.Count} teleports={now.Teleports!.Count} team=[{string.Join(",", now.Formation!)}]");
            }
            bool sqlite = File.Exists(path) && File.ReadAllBytes(path).Take(16).SequenceEqual("SQLite format 3\0"u8.ToArray());
            log($"{(sqlite ? "PASS" : "FAIL")} SQLite database written ({new FileInfo(path).Length} bytes)");
            var reopened = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path);
            log($"{(reopened.ListPlayers().Count == sourcePlayers ? "PASS" : "FAIL")} SQLite reopen: {reopened.ListPlayers().Count} of {sourcePlayers} players");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }
}
