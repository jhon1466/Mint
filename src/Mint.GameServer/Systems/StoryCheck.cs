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
        // A step with its own place (E-104): the lift of the hotel does not go down after q110390, the order has to do it.
        PlayerProfile At(string map, string quest) => new(1, 1, "", "", Map: map, Quests: [new PlayerQuest(quest, [], 0)]);
        TransferOrder[] Orders(Outcome? o) => [.. o?.Messages.OfType<TransferOrder>() ?? []];
        Outcome? End(PlayerProfile p, string quest) => Call(data, p, QuestSystem.UpdateProgressFn, w => w.Name(quest).Name("1").Int32(1).Bool(false), new Random(1));
        var sent = End(At("DLC_Hotel", "q110390"), "q110390");
        Expect(Orders(sent) is [{ Id: "None", LoadingType: 1, Point: { Level: "DLC_Hotel", Camera: { Yaw: 56 } } hall }] && hall.Transform.StartsWith("1322.808", StringComparison.Ordinal), "q110390 leads to the auction hall");
        int places = 0;
        foreach (var quest in data.World.Quests.Values.Where(q => !q.NeedSubmit && !q.AnyObjective && q.Objectives is [{ Arrival: not null }]))
        {
            var step = quest.Objectives[0];
            string map = step.Arrival!.Value.Point.Level is { Length: > 0 } named && (named == QuestSystem.BigWorld || data.World.Levels.ContainsKey(named)) ? named : "DLC_Hotel";
            var done = QuestSystem.Progress(data, At(map, quest.Id), quest.Id, step.Id, step.Amount, false, new Random(1));
            Expect(Orders(done).Count(o => o.Id == "None" && o.Point.Level == map) == 1, $"{quest.Id} leaves the player in its place");
            places++;
        }
        Expect(places > 200, $"only {places} quests with a place of their own");
        Expect(Orders(QuestSystem.Progress(data, At("DLC_Hotel", "q112011"), "q112011", "1", 1, false, new Random(1))).Length == 0, "a place in another map is not used");
        var lost1F = At("DLC_Hotel", "q110391") with { CompletedQuests = ["q110390"], Transform = "-91.280000,2250.930000,119.670000|0.000000,0.000000,0.000000|1.000000,1.000000,1.000000" };
        Expect(QuestSystem.Astray(data, lost1F) is { Point.Level: "DLC_Hotel" } && QuestSystem.Astray(data, lost1F with { Transform = sent!.Messages.OfType<TransferOrder>().First().Point.Transform }) is null &&
            QuestSystem.Astray(data, lost1F with { Map = null }) is null, "back to the hall on login, only from far away");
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
            Expect(end.Position == 6 && end.ToRawBytes()[0] == 0x0C, "end of the loan");
            log($"story: {started.Count} quests started, stopped at {stop}; lent characters: {string.Join(" > ", trials)}");
            log($"  account level {player.RoleLevel}, {player.Items?.Count ?? 0} kinds of item, characters {string.Join(",", player.Characters!.Select(c => c.CharacterId))}");
            Expect(stop == "q110088", $"back in the city, at q110088 (stopped at {stop})");
            var handedIn = options.GetSubmittedQuests();
            log($"  finished quests told on login: {handedIn.Count} of {player.CompletedQuests!.Count}");
            // The game asks by name for quests done long ago, like q110042 for the button of the towers: none can be missing (F-353).
            Expect(handedIn.ToHashSet(StringComparer.OrdinalIgnoreCase).IsSupersetOf(player.CompletedQuests!) && handedIn.Contains("q110042"), "every finished quest told on login");
            options.Database.Update("story", p => p with { CompletedQuests = [.. player.CompletedQuests!, .. data.World.Quests.Keys.Except(player.CompletedQuests!, StringComparer.OrdinalIgnoreCase)] });
            // Same rule as the client: the name is in the list, or its line of chapters got that far.
            bool Known(string id, IReadOnlyList<string> names, IReadOnlyList<(int Index, float Progress)> lines) => names.Contains(id, StringComparer.OrdinalIgnoreCase) ||
                data.World.Quests[id] is { Order: > 0 } q && data.World.Chapters.FirstOrDefault(c => c.Id.Equals(q.Mission, StringComparison.OrdinalIgnoreCase)) is { } chapter &&
                lines.Any(l => data.World.Chapters.First(c => c.Index == l.Index).Line.Equals(chapter.Line, StringComparison.OrdinalIgnoreCase) && l.Progress >= QuestSnapshot.Place(chapter, q));
            var (names, lines) = options.GetFinishedQuests();
            log($"  with the whole journal done: {names.Count} names and {lines.Count} lines of chapters for {data.World.Quests.Count} quests");
            Expect(names.Count <= WorldReplicationOptions.MaxSubmittedQuests && lines.Count > 0 && data.World.Quests.Keys.All(id => Known(id, names, lines)), "the whole journal is known as done");
            // One step missing in the middle of the story: neither it nor anything else that is missing can count as done.
            options.Database.Update("story", p => p with { CompletedQuests = [.. p.CompletedQuests!.Where(q => q is not ("q110042" or "q110328"))] });
            (names, lines) = options.GetFinishedQuests();
            Expect(!Known("q110042", names, lines) && !Known("q110328", names, lines) && Known("q110041", names, lines), "a missing quest is not taken as done");
            // The list itself, as the official server sent it with two quests and with none: without its first bit the client drops it all (E-122).
            foreach (var (told, bits, hex) in new[] { (new[] { "q100001_h", "q100002_h" }, 307, "050028000000C4C5C0C0C0C0C47CA1010000000050000000888B8181818191F942030000000000"), (Array.Empty<string>(), 1, "00") })
            {
                var listBits = new BitWriter(); QuestSnapshot.Submitted(told).Args(new RpcWriter(listBits));
                Expect(listBits.Position == bits && Convert.ToHexString(listBits.ToRawBytes()) == hex, $"finished quests as in the official capture: {listBits.Position} bits {Convert.ToHexString(listBits.ToRawBytes())}");
            }
            var chapterBits = new BitWriter(); QuestSnapshot.ChapterMessage([(215, 20038f)]).Args(new RpcWriter(chapterBits));
            Expect(Convert.ToHexString(chapterBits.ToRawBytes()) is var sent && sent.StartsWith("39000802180000007AF4D2BA038003000000AE0100000018398D18", StringComparison.Ordinal), $"chapters as in the official capture: {sent}");
            options.Database.Update("story", p => p with { CompletedQuests = player.CompletedQuests });
            Expect(trials.SequenceEqual(["Trial00_Lacrimosa", "Trial00_Skia", "Trial00_Fadia", "own team", "Trial01_Boss06", "own team"]), "lent characters in order");
            Expect(player.Characters!.Select(c => c.CharacterId).SequenceEqual(["1051", "1019", "1033"]) && player.Formation!.SequenceEqual(["1051", "1019", "1033"]), "story characters in the team");
            db = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, starter: RewardSystem.DefaultStarter);
            Expect(db.Update("story", p => p).CompletedQuests!.Count == player.CompletedQuests!.Count, "progress after reopening the file");

            MapLayers();

            void MapLayers()
            {
                static List<(string Name, int Action)> Sent(IEnumerable<Outgoing>? messages) => messages?.OfType<StateRpc>().Where(m => m.Function == 271).Select(Layer).ToList() ?? [];
                // Adler of q110301 is in a layer of the map that only the server can turn on (F-333).
                var visiting = player with { Map = null, RoleLevel = 8, Quests = [new PlayerQuest("q110192", [], 0)] };
                var ends = Call(data, visiting, QuestSystem.UpdateProgressFn, w => w.Name("q110192").Name("1").Int32(1).Bool(false), random);
                var next = QuestSystem.Report(data, ends?.Player ?? visiting, "ROLE_LEVEL", 8, random, add: false);
                Expect(next?.Player?.Quests?.Any(q => q.QuestId == "q110301") == true &&
                    Sent(next.Messages).Contains(("DataLayer_B11D8D7742207F6F968E2BB3CB75C616", QuestSystem.LayerActive)), "layer of q110301");
                // The official server did this one in the capture of 2026-12-27.
                var official = new List<Outgoing>();
                QuestSystem.Accept(data, Ready("K111501"), "K111501", official);
                Expect(Sent(official).SequenceEqual([(data.World.LayerNames["K111500"], QuestSystem.LayerActive)]), "layer of K111501");

                int on = 0, off = 0, waiting = 0;
                foreach (var layer in data.World.Layers.Where(l => data.World.Quests.ContainsKey(l.Begin)))
                {
                    var ready = Ready(layer.Begin) with { Map = layer.Map == QuestSystem.BigWorld ? null : layer.Map };
                    var messages = new List<Outgoing>();
                    var after = QuestSystem.Accept(data, ready, layer.Begin, messages);
                    if (ReferenceEquals(after, ready)) { waiting++; continue; }
                    bool already = data.World.Layers.Any(l => l.Name == layer.Name && l.OnlyLoad == layer.OnlyLoad && l.Map == layer.Map && l.Begin is "None" or "");
                    if (Sent(messages).Any(m => m.Name == layer.Name)) on++; else if (!already) Expect(false, $"{layer.Begin}: layer {layer.Name} of {layer.Map}");
                    Expect(Sent(messages).All(m => data.World.Layers.Any(l => l.Name == m.Name && l.Map == layer.Map)), $"{layer.Begin}: only layers of {layer.Map}");
                }
                off = data.World.Layers.Select(l => l.Name).Distinct().Count();
                log($"  map layers of the quests: {off} known, {on} turned on by their quest, {waiting} of quests that cannot start");
                Expect(off > 180 && on > 200, "layers of the quests");
            }

            PlayerProfile Ready(string id) => player with { Map = null, RoleLevel = 60, Quests = [], CompletedQuests = [.. data.World.Quests[id].PreQuests] };

            void Steps()
            {
                // Every quest with several steps, one by one: each step that ends announces the next, and only in the ordered ones (F-328).
                int ordered = 0, together = 0, notices = 0;
                foreach (var quest in data.World.Quests.Values.Where(q => q.Enabled && !q.AnyObjective && q.Objectives.Count > 1 && q.Objectives.All(o => !o.Optional) &&
                    q.Objectives.DistinctBy(o => o.Id).Count() == q.Objectives.Count)) // leftovers of the game repeat the step
                {
                    var p = player with { Quests = [new PlayerQuest(quest.Id, [], 0)], CompletedQuests = [] };
                    if (quest.Ordered) ordered++; else together++;
                    for (int i = 0; i < quest.Objectives.Count; i++)
                    {
                        var step = quest.Objectives[i];
                        // What the server counts must see the steps open at that moment: one in the ordered quests, all in the others.
                        foreach (var (o, at) in quest.Objectives.Select((o, at) => (o, at)))
                            if (QuestSystem.Pending(data, p, o.Type).Any(x => x.Objective == o) != (quest.Ordered ? at == i : at >= i)) Expect(false, $"{quest.Id}: step {o.Id} open at step {step.Id}");
                        var done = Call(data, p, QuestSystem.UpdateProgressFn, w => w.Name(quest.Id).Name(step.Id).Int32(step.Amount).Bool(false), random);
                        var begun = done?.Messages.OfType<StateRpc>().TakeWhile(m => m.Function != 261).Where(m => m.Function == 479).Select(m => { var r = Read(m); return (r.Name(), r.Name()); }).ToList() ?? [];
                        bool more = i + 1 < quest.Objectives.Count;
                        if (done?.Player is null || !begun.SequenceEqual(more && quest.Ordered ? [(quest.Id, quest.Objectives[i + 1].Id)] : []))
                        {
                            Expect(false, $"{quest.Id}: after step {step.Id} announced [{string.Join(",", begun)}] ({done?.Description})");
                            break;
                        }
                        if (begun.Count > 0 && done.Messages.OfType<StateRpc>().Select(m => m.Function).SequenceEqual([383, 381, 479]) is false) Expect(false, $"{quest.Id}: order of the notices");
                        notices += begun.Count;
                        p = done.Player;
                    }
                }
                var groups = player with { Quests = [new PlayerQuest("s120002", [], 0)], CompletedQuests = [] };
                var first = QuestSystem.Report(data, groups, "KILL", 5, random)?.Player;
                Expect(first?.Quests!.Single().Progress.GetValueOrDefault("1") == 5 && first.Quests!.Single().Progress.GetValueOrDefault("2") == 0 &&
                    QuestSystem.Report(data, first, "KILL", 5, random)?.Player?.CompletedQuests!.Contains("s120002") == true, "two groups of enemies at once count once each");
                log($"steps: {ordered} ordered quests and {together} with all at once, {notices} next steps announced");
                Expect(ordered > 150 && together > 20 && notices > 250, "quests with several steps");
            }

            // Who counts for a mission of defeating enemies (F-339).
            void Enemies()
            {
                Expect(data.Spawners.Count > 700, $"spawn points: {data.Spawners.Count}");
                int missions = 0, pairs = 0, refused = 0;
                FallenEnemy Of(string point, string name) => new(point, data.Balance.HealthsOf(name).FirstOrDefault());
                var street = data.Spawners.Points.First(p => p.Value.Count == 1 && p.Value[0].SequenceEqual(["mon_01_BP_World"])).Key;
                foreach (var quest in data.World.Quests.Values)
                    foreach (var goal in quest.Objectives.Where(o => o.Type == "KILL"))
                    {
                        missions++;
                        var start = player with { CompletedQuests = [], Quests = [new PlayerQuest(quest.Id, quest.Objectives.TakeWhile(o => o != goal).ToDictionary(o => o.Id, o => o.Amount), 0)] };
                        bool Counts(FallenEnemy e) => QuestSystem.Defeated(data, start, [e], random) is not null;
                        if (!Counts(new FallenEnemy("", 0)) || !Counts(new FallenEnemy(new string('F', 32), 1))) Expect(false, $"{quest.Id}: an enemy of an unknown point must count");
                        foreach (var (point, waves) in data.Spawners.Points)
                            foreach (string name in waves.SelectMany(w => w).Where(n => goal.Targets.Contains(n, StringComparer.OrdinalIgnoreCase)))
                            {
                                pairs++;
                                foreach (float health in data.Balance.HealthsOf(name).Append(0))
                                    if (!Counts(new FallenEnemy(point, health))) Expect(false, $"{quest.Id}: its own {name} with {health} does not count");
                            }
                        if (!Counts(Of(street, "mon_01_BP_World"))) refused++;
                    }
                log($"enemies: {missions} steps of defeating, {pairs} own enemies count, {refused} steps refuse one of the street");
                Expect(missions > 140 && pairs > 50 && refused > 100, "enemies of the missions");

                string point2 = VisionSystem.SpawnerHex(data.Vision.Visions["Vision_TuyaGuai_01"].Spawner);
                Expect(point2.StartsWith("1B8E50EC", StringComparison.Ordinal) && data.Spawners.Points.ContainsKey(point2), "point of Vision_TuyaGuai_01");
                var now = DateTimeOffset.UtcNow;
                var graffiti = player with { CompletedQuests = ["B110010"], Quests = [new PlayerQuest("B110011", [], 0)], Events = PlayerEvents.Empty };
                int State(PlayerProfile p) => VisionSystem.Effective(data, p, now).Rows.Single(r => r.Id == "Vision_TuyaGuai_01").State;
                foreach (float health in data.Balance.HealthsOf("mon_012_1_BP_Vision"))
                    Expect(QuestSystem.Defeated(data, graffiti, [new(point2, health)], random) is null && VisionSystem.Defeated(data, graffiti, [new(point2, health)], now, random) is null, $"first shape of B110011 ({health}) does not end it");
                var second = Of(point2, "mon_012_2_BP_Vision");
                var paid = VisionSystem.Defeated(data, graffiti, [second], now, random)?.Player;
                Expect(paid is not null && State(paid) == 4 && QuestSystem.Defeated(data, paid, [second], random)?.Player?.CompletedQuests!.Contains("B110011") == true, "second shape ends the anomaly and its mission");
                // The account of E-106: the anomaly was saved closed, and its mission was done later.
                var rows = VisionSystem.Effective(data, graffiti with { Quests = [] }, now);
                Expect(rows.Rows.Single(r => r.Id == "Vision_TuyaGuai_01").State == 1, "closed before its mission");
                var late = graffiti with { Quests = [], CompletedQuests = ["B110011"], Events = PlayerEvents.Empty with { Visions = rows } };
                Expect(State(late) == 3 && VisionSystem.Defeated(data, late, [second], now, random)?.Player is { } won && State(won) == 4, "a saved closed anomaly opens when its mission is done");
                // One group of three different enemies for a mission that names one (q1100741): the three count, or it has no way out.
                var three = data.Spawners.Points.First(p => p.Value.Sum(w => w.Length) == 3 && p.Value.Any(w => w.Contains("mon_02_BP_q110070")));
                var group = player with { CompletedQuests = [], Quests = [new PlayerQuest("q1100741", [], 0)] };
                Expect(QuestSystem.Defeated(data, group, [.. three.Value.SelectMany(w => w).Select(n => Of(three.Key, n))], random)?.Player?.CompletedQuests!.Contains("q1100741") == true, "group of q1100741");
            }

            Steps();
            Enemies();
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
