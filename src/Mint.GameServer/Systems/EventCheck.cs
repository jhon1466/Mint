using System.Text.Json;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Gate;
using Mint.GameServer.World;
using Mint.Protocol.Gate;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Offline check of events, combat pass, level and guide rewards, red marks and the conditions of the mall (E-17, E-18, E-19).</summary>
internal static class EventCheck
{
    static readonly DateTimeOffset Now = new(2026, 12, 28, 15, 0, 0, TimeSpan.Zero);

    static RpcReader Read(Action<RpcWriter> write)
    {
        var w = new BitWriter();
        write(new RpcWriter(w));
        return new RpcReader(new BitReader(w.ToRawBytes()), w.Position);
    }

    /// <summary>What a copy of an account would see when it logs in.</summary>
    public static void Show(GameDataManager data, Action<string> log, string copy, string uid)
    {
        // What entering does to this account (E-30, F-257): run twice, nothing may change the second time.
        {
            var accounts = new PlayerDatabase("0,0,0", "bp", copy);
            if (accounts.FindPlayer(uid) is { } mine)
            {
                var entered = accounts.Update(uid, p => AchievementSystem.CatchUp(data, ModuleSystem.Repair(data, p, Random.Shared)));
                var saved = new PlayerDatabase("0,0,0", "bp", copy).FindPlayer(uid)!;
                bool stable = ReferenceEquals(AchievementSystem.CatchUp(data, saved), saved);
                var main = Mint.GameServer.Gate.PlayerRecords.BuildMain(entered, unlockedFogBlocks: Mint.GameServer.Gate.PlayerRecords.UnlockedFog(entered, data), data: data);
                log($"entry: achievements {mine.Achievements?.Count ?? 0} -> {entered.Achievements?.Count ?? 0} ({entered.Achievements?.Count(x => x.AchievedTicks > 0) ?? 0} reached), items kept {mine.Items?.Count == entered.Items?.Count}, stable {stable}, level {entered.RoleLevel}, message {(main is null ? "none" : "built")}");
            }
        }

        var db = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", copy, skipTutorialForNewPlayers: false, starter: RewardSystem.DefaultStarter);
        db.GetOrCreatePlayer(uid);
        var p = db.Update(uid, x => EventSystem.SignToday(data, x, DateTimeOffset.UtcNow));
        log($"account level {p.RoleLevel}, levels to claim {EventSystem.ReadyLevels(data, p).Count}, goods on sale {data.Progression.Goods.Values.Count(g => ShopSystem.Unavailable(data, p, g, DateTimeOffset.UtcNow) is null)}");
        foreach (var (type, message) in RedPointSystem.Marks(data, p, DateTimeOffset.UtcNow)) log($"  mark {type}.{message}");
        var openNow = FunctionUnlockSystem.UnlockedFunctions(data, p).ToHashSet();
        foreach (var rule in data.FunctionUnlockRules.Where(r => !openNow.Contains(r.Id))) log($"  locked {rule.Id}: {string.Join(rule.Any ? " or " : " and ", rule.Requires)}");
        if (Environment.GetEnvironmentVariable("MINT_DUMP_RECORDS") is { Length: > 0 } dump)
            File.WriteAllBytes(dump, Gate.PlayerRecords.BuildMain(p, unlockedFogBlocks: Gate.PlayerRecords.UnlockedFog(p, data), data: data));
        log($"  open: {string.Join(" ", new[] { "Mall", "Achievement", "AdventureManual", "WorldLevelReward", "Activity", "CombatAward" }.Where(f => EventSystem.Unlocked(data, p, f)))}; login messages {EventSystem.Login(data, p, DateTimeOffset.UtcNow).Count}");
    }

