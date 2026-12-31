using System.Text.Json;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Plays the prologue without the game, objective by objective, and compares it with the official account of 27/12.</summary>
internal static class StoryCheck
{
    sealed record Official(List<string> Quests, List<string[]> Layers, List<string[]> Unlocks);

    sealed record OfficialTransfer(string Level, string Transform, int Type, string Id, float Time, string Bits);

    /// <summary>Orders to move the player: destination from the tables, message bit by bit as the official one.</summary>
    public static bool RunTransfers(GameDataManager data, Action<string> log, string? path)
    {
        bool ok = true;
        void Expect(bool good, string what) { if (!good) { ok = false; log($"  FAIL {what}"); } }
        var place = TutorialSystem.Handle(data, new PlayerProfile(1, 1, "", ""), 3, TutorialSystem.RequestTransferFn, Args(w => { w.Name("q110001_1"); w.Raw.WriteBit(true); w.Raw.WriteBits(4, 3); }));
        Expect(place?.Messages is [TransferOrder { Id: "q110001_1", LoadingType: 4 }], "request with a loading type");
        Expect(TutorialSystem.Transfer(data, "DLC_FilmOrbit_Entrance", 0)?.Point.Level == "DLC_FilmOrbit_map_WP", "door to another map");
        Expect(TutorialSystem.Transfer(data, "Clone_Houdini_Test_Exit", 0) is null, "a map that is not in the game files is refused");
        // Leaving a map: only from another map, only to a different one, with its loading screen.
        Outcome? Exit(string? map, string id) => TutorialSystem.Handle(data, new PlayerProfile(1, 1, "", "", Map: map), 4, TutorialSystem.ExitLevelFn, Args(w => { w.Name(id); w.Default(); }));
        Expect(Exit("DLC_FilmOrbit_map_WP", "DLC_FilmOrbit_Exit")?.Messages is [StateRpc { Function: 186 } screen, TransferOrder { Silent: true, Point.Level: QuestSystem.BigWorld }] &&
            Read(screen).Text() == "DLC_filmorbit_map_Exit", "leaving the studio");
        Expect(Exit(null, "DLC_FilmOrbit_Exit")?.Player is null && Exit("DLC_FilmOrbit_map_WP", "FilmWorld_1_exit")?.Player is null, "leaving from the city, or to the same map");
        if (path is null) return ok;
        var official = JsonSerializer.Deserialize<List<OfficialTransfer>>(File.ReadAllText(path))!;
        foreach (var o in official)
        {
            var w = new BitWriter();
            // The travels from the map take their place and camera from the table of teleports.
            var travel = data.TeleportPoints.GetValueOrDefault(o.Id)?.Arrival;
            TutorialSystem.WriteOrder(w, new TransferOrder(o.Id, o.Type, new TransferPoint(o.Level, o.Transform, travel?.Camera)), o.Time);
            var r = new BitReader(w.ToRawBytes());
            var bits = new System.Text.StringBuilder();
            for (int i = 0; i < w.Position; i++) bits.Append(r.ReadBit() ? '1' : '0');
            Expect(bits.ToString() == o.Bits, $"{o.Id}: message differs from the official one");
            var mine = travel ?? data.World.Transfers.GetValueOrDefault(o.Id);
            if (travel is not null)
            {
                Outcome? Go(params PlayerTeleport[] have) => TutorialSystem.Handle(data, new PlayerProfile(1, 1, "", "", Teleports: [.. have]), 4, TutorialSystem.MapTravelFn, Args(a => a.Text(o.Id).Bool(false)));
                Expect(Go(new PlayerTeleport(o.Id))?.Messages is [TransferOrder asked] && asked.LoadingType == o.Type && asked.Point == travel, $"{o.Id}: travel asked from the map");
                Expect(Go()?.Messages is null or [], $"{o.Id}: travel without having it");
            }
            double[] Numbers(string t) => t.Split('|', ',').Select(n => double.Parse(n, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            Expect(mine is not null && mine.Level == o.Level && Numbers(mine.Transform).Zip(Numbers(o.Transform)).All(p => Math.Abs(p.First - p.Second) < 0.02), $"{o.Id}: {mine} instead of {o.Transform}");
        }
        var lost = data.TeleportPoints.Values.Where(t => t.BelongsLevel == QuestSystem.BigWorld && (t.Arrival is not { } a || a.Transform.StartsWith("0.000000,0.000000", StringComparison.Ordinal))).Select(t => t.Id).ToList();
        Expect(lost.Count == 0, $"points of the city without a place to arrive: {string.Join(",", lost)}");

        // The ring of a chase (q110328): its count starts again from zero when the target appears again, and the official server follows it.
        var chasing = new PlayerProfile(1, 1, "", "", Quests: [new PlayerQuest("q110328", new Dictionary<string, int> { ["1"] = 891 }, 0)]);
        Outcome? Ring(PlayerProfile p, int value) => Call(data, p, QuestSystem.UpdateProgressFn, w => w.Name("q110328").Name("1").Int32(value).Bool(false), new Random(1));
        var again = Ring(chasing, 1);
        Expect(again?.Player?.Quests?[0].Progress["1"] == 1 && again.Messages.Count == 1, "chase that starts again");
        Expect(Ring(chasing, 891)?.Player is null, "chase without a change");
        Expect(Ring(chasing, 1000)?.Player is { } reached && reached.CompletedQuests?.Contains("q110328") == true, "chase completed");
        string[] atEnd = ["q110025", "q110027", "q110050"];
        foreach (string id in atEnd) Expect(data.World.Quests[id].Objectives.Any(q => official.Any(o => o.Id == q.TeleportId && o.Type == 0)), $"{id} moves the player when it ends");
        log($"transfers {(ok ? "PASS" : "FAIL")}: {official.Count} official orders compared bit by bit, {data.World.Transfers.Count} places");
        return ok;
    }

    static RpcReader Args(Action<RpcWriter> write)
    {
        var w = new BitWriter();
        write(new RpcWriter(w));
        return new RpcReader(new BitReader(w.ToRawBytes()), w.Position);
    }

    public static bool Run(GameDataManager data, Action<string> log, string? officialPath)
    {
        string path = Path.Combine(Path.GetTempPath(), $"mint-story-{Guid.NewGuid():N}.json");
        bool ok = true;
        void Expect(bool good, string what) { if (!good) { ok = false; log($"  FAIL {what}"); } }
        try
        {
            var db = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, skipTutorialForNewPlayers: false, starter: RewardSystem.DefaultStarter);
            var options = new WorldReplicationOptions { GameData = data, Database = db };
            options.SetPlayerUid("story");
            options.GetPlayerProfile();
            var player = db.Update("story", p => QuestSystem.BeginStory(data, p));
            Expect(player.Quests is [{ QuestId: QuestSystem.FirstQuest }] && player.TrackedQuest == QuestSystem.FirstQuest, "first quest");
            Expect(options.GetOwnedCharacters()[0].CharacterId == "1004" && options.CreateBenchFormationActors(0).Count == 0, "the lent character plays alone");
            Expect(options.GetCharacterProgress("1004") is { Level: 50, Breakthrough: 4 }, "level of the lent character");
            Expect(QuestSystem.Location(data, player)?.StartsWith("-165640", StringComparison.Ordinal) == true, $"start: {QuestSystem.Location(data, player)}");
            Expect(options.GetSubmittedQuests().Count == 0, "nothing handed in");
            var first = options.GetUnlockedFunctions().ToList();

            var random = new Random(1);
            List<string> started = [QuestSystem.FirstQuest];
            var layers = new List<string[]>();
            var trials = new List<string>();
            var unlocks = first.Select(f => new[] { "", f }).ToList();
            string? stop = null;
            for (int step = 0; step < 2000; step++)
            {
                var active = player.Quests!.Select(q => data.World.Quests[q.QuestId]).FirstOrDefault(q => q.Main);
                if (active is null) { stop = "no main quest left"; break; }
                if (active.Id == "q110088") { stop = "q110088"; break; }
                // The studio door and its exit, and the arrival that the server decides.
                if (active.Id is "q110071" or "q1100841")
                {
                    bool entering = active.Id == "q110071";
                    Expect(QuestSystem.Arrive(data, player, random) is null, $"{active.Id} waits for the change of map");
                    var door = entering ? TutorialSystem.Transfer(data, "DLC_FilmOrbit_Entrance", 0)!
                        : TutorialSystem.Handle(data, player, 4, TutorialSystem.ExitLevelFn, Args(w => { w.Name("DLC_FilmOrbit_Exit"); w.Default(); }))!.Messages.OfType<TransferOrder>().Single();
                    db.SaveMap("story", door.Point.Level == QuestSystem.BigWorld ? null : door.Point.Level, door.Point.Transform);
                    db = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, starter: RewardSystem.DefaultStarter);
                    options.Database = db;
                    player = options.GetPlayerProfile()!;
                    Expect(options.EntryMap == (entering ? "DLC_FilmOrbit_map_WP" : QuestSystem.BigWorld) && options.CreateInitialActors().All(a => a.LevelPath == options.EntryLevel.Package), $"map after {active.Id}: {options.EntryMap}");
                    Expect(QuestSystem.Entry(data, player, "0,0,0|0,0,0|1,1,1") == door.Point.Transform, $"place after {active.Id}");
                    Expect(entering != QuestSystem.Layers(data, player).Any(), $"layers after {active.Id}");
                }
                // What a client that enters now is told about the quests in progress (F-217).
                if (QuestSnapshot.Login(data, player) is not { Function: QuestSnapshot.Fn } snapshot) Expect(false, $"no quests told at {active.Id}");
                else
                {
                    var said = Read(snapshot).Raw;
                    said.ReadBit();
                    byte[] packet = said.ReadBytes(said.ReadUInt16()), raw = new byte[BitConverter.ToInt32(packet, 2)];
                    K4os.Compression.LZ4.LZ4Codec.Decode(packet.AsSpan(11, packet.Length - 15), raw);
                    var told = QuestSnapshot.Read(raw);
                    Expect(told.Quests.Select(q => q.QuestId).SequenceEqual(player.Quests!.Select(q => q.QuestId), StringComparer.OrdinalIgnoreCase) &&
                        told.Quests.First(q => q.QuestId == active.Id).Objectives.Any(o => !o.Completed) &&
                        told.Tracked.Equals(player.TrackedQuest ?? "None", StringComparison.OrdinalIgnoreCase), $"quests told at {active.Id}: {told}");
                }
                var trial = QuestSystem.Trial(data, player)?.TrialId ?? "own team";
                if (trials.LastOrDefault() != trial) trials.Add(trial);
                if (active.Id == "q110001_0")
                    // Entering again here: the map places the character of this quest only if q100007 is finished (F-173).
                    Expect(options.GetSubmittedQuests() is var done && done.Contains("q100007") && !done.Contains("q110001_0") &&
                        done.Count == player.CompletedQuests!.Count, "finished quests when entering again at q110001_0");
                var saved = player.Quests!.First(q => q.QuestId == active.Id);
                var objective = active.Objectives.FirstOrDefault(o => !o.Optional && saved.Progress.GetValueOrDefault(o.Id) < o.Amount) ?? active.Objectives.First(o => saved.Progress.GetValueOrDefault(o.Id) < o.Amount);
                Outcome? outcome = null;
                player = db.Update("story", p =>
                {
                    outcome = objective.Type switch
                    {
                        "ARRIVE" when active.Id is "q110071" or "q1100841" => QuestSystem.Arrive(data, p, random),
                        "KILL" => QuestSystem.Report(data, p, "KILL", 1, random),
                        "CONVOY" => QuestSystem.Report(data, p, "CONVOY", objective.Amount, random, active.Id),
                        "ROLE_LEVEL" => QuestSystem.Report(data, p, "ROLE_LEVEL", p.RoleLevel, random, add: false),
                        "SLEEP" => Call(data, p, QuestSystem.SaveTimeFn, _ => { }, random),
                        _ => Call(data, p, QuestSystem.UpdateProgressFn, w => w.Name(active.Id).Name(objective.Id).Int32(objective.Amount).Bool(true), random),
                    };
                    if (outcome is not null) outcome = AccountSystem.AfterChange(data, p, outcome, random);
                    return outcome?.Player ?? p;
                });
                if (outcome?.Player is null) { stop = $"{active.Id}/{objective.Id} {objective.Type}: {outcome?.Description ?? "no answer"}"; ok = false; break; }
                foreach (var message in outcome.Messages.OfType<StateRpc>())
                {
                    if (message.Function == 204) started.Add(Read(message).Name());
                    if (message.Function == 309) unlocks.Add([active.Id, Read(message).Name()]);
                    if (message.Function == 271) { var (name, action) = Layer(message); layers.Add([active.Id, $"{action}", name]); }
                }
            }
            var boss = data.World.Trials["Trial01_Boss06"];
            Expect(boss.Party(["1051", "1019", "1033"]).SequenceEqual(["1051", "1003", "1010", "1033"]), "team lent for MANISH");
            // Health of the four in the official fight (N2): 2650, 2883, 2798 and 2502.
            Expect(boss.Characters.Select(c => MathF.Round(data.GetCharacterStats(c.CharacterId, c.Level, c.Breakthrough)!.Hp)).SequenceEqual([2650f, 2883f, 2798f, 2502f]),
                $"health of the lent team: {string.Join(",", boss.Characters.Select(c => data.GetCharacterStats(c.CharacterId, c.Level, c.Breakthrough)?.Hp))}");
            Expect(QuestSystem.Trial(data, player with { Sex = 1, Quests = [new PlayerQuest("q110083", [], 0)] })?.Characters[0].CharacterId == data.Protagonists[1], "male protagonist in the lent team");
            var end = new BitWriter(); QuestSystem.TrialEnded().Args(new RpcWriter(end));
            Expect(end.Position == 6 && end.ToRawBytes()[0] == 0x0C && CombatSystem.LentFactor(15) is > 1.3f and < 1.4f && CombatSystem.LentFactor(50) is > 8.5f and < 9.5f, "end of the loan and damage");
            log($"story: {started.Count} quests started, stopped at {stop}; lent characters: {string.Join(" > ", trials)}");
            log($"  account level {player.RoleLevel}, {player.Items?.Count ?? 0} kinds of item, characters {string.Join(",", player.Characters!.Select(c => c.CharacterId))}");
            Expect(stop == "q110088", $"back in the city, at q110088 (stopped at {stop})");
            var handedIn = options.GetSubmittedQuests();
            log($"  finished quests told on login: {handedIn.Count} of {player.CompletedQuests!.Count}");
            Expect(handedIn.Contains(player.CompletedQuests![^1]) && handedIn.Contains(player.CompletedQuests![^20]) &&
                handedIn.Sum(q => 64 + 8 * (q.Length + 1)) <= WorldReplicationOptions.MaxSubmittedQuestBits, "latest finished quests, within one bunch");
            Expect(trials.SequenceEqual(["Trial00_Lacrimosa", "Trial00_Skia", "Trial00_Fadia", "own team", "Trial01_Boss06", "own team"]), "lent characters in order");
            Expect(player.Characters!.Select(c => c.CharacterId).SequenceEqual(["1051", "1019", "1033"]) && player.Formation!.SequenceEqual(["1051", "1019", "1033"]), "story characters in the team");
            db = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, starter: RewardSystem.DefaultStarter);
            Expect(db.Update("story", p => p).CompletedQuests!.Count == player.CompletedQuests!.Count, "progress after reopening the file");

            if (officialPath is null) return ok;
            var official = JsonSerializer.Deserialize<Official>(File.ReadAllText(officialPath))!;
            var ids = StringComparer.OrdinalIgnoreCase;
            var extra = started.Except(official.Quests, ids).ToList();
            var missing = official.Quests.Except(started, ids).ToList();
            log($"  official started {official.Quests.Count}; only official: {string.Join(",", missing)}; only Mint: {string.Join(",", extra)}");
            string Key(string[] l) => $"{l[0]} {l[1]} {l[2]}".ToLowerInvariant();
            var a = layers.Select(Key).ToHashSet(); var b = official.Layers.Select(Key).ToHashSet();
            log($"  layers equal {a.Intersect(b).Count()}; only official: {string.Join(" | ", b.Except(a).Order())}; only Mint: {string.Join(" | ", a.Except(b).Order())}");
            log($"  menus at the start, official: {string.Join(",", official.Unlocks.Where(u => u[0] == "").Select(u => u[1]).Order())}; Mint: {string.Join(",", first.Order())}");
            foreach (var u in official.Unlocks.Where(u => u[0] != ""))
                log($"    {u[1]}: official after {u[0]}, Mint {(unlocks.FirstOrDefault(x => ids.Equals(x[1], u[1])) is { } m ? m[0] == "" ? "at the start" : "after " + m[0] : "not yet")}");
            log($"  only Mint: {string.Join(", ", unlocks.Where(u => u[0] != "" && official.Unlocks.All(o => !ids.Equals(o[1], u[1]))).Select(u => $"{u[1]} ({u[0]})"))}");
            Expect(missing.All(m => !data.World.Quests.TryGetValue(m, out var q) || !q.Main), "main quests of the official account");
            return ok;
        }
        finally { File.Delete(path); }
    }

    static Outcome? Call(GameDataManager data, PlayerProfile player, int function, Action<RpcWriter> args, Random random)
    {
        var w = new BitWriter();
        args(new RpcWriter(w));
        return QuestSystem.Handle(data, player, 4, function, new RpcReader(new BitReader(w.ToRawBytes()), w.Position), random);
    }

    static RpcReader Read(StateRpc message)
    {
        var w = new BitWriter();
        message.Args(new RpcWriter(w));
        return new RpcReader(new BitReader(w.ToRawBytes()), w.Position);
    }

    static (string Name, int Action) Layer(StateRpc message)
    {
        var w = new BitWriter();
        message.Args(new RpcWriter(w));
        var r = new BitReader(w.ToRawBytes());
        r.ReadBits(1 + 16 + 8 + 32);
        int length = r.ReadInt32();
        string name = System.Text.Encoding.UTF8.GetString(r.ReadBytes(length), 0, length - 1);
        r.ReadInt32();
        return (name, r.ReadInt32());
    }
}