    public static bool Run(GameDataManager data, Action<string> log, string? officialPath)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        string path = Path.Combine(Path.GetTempPath(), $"mint-events-{Guid.NewGuid():N}.json");
        int equal = 0, total = 0;
        try
        {
            PlayerDatabase Open() => new("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, skipTutorialForNewPlayers: false, starter: RewardSystem.DefaultStarter);
            var db = Open();
            var random = new Random(1);
            var fresh = db.GetOrCreatePlayer("a");
            Outcome? last = null;
            PlayerProfile Me() => db.GetOrCreatePlayer("a");
            PlayerProfile Do(Func<PlayerProfile, Outcome?> decide) => db.Update("a", p =>
            {
                last = decide(p) is { } o ? AccountSystem.AfterChange(data, p, o, random) : null;
                return last?.Player ?? p;
            });
            Outcome? Call(PlayerProfile p, int function, Action<RpcWriter> args, DateTimeOffset? at = null) =>
                EventSystem.Handle(data, p, 4, function, Read(args), at ?? Now, random) ?? ShopSystem.Handle(data, p, function, Read(args), at ?? Now, random);
            bool Accepted(int function, Action<RpcWriter> args, DateTimeOffset? at = null) { Do(p => Call(p, function, args, at)); return last?.Player is not null; }
            long Has(string id) => (Me().Items ?? []).Where(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
            List<string> Marks(DateTimeOffset? at = null) => [.. RedPointSystem.Marks(data, Me(), at ?? Now).Select(m => $"{m.Type}.{m.Message}")];
            void Set(Func<PlayerProfile, PlayerProfile> change) => db.Update("a", change);
            void Finish(params string[] quests) => Set(p => p with { CompletedQuests = [.. (p.CompletedQuests ?? []).Union(quests)] });

            // --- limited events: the official messages rebuilt, and those of Mint
            string limited = Path.Combine(Path.GetDirectoryName(officialPath) ?? "", "opact_official.json");
            if (File.Exists(limited))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(limited));
                bool Equal(StateRpc message, JsonElement row)
                {
                    var w = new BitWriter();
                    message.Args(new RpcWriter(w));
                    return w.Position == row.GetProperty("bits").GetInt32() && Convert.ToHexString(w.ToRawBytes()).Equals(row.GetProperty("hex").GetString(), StringComparison.OrdinalIgnoreCase);
                }
                var (state, add) = (doc.RootElement.GetProperty("state"), doc.RootElement.GetProperty("add"));
                Expect(Equal(OpActivitySystem.Save(state.GetProperty("id").GetInt32(), OpActivitySystem.Gifts(state.GetProperty("module").GetString()!, 0, [])), state), "official state of a limited event");
                Expect(Equal(OpActivitySystem.Add([.. add.GetProperty("events").EnumerateArray().Select(e =>
                {
                    string T(string n) => e.GetProperty(n).GetString()!;
                    long N(string n) => e.GetProperty(n).GetInt64();
                    return new OpActivitySystem.Event((int)N("id"), (int)N("state"), T("Type"), T("Name"), T("Title"), T("Desc"), (int)N("Sort"), N("Open"), N("Close"), N("Remove"), T("UI"), T("Custom"),
                        T("Type") switch { "MonopolyLottery" => OpActivitySystem.Gifts(T("Custom"), 0, []), "LotteryActivity" => OpActivitySystem.Page(), _ => OpActivitySystem.Saved("OpActivitySaveDataBase", new VehicleSystem.Bytes()) });
                })]), add), "official list of limited events");
            }
            for (int day = 0; day < 400; day += 7)
            {
                var shown = OpActivitySystem.Current(data, fresh, Now.AddDays(day));
                var running = shown.Where(e => e.State == 2).ToList();
                Expect(running.Count >= 3 && running.All(e => e.Open <= Now.AddDays(day).UtcTicks && Now.AddDays(day).UtcTicks < e.Close + TimeSpan.TicksPerHour) && shown.Select(e => e.Id).Distinct().Count() == shown.Count,
                    $"limited events on day {day}: {string.Join(" ", running.Select(e => e.Custom))}");
            }
            log($"limited now: {string.Join(" | ", OpActivitySystem.Current(data, fresh, Now).Select(e => $"{e.State} {e.Type} {e.Title}"))}");
            CityCheck.Run(data, Expect);
            // The official server tells every event to an account that is in its first tutorial quest (first login of 27/12), E-90.
            Expect(fresh.RoleLevel <= 1 && !EventSystem.Unlocked(data, fresh, "Activity") && !EventSystem.Unlocked(data, fresh, "Lottery"), "the new account has its menus locked");
            for (int day = 0; day < 400; day += 7)
            {
                var told = OpActivitySystem.Offered(data, fresh, Now.AddDays(day)).Where(e => e.State == OpActivitySystem.Running).ToList();
                var boards = told.Where(e => e.Type == "MonopolyLottery").ToList();
                Expect(boards.Count > 0 && told.Any(e => e.Type == "ForkLottery") && boards.All(b => data.Lottery.Cells.Values.Any(c => c.Prizes.ContainsKey(data.Lottery.Module(b.Custom)!.Id))),
                    $"limited boards of a new account on day {day}: {string.Join(" ", told.Select(e => e.Custom))}");
            }
            Expect(OpActivitySystem.Login(data, fresh, Now).Count == (OpActivitySystem.Current(data, fresh, Now).Count + 4) / 5, "limited events at the first login");

            // --- account levels
            Expect(Marks() is [var only] && only.EndsWith(NoticeSystem.MailId, StringComparison.Ordinal), $"new account with marks: {string.Join(" ", Marks())}");
            Do(p => new Outcome(p with { RoleLevel = 4 }, "test", []));
            Expect(Has("Annulith") == 0 && EventSystem.ReadyLevels(data, Me()).SequenceEqual([1, 2, 3, 4]), $"levels wait to be claimed: {string.Join(",", EventSystem.ReadyLevels(data, Me()))}");
            Expect(Marks().All(m => !m.Contains("RoleLevelReward")), "no mark while the page is locked");
            Finish("q110026", "q110027", "q110057");
            Expect(Marks().Count(m => m.StartsWith("Redpoint.Menu.RoleLevelReward.")) == 3, $"marks of levels: {string.Join(" ", Marks())}");
            Expect(Accepted(EventSystem.LevelFn, w => w.Int32(2).Wrappers(Wrapper.Int32(3))) && EventSystem.ClaimedLevels(Me()).SequenceEqual([3]), "one level");
            Expect(Accepted(EventSystem.LevelFn, w => w.Int32(3).EmptyArray()) && EventSystem.ClaimedLevels(Me()).SequenceEqual([1, 2, 3, 4]) && EventSystem.ReadyLevels(data, Me()).Count == 0, "all the levels");
            Expect(!Accepted(EventSystem.LevelFn, w => w.Int32(3).EmptyArray()) && !Marks().Any(m => m.Contains("RoleLevelReward")), "levels twice");
            var paid = fresh with { RoleLevel = 6 };
            Expect(EventSystem.ReadyLevels(data, paid).SequenceEqual([1]), "levels paid by older versions are not paid again, except the first, that was never paid (E-62)");
            // E-62: a new account takes the reward of level 1 by hand, once; the accounts that had it as taken too.
            foreach (var start in new[] { fresh, fresh with { RoleLevel = 3, Events = (fresh.Events ?? PlayerEvents.Empty) with { Levels = [1, 2] } } })
            {
                Expect(!EventSystem.ClaimedLevels(start).Contains(1) && EventSystem.ReadyLevels(data, start).Contains(1), $"level 1 waits to be claimed at level {start.RoleLevel}");
                var first1 = Call(start, EventSystem.LevelFn, w => w.Int32(2).Wrappers(Wrapper.Int32(1)));
                Expect(first1?.Player is { } got && (got.Items ?? []).Sum(i => (long)i.Amount) > (start.Items ?? []).Sum(i => (long)i.Amount) && EventSystem.ClaimedLevels(got).Contains(1), "level 1 is paid");
                Expect(first1?.Player is { } again && Call(again, EventSystem.LevelFn, w => w.Int32(2).Wrappers(Wrapper.Int32(1)))?.Player is null, "level 1 twice");
            }

            // --- appraiser level (F-314): trials of levels 20, 40 and 50, and the change by hand
            {
                PlayerProfile Raise(PlayerProfile p, int level)
                {
                    long exp = -p.RoleExp;
                    for (int l = p.RoleLevel; l < level; l++) exp += data.RoleLevels[l].UpgradeExp;
                    return AccountSystem.AfterChange(data, p, new Outcome(RewardSystem.AddRoleExp(data, p, exp), "test", []), new Random(1)).Player!;
                }
                PlayerProfile Pass(PlayerProfile p, string trial) => AccountSystem.AfterChange(data, p,
                    new Outcome(p with { Quests = [.. p.Quests!.Where(q => q.QuestId != trial)], CompletedQuests = [.. p.CompletedQuests ?? [], trial] }, "test", []), new Random(1)).Player!;
                int High(PlayerProfile p) => AppraisalSystem.Highest(data, p);
                bool Trial(PlayerProfile p, string id) => p.Quests?.Any(q => q.QuestId == id) == true;
                Expect(High(Raise(fresh, 9)) == 0 && High(Raise(fresh, 10)) == 1 && High(Raise(fresh, 19)) == 1, "appraiser level before the first trial");
                var p20 = Raise(fresh, 20);
                Expect(High(p20) == 1 && Trial(p20, "Sy100001"), $"level 20 waits for its trial: {High(p20)}");
                Expect(High(Raise(p20, 45)) == 1, "nothing rises without the trial");
                var p20b = Pass(p20, "Sy100001");
                Expect(High(p20b) == 2, "first trial passed");
                var p40 = Raise(p20b, 40);
                Expect(High(p40) == 3 && Trial(p40, "Sy100002") && High(Pass(p40, "Sy100002")) == 4, $"second trial: {High(p40)}");
                var jump = Pass(Raise(fresh, 60), "Sy100001");
                Expect(High(jump) == 3 && Trial(jump, "Sy100002") && High(Pass(Pass(jump, "Sy100002"), "Sy100003")) == 7, $"three trials in a row: {High(jump)}");
                var old = fresh with { RoleLevel = 25 };
                Expect(High(old) == 2 && High(Raise(old, 39)) == 3 && Raise(old, 40) is var old40 && High(old40) == 3 && Trial(old40, "Sy100002"), "an old account keeps what it had");

                Outcome Change(PlayerProfile p, int type, DateTimeOffset at)
                {
                    var w = new BitWriter(); new RpcWriter(w).Int32(type).EmptyArray();
                    return EventSystem.Handle(data, p, 4, EventSystem.LevelFn, new RpcReader(new BitReader(w.ToRawBytes()), w.Position), at, new Random(1))!;
                }
                byte[] Reply(Outcome o, int type)
                {
                    foreach (var rpc in o.Messages.OfType<StateRpc>().Where(r => r.Function == EventSystem.LevelReply))
                    {
                        var w = new BitWriter(); rpc.Args(new RpcWriter(w));
                        var r = new RpcReader(new BitReader(w.ToRawBytes()), w.Position);
                        if (r.Int32() == type && r.Bool()) return CombatSystem.ReadWrappers(r.Raw, r.Raw.Position + r.Left).Single().Data;
                    }
                    return [];
                }
                var grown = Raise(p20b, 30);
                Expect(Change(grown, 4, Now).Player == grown && Reply(Change(grown, 4, Now), 9) is { Length: 8 } none && BitConverter.ToInt64(none) == 0, "time left with no change");
                Expect(Change(Raise(fresh, 10), 0, Now).Player is null && Change(grown, 1, Now).Player is null, "changes that are not possible");
                var lowered = Change(grown, 0, Now);
                Expect(lowered.Player is { } low && AppraisalSystem.Current(data, low) == 2 && High(low) == 3 && Reply(lowered, 5) is { Length: 4 } now2 && BitConverter.ToInt32(now2) == 2, "lowered by one");
                Expect(Reply(Change(lowered.Player!, 4, Now.AddHours(1)), 9) is { Length: 8 } left && BitConverter.ToInt64(left) == TimeSpan.FromHours(23).Ticks, "time left after an hour");
                Expect(Change(lowered.Player!, 1, Now.AddHours(23)).Player is null && Change(lowered.Player!, 0, Now.AddHours(25)).Player is null, "changed twice");
                Expect(Change(lowered.Player!, 1, Now.AddHours(25)).Player is { } back && AppraisalSystem.Current(data, back) == 3, "raised back");
                string[] Sent(PlayerProfile p) => [.. AppraisalSystem.Properties(data, p).Select(x => { var w = new BitWriter(); x.Item2(w); return $"{x.Item1}={Convert.ToHexString(w.ToRawBytes().AsSpan(0, (w.Position + 7) / 8))}"; })];
                Expect(Sent(p20b).SequenceEqual(["MaxWorldLevel=02000000", "LastAjustWorldLevelTime=0000000000000000"]), $"login of the appraiser level: {string.Join(" ", Sent(p20b))}"); // as in the official login
                log("appraiser level: trials, limits, change by hand and waiting time");
            }

            // --- achievements
            Do(p => new Outcome(RewardSystem.Apply(data, p, [new RewardSystem.Reward("Gold", 100000)]), "test", []));
            Expect(Marks().Any(m => m.StartsWith("Redpoint.Menu.Achievement.")), "mark of an achievement");

            // --- guide
            var first = data.World.GuideTasks.Where(t => t.Chapter == 1).ToList();
            Expect(first.Count == 6 && data.World.GuideTasks.All(t => t.Chapter > 0 && data.DropGroups.ContainsKey(t.DropId)), $"guide chapters and prizes: {first.Count}");
            Set(p => p with { RoleLevel = 60 }); // every measurable task of level
            Finish([.. first.SelectMany(t => t.Quests)]);
            int ready = GuideTasks.Progress(Me(), data).Count(t => t.Task.Chapter == 1 && t.Done >= t.Task.Amount);
            Expect(ready > 0 && Marks().Contains("Redpoint.AdventureManual.Wizard.None"), $"guide tasks ready {ready}");
            Expect(!Accepted(EventSystem.ChapterFn, w => w.Int32(1)), "chapter before its tasks");
            long fons = Has("Fons");
            Expect(Accepted(EventSystem.WizardFn, w => w.Int32(1)) && Has("Fons") > fons && Me().Events!.Submitted!.Count == ready, "guide tasks handed in");
            Expect(!Accepted(EventSystem.WizardFn, w => w.Int32(1)), "guide tasks twice");
            // E-93: what is ready on the following pages does not light the mark until the current one is over.
            bool Lit() => Marks().Contains("Redpoint.AdventureManual.Wizard.None");
            var kept = Me();
            Set(p => p with { Characters = [.. p.Characters!.Select(c => c with { Level = 60 })], CompletedQuests = [.. (p.CompletedQuests ?? []).Except(first.SelectMany(t => t.Quests))] });
            bool Left(int chapter) => GuideTasks.Progress(Me(), data).Any(t => t.Task.Chapter == chapter && t.Done >= t.Task.Amount && !EventSystem.IsSubmitted(Me(), t.Task.Id));
            var pending = first.First(t => t.Quests.Count > 0);
            Set(p => p with { Events = p.Events! with { Submitted = [.. first.Where(t => t.Id != pending.Id).Select(t => t.Id)] } });
            Expect(!Left(1) && Left(2) && !Lit(), $"mark of a later page: {Left(1)} {Left(2)} {Lit()}");
            Set(p => p with { Events = p.Events! with { Submitted = [.. first.Select(t => t.Id)] } });
            Expect(Lit(), "mark of the prize of the page");
            Set(p => p with { Events = p.Events! with { Chapters = [1] } });
            Expect(Lit(), "mark of the next page once the first is over");
            Set(_ => kept);
            Set(p => p with { Events = p.Events! with { Submitted = [.. first.Select(t => t.Id)] } });
            Expect(Accepted(EventSystem.ChapterFn, w => w.Int32(1)) && last!.Messages.OfType<StateRpc>().Any(m => m.Function == EventSystem.ChapterReply), "chapter reward");
            Expect(!Accepted(EventSystem.ChapterFn, w => w.Int32(1)), "chapter twice");
            Expect(PlayerRecords.LiveRows("SimpleQuestRecord", Me(), data).Count(r => r[3].Equals((RecordValue)3)) >= 6, "handed in tasks travel as such");

            // --- events
            Finish("q110088");
            Expect(data.Events.Path.Count == 5 && data.Events.SignIn.Count == 14 && data.Events.Forks.Count == 11 && data.Events.City.Count == 5 && data.Events.Goals.Count == 5, "event tables");
            foreach (string drop in data.Events.Path.Select(s => s.DropId).Concat(data.Events.SignIn.Select(s => s.DropId)).Concat(data.Events.Forks.Select(f => f.DropId)))
                Expect(RewardSystem.Resolve(data, drop, 10, 0, random) is { Count: > 0 }, $"event prize {drop}");
            Set(p => p with { RoleLevel = 15 });
            Expect(EventSystem.ReadyPath(data, Me()).Count == 2 && Accepted(EventSystem.PathFn, w => w.Int32(1).VarList(0)) && Me().Events!.Path == 1, "hunter's path");
            Expect(!Accepted(EventSystem.PathFn, w => w.Int32(1).VarList(0)) && !Accepted(EventSystem.PathFn, w => w.Int32(1).VarList(4)), "path twice or before its level");
            for (int day = 0; day < 2; day++) for (int login = 0; login < 2; login++) Set(p => EventSystem.SignToday(data, p, Now.AddDays(day)));
            string row = data.Events.SignIn[1].Row;
            Expect(Me().Events!.SignDays == 2 && Marks().Contains("Redpoint.ActivityAwardMain.ConfigActivity.Signup.0"), "one sign-in a day");
            Expect(Accepted(EventSystem.SignFn, w => w.Int32(1).VarList(row, 1)) && Me().Events!.Signed == 2 && !Accepted(EventSystem.SignFn, w => w.Int32(1).VarList(row, 1))
                && !Accepted(EventSystem.SignFn, w => w.Int32(1).VarList(data.Events.SignIn[5].Row, 5)), "sign-in once and in its day");
            string fork = data.Events.Forks[0].ForkId;
            Expect(!Accepted(EventSystem.ForkFn, w => w.Int32(1).VarList(fork)), "Fork not owned");
            Do(p => new Outcome(RewardSystem.Apply(data, p, [new RewardSystem.Reward(fork, 1)]), "test", []));
            Expect(last!.Messages.OfType<StateRpc>().Any(m => m.Function == AppearanceSystem.PropertiesFn) && Accepted(EventSystem.ForkFn, w => w.Int32(1).VarList(fork))
                && !Accepted(EventSystem.ForkFn, w => w.Int32(1).VarList(fork)), "collected Fork");
            // --- both tabs of the screen (F-262): the official list rebuilt, and the limited events of Mint
            var offered = OpActivitySystem.Offered(data, Me(), Now);
            var openEvents = offered.Where(e => e.State == OpActivitySystem.Running).ToList();
            List<object> Rows(StateRpc list) { var r = Read(w => list.Args(w)); return r.Int32() == 8 ? r.VarList() : []; }
            Expect(Accepted(EventSystem.ActivityFn, w => w.Int32(0)) && last!.Messages is [StateRpc sentList] && Rows(sentList) is { Count: > 21 } listRows
                && listRows.Skip(1).Chunk(5).Where(e => (int)e[4] == 1).Select(e => (int)e[0]).SequenceEqual(openEvents.Select(e => e.Id))
                && listRows.Skip(1).Chunk(5).Count(e => (int)e[4] == 0) == 5 && openEvents.Select(e => e.Type).Distinct().Count() >= 4, "event list with its limited events");
            Expect(offered.Select(e => e.Id).Distinct().Count() == offered.Count && openEvents.All(e => e.Ui.Length > 0), "limited events with their own id and page");
            foreach (var page in openEvents)
            {
                byte[] Flags() => OpActivitySystem.Current(data, Me(), Now).Single(e => e.Id == page.Id).Save;
                byte[] news = Flags();
                Expect(Accepted(EventSystem.ActivityFn, w => w.Int32(7).VarList(page.Id)) && Flags().Length == news.Length && !Flags().AsSpan().SequenceEqual(news)
                    && Flags().AsSpan().SequenceEqual(OpActivitySystem.Read(news)), $"news of {page.Type} seen");
            }
            Expect(new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, skipTutorialForNewPlayers: false).FindPlayer("a")?.Events?.Seen?.Count == openEvents.Count, "seen events saved");
            string listed = Path.Combine(Path.GetDirectoryName(officialPath) ?? "", "eventlist_official.json");
            if (File.Exists(listed))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(listed));
                var theirs = doc.RootElement.GetProperty("limited").EnumerateArray().Select(e => (e[0].GetInt32(), e[1].GetString()!, e[2].GetString()!)).ToList();
                var w = new BitWriter();
                EventSystem.List(theirs, doc.RootElement.GetProperty("value").GetInt64(), doc.RootElement.GetProperty("permanent").EnumerateArray().Select(e => (e[0].GetInt32(), e[1].GetString()!)).ToArray()).Args(new RpcWriter(w));
                Expect(w.Position == doc.RootElement.GetProperty("bits").GetInt32() && Convert.ToHexString(w.ToRawBytes()).Equals(doc.RootElement.GetProperty("hex").GetString(), StringComparison.OrdinalIgnoreCase), "official event list");
            }

            // --- combat pass
            var season = data.Events.SeasonAt(Now);
            Expect(season is { Id: "CombatAward_08", MaxLevel: 80, Levels.Count: 80 }, $"season {season?.Id}");
            Expect(data.Events.PassTasks.Count > 0 && season!.Tasks.All(data.Events.PassTasks.ContainsKey), "tasks of the season");
            Set(p => PassSystem.Track(data, p, p with { Items = [.. (p.Items ?? []).Select(i => i.ItemId.Equals("Fons", StringComparison.OrdinalIgnoreCase) ? i with { Amount = i.Amount + 500000 } : i)] }, Now));
            Expect(Marks().Contains("Redpoint.CombatAward.Quest.CombatAwardQuestDaily") && Accepted(863, _ => { }), "pass tasks");
            var pass = Me().Events!.Pass!;
            Expect(pass.WeekExp <= season!.WeekMaxExp && pass.Exp + pass.Level * 1000 > 0 && !Accepted(863, _ => { }), $"pass experience {pass.Level}/{pass.Exp}, once");
            Set(p => p with { Events = p.Events! with { Pass = p.Events!.Pass! with { Level = 3 } } });
            Expect(Marks().Contains("Redpoint.CombatAward.Level.CombatAwardGetAward") && Accepted(742, _ => { }) && Me().Events!.Pass!.Taken!.Count == 3 && !Accepted(742, _ => { }), "pass levels once");
            var later = PassSystem.Rows(data, Me(), Now.AddDays(1)).Where(r => r.Refresh == 1).ToList();
            Expect(later.Count > 0 && later.All(r => r.State != 3), "daily pass tasks renew");
            Expect(!Accepted(742, _ => { }, season.End), "the pass ends with its season");

            // --- mall
            GoodsInfo Good(string id) => data.Progression.Goods[id];
            string? Why(string id) => ShopSystem.Unavailable(data, Me(), Good(id), Now);
            Expect(Why("GlideShop_2") is null, $"good of the mall: {Why("GlideShop_2")}");
            Expect(ShopSystem.Unavailable(data, fresh with { RoleLevel = 1 }, Good("GlideShop_2"), Now) is not null, "mall before unlocking it");
            fons = Has("Fons");
            void Buy(string id, long amount = 1) => Accepted(ShopSystem.BuyFn, w => { w.Name(Good(id).ShopId).Name(id).Int64(amount).Bool(true); w.Raw.WriteBits(0, 64); });
            Buy("GlideShop_2");
            Expect(last?.Player is not null && Has("LotteryDiceSkin03") == 1 && Has("Fons") == fons - 500000, $"buying in the mall: {last?.Description}");
            Buy("GlideShop_2");
            Expect(last is { Player: null }, "sold out");
            var money = data.Progression.Goods.Values.Where(g => g.RealMoney).ToList();
            Expect(money.Count > 0 && money.All(g => ShopSystem.Unavailable(data, Me(), g, Now) is not null), "real money is never accepted");
            var dated = data.Progression.Goods.Values.Where(g => g.Sale.End is { } end && end < Now).ToList();
            Expect(dated.All(g => ShopSystem.Unavailable(data, Me(), g, Now) is not null), "finished sales");
            foreach (int function in new[] { 600, 736 }) Expect(Accepted(function, w => w.Int32(0)) && last!.Messages.Count == 1, $"page {function} is answered");
            foreach (int function in new[] { 751, 755 }) Expect(Accepted(function, _ => { }), $"news {function}");
            int before = data.Progression.Goods.Values.Count(g => g.UnlockId.Length == 0 && g.Conditions.Count == 0 && !g.RealMoney && g.Sale is { Start: null, End: null } && g.OffPeriod is null);
            int open = data.Progression.Goods.Values.Count(g => ShopSystem.Unavailable(data, Me(), g, Now) is null);
            Expect(open > before, $"goods on sale {open}, before {before}");

            // --- red marks and storage
            var columns = RecordSchemas.Main.First(t => t.Name == "RedPointServerRec1").Columns;
            var rows = PlayerRecords.LiveRows("RedPointServerRec1", Me(), data);
            Expect(rows.Count > 0 && rows.All(r => r.Select(v => v.Type).SequenceEqual(columns)), "red mark columns");
            var sync = new RecordSync(Me(), data);
            // The client drops the marks that arrive before their menus are open: none in 0x671, all of them right after (E-21).
            int CountMarks(List<GateEnvelope> sent) => sent.Count(m => m.MessageId == RecordUpdate.AddRow);
            Expect(PlayerRecords.BuildMain(Me(), data: data).AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes("Redpoint.")) < 0, "no marks in the login records");
            Expect(CountMarks(sync.Update(Me(), data)) == 0, "marks wait for the menus");
            sync.MenusOpen = true;
            Expect(CountMarks(sync.Update(Me(), data)) == rows.Count, "every mark is told when the menus open");
            Set(p => p with { Achievements = [.. (p.Achievements ?? []).Select(a => a with { Claimed = true })], Events = p.Events! with { Path = 31, Signed = 0x3FFF } });
            Expect(sync.Update(Me(), data).Any(m => m.MessageId == RecordUpdate.DeleteRow) && !Marks().Any(m => m.Contains("Achievement") || m.Contains("StrongPath") || m.Contains("Signup")), "claimed marks leave");
            string saved = JsonSerializer.Serialize(Me().Events);
            db = Open();
            Expect(JsonSerializer.Serialize(Me().Events) == saved && saved.Contains("CombatAward_08"), "claims kept after reopening");

            // --- official messages, rebuilt from an account in the same state
            if (officialPath is not null)
                foreach (var row2 in JsonSerializer.Deserialize<List<JsonElement[]>>(File.ReadAllText(officialPath))!)
                {
                    int function = row2[0].GetInt32(), bits = row2[1].GetInt32();
                    byte[] wanted = Convert.FromHexString(row2[2].GetString()!);
                    PlayerProfile State(PlayerEvents events, int level = 60) => fresh with { RoleLevel = level, CompletedQuests = ["q110026", "q110027", "q110088"], Events = events };
                    long week = ShopSystem.PeriodStart("Weekly", Now);
                    List<Outgoing> candidates = function switch
                    {
                        210 => [.. from open2 in new[] { true, false } from mask in Enumerable.Range(0, 32) select EventSystem.Path(data, open2 ? State(new PlayerEvents(Path: mask)) : fresh with { RoleLevel = 1 , Events = new PlayerEvents(Path: mask) })],
                        483 => [.. Enumerable.Range(1, 12).Select(n => EventSystem.Levels(State(new PlayerEvents([.. Enumerable.Range(1, n)], FirstLevel: true))))],
                        244 => [.. ShopSystem.Handle(data, State(new()), 600, Read(w => w.Int32(0)), Now, random)!.Messages],
                        348 => [PassSystem.Received(season, new PlayerPass(season.Id, Taken: [1]), new PlayerPass(season.Id)), PassSystem.Received(season, new PlayerPass(season.Id), null)],
                        347 => [PassSystem.Exp(new PlayerPass(season.Id, 1, 50, 1050), new PlayerPass(season.Id, 0, 600, 600)), PassSystem.Exp(new PlayerPass(season.Id), null)],
                        _ => [],
                    };
                    if (candidates.Count == 0) continue;
                    total++;
                    bool same = candidates.OfType<StateRpc>().Any(m =>
                    {
                        var w = new BitWriter();
                        m.Args(new RpcWriter(w));
                        return m.Function == function && w.Position == bits && w.ToRawBytes().AsSpan(0, wanted.Length).SequenceEqual(wanted);
                    });
                    if (same) equal++;
                    Expect(same, $"official message {function} of {bits} bits is not rebuilt; Mint: {string.Join(" ", candidates.OfType<StateRpc>().Take(2).Select(m => { var w = new BitWriter(); m.Args(new RpcWriter(w)); return $"{w.Position}:{Convert.ToHexString(w.ToRawBytes())[..Math.Min(150, w.ToRawBytes().Length * 2)]}"; }))}");
                }
            log("not on sale: " + string.Join("; ", data.Progression.Goods.Values.Select(g => (g, Why: ShopSystem.Unavailable(data, Me(), g, Now))).Where(x => x.Why is not null)
                .GroupBy(x => string.Join(" ", x.Why!.Split(' ').Take(2))).Select(g => $"{g.Count()} {g.Key}")));
            log($"events: {equal}/{total} official messages rebuilt; goods on sale {open} of {data.Progression.Goods.Count} (before {before})");
        }
        finally { File.Delete(path); }
        foreach (string failure in failures) log($"  FAIL {failure}");
        log(failures.Count == 0 ? "events PASS" : "events FAIL");
        return failures.Count == 0;
    }
}
