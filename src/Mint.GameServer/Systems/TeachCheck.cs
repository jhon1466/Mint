using System.Text.Json;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Lessons, effects and gauges of the characters without a client (F-263, F-264, F-266).</summary>
internal static class TeachCheck
{
    const long Role = 1000000001;
    /// <summary>They are over at once and the official server answers nothing to them.</summary>
    static readonly string[] Silent = ["Buff_ExtremeEvade_EnergyAdd", "Buff_Lacrimosa_BranchBurningLife", "Buff_HealAll_Effect_SLY", "Buff_Guide_AddYSZ", "Buff_Guide_ReduceYSZ", "buff_boss_04_SpeakerByPlayer"];

    public static bool Run(GameDataManager data, Action<string> log, string? official)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        var player = new PlayerProfile(1, 1, "10,20,30|0,0,0|1,1,1", "") { RoleLevel = 30, Map = QuestSystem.BigWorld };
        Lessons(data, player, Expect, log);
        Rewards(data, player, Expect);
        Gauges(data, Expect);
        if (official is not null) Official(data, official, Expect, log);
        foreach (string f in failures.Take(60)) log("  FAIL " + f);
        log($"teach check: {(failures.Count == 0 ? "PASS" : failures.Count + " failures")}");
        return failures.Count == 0;
    }

    static void Lessons(GameDataManager data, PlayerProfile start, Action<bool, string> expect, Action<string> log)
    {
        var random = new Random(3);
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        int stages = 0, steps = 0, messages = 0, ended = 0;
        var kinds = new HashSet<string>();
        expect(data.Teach.Lessons.Count > 0, "lessons");
        foreach (var lesson in data.Teach.Lessons.Values)
        {
            var who = start;
            TeachSystem.Run? run = null;
            double clock = 100;
            long ms = 1000;
            void Keep(Outcome? o)
            {
                if (o is null) return;
                if (o.Player is not null) who = o.Player;
                foreach (var m in o.Messages) { Write(m); messages++; }
            }
            Outcome Send(int function, int type = 0, params Wrapper[] values)
            {
                var w = new BitWriter();
                if (function == CloneSystem.RequestFn) OpActivitySystem.HottaMessage(function, type, values).Args(new RpcWriter(w));
                var step = TeachSystem.Handle(data, who, 4, function, new RpcReader(new BitReader(w.ToRawBytes()), w.Position), run, Role, clock, ms, now, random)!.Value;
                run = step.Run;
                Keep(step.Outcome);
                return step.Outcome;
            }
            Outcome Enter(int activity) => Send(CloneSystem.RequestFn, 0x4C, Wrapper.Name(lesson.CloneId), Wrapper.Int32(activity), Wrapper.Enum(7), Wrapper.Name(lesson.Id));

            expect(data.World.Trials.ContainsKey(lesson.Trial), $"{lesson.Id}: team {lesson.Trial}");
            expect(data.Teach.Enemies.GetValueOrDefault(lesson.Group) > 0, $"{lesson.Id}: enemies {lesson.Group}");
            expect(Enter(-1).Player is not null && run is not null, $"{lesson.Id}: enters");
            if (run is null) continue;
            expect(TeachSystem.Of(who).Inside == lesson.Id && lesson.Trial.Equals(QuestSystem.Trial(data, who)?.TrialId, StringComparison.OrdinalIgnoreCase), $"{lesson.Id}: its team {lesson.Trial}, {QuestSystem.Trial(data, who)?.TrialId}");
            expect(TeachSystem.Out(who) is var closed && closed.Transform == start.Transform && closed.Map == start.Map && QuestSystem.Trial(data, closed) is null, $"{lesson.Id}: an account closed inside comes back");
            expect(Enter(-1).Player is null, $"{lesson.Id}: enters twice");
            Keep(new Outcome(who, "login", TeachSystem.Login(who, run)));
            for (int attempt = 0; attempt < 2; attempt++) // the second time after asking to begin again in the middle
            {
                Send(CloneSystem.RequestFn, 0x5C);
                expect(run!.Goal is not null, $"{lesson.Id}: begins");
                int limit = 0, last = -1;
                bool cut = false;
                while (!run.Finished && limit++ < 6000)
                {
                    clock += 0.25; ms += 600; steps++;
                    if (run.Index != last) { last = run.Index; stages++; kinds.Add(run.Lesson.Stages[last].Kind); }
                    if (attempt == 0 && run.Index == lesson.Stages.Count / 2 && lesson.Stages.Count > 1) { Send(CloneSystem.RequestFn, 0x51); cut = true; expect(run.Goal is null && run.Buffs.Count == 0, $"{lesson.Id}: again"); break; }
                    if (TeachSystem.Due(run, clock)) { Keep(TeachSystem.Tick(data, who, run, Role, clock, ms, now, random)); continue; }
                    Play(data, run, f => Keep(f(who)), (part, detail) => Send(CloneSystem.RequestFn, 0x53, Wrapper.Int32(part), Wrapper.Bool(true), Wrapper.Int32(detail)), clock, ms, now, random);
                }
                if (cut) continue;
                expect(run.Finished, $"{lesson.Id}: stops in stage {run.Index} ({run.Goal?.Stage.Kind}: {string.Join(",", run.Goal?.Counts() ?? [])})");
                break;
            }
            if (run!.Finished) ended++;
            expect(TeachSystem.Of(who).Finished.Contains(lesson.Id) == run.Finished, $"{lesson.Id}: noted");
            expect(run.Buffs.Count == 0, $"{lesson.Id}: leaves effects behind");
            Keep(TeachSystem.Defeated(data, who, run, 99, Role, clock, now, random));
            var gone = Send(CloneSystem.ExitFn);
            expect(run is null && gone.Messages.OfType<TransferOrder>().Single().Point is { Level: QuestSystem.BigWorld } at && at.Transform == start.Transform && TeachSystem.Of(who).Inside == "" && QuestSystem.Trial(data, who) is null, $"{lesson.Id}: leaves");
        }
        log($"teach check: {ended} of {data.Teach.Lessons.Count} lessons to the end, {stages} stages of {kinds.Count} kinds, {steps} steps, {messages} messages");

        static void Write(Outgoing message)
        {
            var w = new RpcWriter(new BitWriter());
            switch (message)
            {
                case StateRpc m: m.Args(w); break;
                case ControllerRpc m: m.Args(w); break;
                case ObjectRpc m: m.Args(w, 77); break;
            }
        }
    }

    /// <summary>What the player would do now, as the client tells it or as the server sees it.</summary>
    internal static void Play(GameDataManager data, TeachSystem.Run r, Action<Func<PlayerProfile, Outcome?>> keep, Action<int, int> tell, double clock, long ms, DateTimeOffset now, Random random)
    {
        if (r.Active().FirstOrDefault() is not { } goal) return; // a part that waits
        var s = goal.Stage;
        int at = goal.FirstOpen;
        void Report() => tell(Math.Max(0, Array.IndexOf(r.Goal!.Parts, goal)), Math.Max(0, at));
        if (s.Kind is "TriggerReaction" or "Character_Xun_3_TriggerReaction" or "Reaction_Type1" or "Reaction_Type2") keep(p => TeachSystem.Reacted(data, p, r, s.Reactions.FirstOrDefault(1), Role, clock, now, random));
        else if (s.Kind == "Reaction_MonsterAllDead") keep(p => TeachSystem.Defeated(data, p, r, 1, Role, clock, now, random));
        else if (s is { Kind: "AttributeChange", Attribute: "Attribute_Heterochrome" }) keep(p => TeachSystem.Filled(data, p, r, 100, Role, clock, now, random));
        else if (s is { Kind: "AttributeChange", Attribute: "Attribute_Unbal" }) keep(p => TeachSystem.Broke(data, p, r, Role, clock, now, random));
        else if (s.Kind == "ChangeCharacter") keep(p => TeachSystem.Changed(data, p, r, Role, clock, now, random));
        else if (s.Kind == "StealGaCount") keep(p => TeachSystem.Stole(data, p, r, s.Steal, Role, clock, ms, now, random));
        else if (at < 0 || at >= s.Details.Count) Report();
        else if (s.Details[at] is var d && s.Server && d.Effect.Length > 0) keep(p => TeachSystem.Given(data, p, r, d.Effect, Role, clock, ms, now, random));
        else if (d.Abilities.Count > 0 && d.When is "Trigger" or "None" or "NoneAndTrigger" or "End")
        {
            int before = goal.Left[at], late = r.Late.Count;
            string section = d.Sections.FirstOrDefault(x => x != "Default") ?? "";
            keep(p => TeachSystem.Used(data, p, r, d.When == "Trigger" ? TeachSystem.Act.Section : TeachSystem.Act.Next, d.Abilities[0], section, Role, clock, ms, now, random));
            if (d.When == "End") keep(p => TeachSystem.Used(data, p, r, TeachSystem.Act.End, d.Abilities[0], section, Role, clock, ms, now, random));
            if (!goal.Done && goal.Left[at] == before && r.Late.Count == late) Report(); // only the client sees it
        }
        else Report();
    }

    static void Rewards(GameDataManager data, PlayerProfile player, Action<bool, string> expect)
    {
        var random = new Random(3);
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        PlayerProfile Done(int count, int claimed = 0) => player with { Events = EventSystem.Of(player) with { Teach = PlayerTeach.Empty with { Finished = [.. data.Teach.Lessons.Keys.Take(count)], Claimed = claimed } } };
        Outcome Claim(PlayerProfile p) => TeachSystem.Handle(data, p, 4, TeachSystem.AwardFn, new RpcReader(new BitReader([]), 0), null, Role, 1, 1, now, random)!.Value.Outcome;
        expect(data.Teach.Guide.Count > 0 && Claim(player).Player is null, "reward without a lesson");
        var first = data.Teach.Guide.OrderBy(a => a.Count).First();
        expect(TeachSystem.Ready(data, Done(first.Count)).Count > 0 && Claim(Done(first.Count)) is { Player: { } paid } && TeachSystem.Ready(data, paid).Count == 0 && Claim(paid).Player is null, "first reward, once");
        int most = data.Teach.Guide.Max(a => a.Count);
        expect(most <= data.Teach.Lessons.Count && Claim(Done(most)) is { Player: { } all } && TeachSystem.Of(all).Claimed == data.Teach.Guide.Max(a => a.Index), "every reward together");
        bool Marked(PlayerProfile p) => RedPointSystem.Marks(data, p, now).Any(m => m.Type == "Redpoint.AdventureManual.Teaching.Award");
        expect(FunctionUnlockSystem.UnlockedFunctions(data, player).Contains("AdventureTeach") && FunctionUnlockSystem.UnlockedFunctions(data, player).Contains("AdventureManual"), "the lessons are open at level 30");
        expect(Marked(Done(first.Count)) && !Marked(player) && !Marked(Claim(Done(first.Count)).Player!), "red mark of the lessons");
        foreach (var task in data.World.GuideTasks.Where(t => t.Objective == "FinishedTrialTeach"))
            expect(GuideTasks.Count(Done(task.Amount), task, data) >= task.Amount && GuideTasks.Count(player, task, data) == 0, $"guide {task.Id}");
        expect(data.World.GuideTasks.Count(t => t.Objective == "FinishedTrialTeach") == 3, "guide tasks of the lessons");

        // The button of the event page (721, type 9): only what was tried there, and once.
        var page = OpActivitySystem.Offered(data, player, now).First(e => e.Type == "LotteryActivity" && e.State == OpActivitySystem.Running);
        var trial = TeachSystem.PageOf(data, player, now)!.Value;
        string who = trial.Characters.First(data.Teach.Page.ContainsKey);
        Outcome Ask(PlayerProfile p, string id, int number, int type = 9)
        {
            var w = new BitWriter();
            OpActivitySystem.HottaMessage(OpActivitySystem.RequestFn, type, Wrapper.Int32(number), Wrapper.Name(id)).Args(new RpcWriter(w));
            return TeachSystem.Handle(data, p, 4, OpActivitySystem.RequestFn, new RpcReader(new BitReader(w.ToRawBytes()), w.Position), null, Role, 1, 1, now, random)!.Value.Outcome;
        }
        var tried = player with { Events = EventSystem.Of(player) with { Teach = PlayerTeach.Empty with { Page = page.Id, Tried = [who], Paid = [] } } };
        var asked = Ask(tried, who, page.Id);
        expect(asked.Player is { } got && got != tried && TeachSystem.Of(got).Paid!.SequenceEqual([who]) && asked.Messages.Count > 0 && Ask(got, who, page.Id).Player is null, $"reward of the page: {asked.Description}");
        foreach (var (id, count) in data.Teach.Page[who])
            expect(asked.Messages.Count > 0 && Has(asked.Player!, id) - Has(tried, id) == count, $"the page gives {count} of {id}");
        expect(Ask(player, who, page.Id).Player is null && Ask(tried, who, page.Id + 5).Player is null && Ask(tried, "9999", page.Id).Player is null && Ask(tried, who, page.Id, 8).Player is null, "the page gives what it should not");
        static long Has(PlayerProfile p, string id) => (p.Items ?? []).Where(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);

        // A map without its package would load the city again (E-32).
        foreach (string map in data.Clones.Clones.Values.Select(c => c.Map).Append(TeachTables.Map).Append(CloneTables.House).Distinct())
            expect(map is "" or QuestSystem.BigWorld || data.World.Levels.ContainsKey(map), $"map {map} has no package");
        // The mark of the abyss: from the moment that a task is done until it is claimed.
        bool Abyss(PlayerProfile p) => RedPointSystem.Marks(data, p, now).Contains(("Redpoint.ActivityAwardMain.ConfigActivity.AbyssCommon", "None"));
        var season = data.Abyss.Seasons.Values.First(s => s.Always);
        var won = player with { Events = EventSystem.Of(player) with { Abyss = PlayerAbyss.Empty with { Seasons = [new PlayerAbyssSeason(season.Id, 0, 0, 0, [.. season.Levels.Select(l => new PlayerAbyssLevel(l.Id, [], [], 7))], [])], Won = [.. season.Levels.Select(l => $"{season.Id}/{l.Id}")] } } };
        expect(FunctionUnlockSystem.UnlockedFunctions(data, player).Contains("Activity") && !Abyss(player), "no mark of the abyss without a result");
        expect(AbyssSystem.HasTasks(data, won) && Abyss(won) && AbyssSystem.HasPrizes(data, won, now), "mark of the abyss");
        var claimed = won with { Events = won.Events! with { Submitted = [.. AbyssSystem.Rows(data, won).Where(r => r.State == 2).Select(r => r.Id)] } };
        expect(!Abyss(claimed), "the mark goes away when it is claimed");
    }

    static void Gauges(GameDataManager data, Action<bool, string> expect)
    {
        var tables = data.Gauges;
        expect(tables.All.Count == 14 && tables.All.Keys.All(k => Gauge.Create(tables, k) is not null), $"gauges: {tables.All.Count}");
        // Each message is read as the client does, with the fields of its own classes: one that it cannot read closes the connection (E-39).
        // f, i: 32 bits; b: a bool; a number: bits of an enum; x: a list or an object, which Mint does not send.
        var fields = new Dictionary<string, string>
        {
            ["1075"] = "f b b x x",
            ["1072"] = "f x",
            ["1057"] = "i",
            ["1042"] = "i f b",
            ["1044"] = "x f 34", // FEllieSpotlightState writes itself: uint32 QRequestId and two bits (client 0x6E52BD0, E-51)
            ["1074"] = "f f b",
            ["1020"] = "i",
            ["1071"] = "i",
            ["1052"] = "f f",
            ["1076"] = "f f",
            ["1078"] = "f 3 2 2 2 i",
            ["1073"] = "f f f f",
            ["1036"] = "x b",
            ["1004"] = "f",
        };
        foreach (string id in tables.All.Keys)
        {
            var kinds = fields[id].Split(' ');
            var w = new BitWriter();
            foreach (var (handle, write) in Gauge.Create(tables, id)!.TakeChanges(all: true)) { w.WritePackedUInt32(handle); write(w); }
            w.WritePackedUInt32(0);
            var r = new BitReader(w.ToRawBytes());
            uint last = 0, next;
            bool read = true;
            while (read && (next = r.ReadPackedUInt32()) != 0)
            {
                read = next > last && next <= kinds.Length && kinds[next - 1] != "x" && r.Position < w.Position;
                if (read) for (int left = kinds[next - 1] switch { "f" or "i" => 32, "b" => 1, var bits => int.Parse(bits) }; left > 0 && (read = r.Position < w.Position); left--) r.ReadBit();
                last = next;
            }
            expect(read && last > 0 && r.Position == w.Position, $"the client cannot read the gauge of {id}");
        }
        // Every field that a gauge says fits in the message, and every name of its tables is an attack or an effect of the game.
        foreach (var row in tables.All.Values)
        {
            foreach (string name in row.Lists.Where(l => l.Key is "Gains" or "Score").SelectMany(l => l.Value.Keys).Where(n => n != "Clean"))
                expect(tables.IndexOf(name) > 0 || data.Kits.Of(name) is not null, $"{row.CharacterId}: {name} is not in the game");
        }
        (Gauge G, Action<double> Wait) New(string id, int awaken = 0, bool playing = true)
        {
            var g = Gauge.Create(tables, id)!;
            double clock = 50;
            g.Is = new(80, (1 << awaken) - 1, playing);
            g.Tick(clock);
            g.SetFight(true);
            return (g, seconds => { for (double t = 0; t < seconds - 1e-6; t += 0.1) g.Tick(clock += 0.1); });
        }
        float Value(Gauge g, uint handle) => Read(g, handle) is { } bits ? BitConverter.UInt32BitsToSingle(bits) : float.NaN;
        int Whole(Gauge g, uint handle) => Read(g, handle) is { } bits ? (int)bits : -1;
        uint? Read(Gauge g, uint handle)
        {
            foreach (var (h, write) in g.TakeChanges(all: true)) if (h == handle) { var w = new BitWriter(); write(w); int n = w.Position; while (w.Position < 32) w.WriteBit(false); return new BitReader(w.ToRawBytes()).ReadUInt32(); }
            return null;
        }
        void Near(float value, float wanted, string what) => expect(Math.Abs(value - wanted) < 0.02f, $"{what}: {value} instead of {wanted}");

        var (moon, wait) = New("1075");
        for (int i = 0; i < 6; i++) moon.Hit("GE_Player_Oneiroi_Melee4_Damage");
        Near(Value(moon, 1), 24, "moon"); moon.Section("GA_Oneiroi_Melee", "Branch"); Near(Value(moon, 1), 4, "moon after a branch");
        moon.Section("GA_Oneiroi_Melee", "Branch"); Near(Value(moon, 1), 4, "a branch without moon");
        moon.Began("GA_Oneiroi_UltraSkill"); ((Gauge.Moon)moon).Skip(); wait(0.1); expect(((Gauge.Moon)moon).Ultimate, "the ultimate of Iroi"); wait(0.6); expect(!((Gauge.Moon)moon).Ultimate && Value(moon, 1) == 0, "the moon drains");
        moon.MateFell(); Near(Value(moon, 1), 20, "a mate fell"); moon.SetFight(false); Near(Value(moon, 1), 0, "out of the fight");

        var (radio, _) = New("1072", playing: false);
        for (int i = 0; i < 4; i++) radio.Hit("GE_Player_Radio072_LTE_Damage"); Near(Value(radio, 1), 100, "frequency"); radio.Ended("GA_Radio072_Skill_Throw_XiaoZhen"); Near(Value(radio, 1), 0, "frequency spent");
        expect(radio.TakeWants() is [{ Effect: "Buff_PlayerRadio072_UnControllState", Remove: false }], "robot alone");

        var (akane, _) = New("1057");
        for (int i = 0; i < 5; i++) akane.Hit("GE_Player_Akane_Melee4_Damage"); expect(Whole(akane, 1) == 30 && akane.TakeWants() is [{ Effect: "Buff_Akane_Skill_insteadSkill", Remove: false }], "full rhythm");
        akane.Began("GA_Akane_Skill_instead"); expect(Whole(akane, 1) == 0 && akane.TakeWants() is [{ Remove: true }], "rhythm spent");

        var (bird, birdWait) = New("1042", playing: false);
        bird.Effect("Buff_BlackBird_Skill_Add", true); Near(Value(bird, 2), 40, "potential"); bird.Effect("Buff_BlackBird042_UltraSkill_Transform", true); bird.Effect("Buff_BlackBird_Skill_Add", true); Near(Value(bird, 2), 40, "no potential while changed");
        expect(Whole(bird, 3) == 1, "changed"); bird.Ask(3, 0); expect(bird.TakeWants() is [{ Effect: "Buff_BlackBird042_UltraSkill_Transform", Remove: true }], "asks to change back");
        bird.TeamHit("GE_Player_BlackBird_Skill_Damage", "1042", "a"); for (int i = 0; i < 20; i++) { bird.TeamHit("x", "1051", "a"); birdWait(1); } expect(Whole(bird, 1) == 5, $"help: {Whole(bird, 1)}");

        var (eri, eriWait) = New("1044");
        eri.Reacted(1); Near(Value(eri, 2), 20, "cheers"); eri.Began("GA_Eri044_Skill"); eri.Moment("Event.Montage.Player.Skill.7"); eri.Ended("GA_Eri044_Skill"); Near(Value(eri, 2), 60, "cheers of the song, once");
        eriWait(2.3); Near(Value(eri, 2), 60, "cheers wait"); eriWait(10); Near(Value(eri, 2), 40, "cheers stay in their stage"); expect(eri.Call("SetCheerValue", 120), "order of a lesson"); Near(Value(eri, 2), 120, "cheers of the lesson");
        // Her spotlight: the client only takes it with the number of its own request, 0 while Mint does not open that count (0x79908A0).
        string Spotlight() { var w = new BitWriter(); eri.TakeChanges(all: true).Single(c => c.Handle == 3).Write(w); var r = new BitReader(w.ToRawBytes()); return $"{w.Position}:{r.ReadUInt32()}:{r.ReadBit()}:{r.ReadBit()}"; }
        expect(Spotlight() == "34:0:False:False", $"spotlight off: {Spotlight()}");
        eri.Began("GA_Eri044_UltraSkill"); expect(Spotlight() == "34:0:True:False", $"spotlight on: {Spotlight()}");
        eriWait(26); expect(Spotlight() == "34:0:False:False", $"spotlight ends: {Spotlight()}");

        var (exe, exeWait) = New("1074");
        for (int i = 0; i < 2; i++) exe.Hit("GE_Player_Exe_Branch_Damage"); Near(Value(exe, 2), 200, "score"); Near(Value(exe, 1), 2 * 1 + 2 * 1.2f, "frames grow with the rank"); exe.Hurt(); Near(Value(exe, 2), 150, "a hit costs score"); expect(exe.Call("ModifyExeFrame", 50), "frames of a lesson");
        exeWait(1); Near(Value(exe, 2), 140, "the score goes down");

        var (haniel, _) = New("1020"); haniel.Ask(1, 4); haniel.Ask(1, 9); expect(Whole(haniel, 1) == 6, "stacks"); haniel.Ask(1, -99); expect(Whole(haniel, 1) == 0, "no stacks");
        var (chaos, _) = New("1071"); chaos.Ask(2, 30); chaos.Ask(1, 50); expect(Whole(chaos, 1) == 30, "sins");

        var (jin, jinWait) = New("1052", 4);
        Near(Value(jin, 1), 120, "time"); jin.Began("GA_Jin_Skill"); Near(Value(jin, 1), 60, "time of a skill"); jinWait(5); Near(Value(jin, 1), 90, "time comes back"); jin.Killed(3); Near(Value(jin, 1), 100, "time of three enemies");
        jinWait(3); jin.Section("GA_Jin_Melee", "Branch1"); jinWait(1); Near(Value(jin, 2), 0, "a plain hit does not stop the time");
        // E-143: the client stops the time 1.433 s into Branch2 and only if nothing was spent yet; it goes on after the attack until Branch3 or until it runs out.
        jin.Section("GA_Jin_Melee", "Branch2"); jinWait(1); Near(Value(jin, 2), 0, "the time is not spent before it stops"); Near(Value(jin, 1), 120, "all the time is there");
        jinWait(0.7); Near(Value(jin, 1), 0, "everything at play"); jin.Ended("GA_Jin_Melee"); jinWait(1); expect(Value(jin, 2) is > 100 and < 120, "the time goes on stopped after the attack");
        jin.Section("GA_Jin_Melee", "Branch3"); jinWait(1); expect(Value(jin, 2) > 90, "not resumed yet"); jinWait(0.8); Near(Value(jin, 2), 0, "the time resumes"); expect(Value(jin, 1) > 80, "what was not spent comes back");
        jin.Reset(); jin.Section("GA_Jin_Melee", "Branch2"); jinWait(0.5); jin.Ended("GA_Jin_Melee"); jinWait(1.5); Near(Value(jin, 2), 0, "an interrupted attack stops nothing");

        var (shinku, _) = New("1076"); shinku.Charged(18); Near(Value(shinku, 1), 18, "rage"); shinku.Effect("Buff_Shinku_Rage", true); shinku.Charged(18); Near(Value(shinku, 1), 0, "rage begins"); Near(Value(shinku, 2), 12, "charge of the skill"); shinku.Effect("Buff_Shinku_Rage", false); Near(Value(shinku, 2), 0, "rage ends");
        // The number next to her face: one charge a second while she does not attack, one more for a perfect dodge, and her strong hit spends them (E-135).
        int Charges(Gauge g) { var w = g.TakeWants(); return w.Any(x => x.Remove) ? -1 : w.Count(x => x is { Effect: "Buff_Shinku_Watch", More: true }); }
        foreach (var (awaken, most) in new[] { (0, 8), (4, 16) })
        {
            var (gaze, calm) = New("1076", awaken); gaze.SetFight(false); gaze.TakeWants();
            calm(1.5); gaze.Hit("GE_Player_Shinku_Melee1_1_Damage"); calm(1.5); expect(Charges(gaze) == 0, "no charges while she attacks");
            calm(1); expect(Charges(gaze) == 1, "first charge"); calm(1); gaze.Dodged(); expect(Charges(gaze) == 2, "a charge of time and another of a dodge");
            for (int i = 0; i < 20; i++) calm(1); expect(Charges(gaze) == most - 3, $"most charges with awakening {awaken}");
            gaze.Hit("GE_Player_Shinku_Watch_Damage"); expect(Charges(gaze) == -1, "charges spent"); calm(1); expect(Charges(gaze) == 0, "a while without charges"); calm(1.5); expect(Charges(gaze) == 1, "charges again");
            gaze.SetFight(true); gaze.SetFight(false); expect(Charges(gaze) == 0, "the end of the fight keeps the charges");
        }

        var (nitsa, _) = New("1078"); expect(nitsa.Call("AddOrRemoveCharge", 100), "charge of a lesson"); expect(Whole(nitsa, 2) == 4 && Whole(nitsa, 6) == 1 && nitsa.TakeWants().Any(w => w is { Effect: "Buff_Nitsa_SuperSkill_into", Remove: false }), "full charge");
        nitsa.Hit("GE_Player_Nitsa_PerfectEvadeAttack_Damage"); Near(Value(nitsa, 1), 100, "no more charge"); nitsa.Ended("GA_Nitsa_Super_Skill_Into"); expect(Whole(nitsa, 2) == 1 && nitsa.TakeWants().Any(w => w is { Effect: "Buff_Nitsa_SuperSkill", Remove: false }), "first improved skill");
        for (int i = 0; i < 3; i++) nitsa.Ended("GA_Nitsa_Super_Skill"); expect(Whole(nitsa, 2) == 5 && Whole(nitsa, 3) + Whole(nitsa, 4) + Whole(nitsa, 5) == 3, "three pieces"); nitsa.Effect("Buff_Nitsa_ClearBlue", true); expect(Whole(nitsa, 2) == 0 && Whole(nitsa, 3) == 0, "pieces spent");

        var (coins, coinsWait) = New("1073", 5); expect(Value(coins, 4) > 500 && Value(coins, 1) == Value(coins, 4), "coins at the start of a fight"); coins.SetFight(false); Near(Value(coins, 1), 0, "coins after it");
        var (poor, poorWait) = New("1073"); poor.Hit("GE_Player_Chiichan073_Melee1_Damage"); float had = Value(poor, 1); expect(had >= 20, $"coins of an attack: {had}"); poor.Effect("Buff_Chiichan073_UltraSkill_BigA", true); poorWait(1); Near(Value(poor, 1), had * 1.21f, "interest");

// What the object of each character gives (E-136).
        var silent = new Dictionary<string, IReadOnlyList<Gauge.Want>>();
        bool Gives(Gauge g, string effect, int times = 1, bool take = true) { if (take) silent[g.Row.CharacterId] = g.TakeWants(); return silent[g.Row.CharacterId].Count(w => !w.Remove && w.Effect == effect) == times; }
        bool Takes(Gauge g, string effect) => silent[g.Row.CharacterId].Any(w => w.Remove && w.Effect == effect);
        // What the awakenings of each one add (E-143).
        bool Scars(Gauge g, string effect) => g.TakeWants().Any(w => w.Enemy == "a" && !w.Remove && w.Effect == effect);
        var (edgar, _) = New("1021", 6); edgar.Is = edgar.Is with { Awaken = 6 }; for (int i = 0; i < 30; i++) edgar.TeamHurt(0.031f); expect(edgar.TakeDeeds().Count == 20, "Edgar's ultimate charges with lost health, up to 20");
        edgar.Began("GA_Edgar_UltraSkill"); edgar.TeamHurt(0.07f); expect(edgar.TakeDeeds().Count >= 2, "and again after using it");
        var (loud, _) = New("1020", 4); loud.Reacted(1); expect(loud.TakeWants().Count == 0, "Haniel without her ultimate"); loud.Effect("Buff_Haniel_Skill_UltraSkill", true); loud.Reacted(1); expect(loud.TakeWants() is [{ Effect: "Buff_Haniel020_Level4_DamageUp" }], "Haniel's reaction");
        var (flower, _) = New("1054", 5); flower.TeamHit("GE_Player_Daffodill_UltraSkill_Damage", "1054", "a"); flower.Unbalanced("a"); expect(Scars(flower, "GE_Player_Daffodill_ExtraUnbalance_Damage"), "Daffodill when it loses its balance"); flower.Unbalanced("b"); expect(!Scars(flower, "GE_Player_Daffodill_ExtraUnbalance_Damage"), "only who she marked");
        var (ink, _) = New("1023", 4); ink.Effect("Buff_CangUltraSkill_Field", true); for (int i = 0; i < 3; i++) ink.Hit("GE_Player_Cang_Melee1_Damage"); expect(ink.TakeDeeds() is [{ What: Gauge.Good.Health }] && ink.TakeWants().Any(w => w.Effect == "Buff_Cang023_Level2_AtkUP"), "words of Cang");
        var (ringer, ringRest) = New("1090", 5); expect(ringer.TakeDeeds() is [{ What: Gauge.Good.Ring, Amount: 100 }], "Elyms begins with the ring full"); ringer.SetFight(false); ringer.SetFight(true); expect(ringer.TakeDeeds().Count == 0, "not twice"); ringRest(31); ringer.SetFight(false); ringer.SetFight(true); expect(ringer.TakeDeeds().Count == 1, "again after its rest");
        var (singer, shineWait) = New("1044", 2); singer.Began("GA_Eri044_UltraSkill"); shineWait(4.3); expect(singer.TakeDeeds() is [{ To: Gauge.To.Team, Amount: 0.02f }, _], "Eri's light heals");
        var (clock, stopWait) = New("1052", 3); clock.Began("GA_Jin_UltraSkill"); expect(clock.TakeWants().Any(w => w.Effect == "Buff_Jin_GiveUlrSubAbility"), "stopped time"); clock.Ended("GA_Jin_UltraSkill"); Near(Value(clock, 1), 120, "the time comes back"); clock.Began("GA_Jin_UltraSkill"); clock.Ended("GA_Jin_UltraSkill"); expect(Value(clock, 1) < 20, "once a minute");
        var (echoes, _) = New("1054"); echoes.MateBegan("GA_Jin_Skill"); expect(Gives(echoes, "Buff_Daffodill_SkillCount", 0), "only a support counts"); echoes.MateBegan("GA_Jin_QTE"); echoes.MateBegan("GA_Jin_QTE"); echoes.MateBegan("GA_Jin_QTE");
        expect(Gives(echoes, "Buff_Daffodill_SkillCount", 3), "supports of the others"); echoes.Began("GA_Daffodill_Skill"); expect(Gives(echoes, "Buff_Daffodill_SkillDamUp", 2) && Takes(echoes, "Buff_Daffodill_SkillCount"), "stronger skill");
        echoes.Ended("GA_Daffodill_Skill"); expect(Gives(echoes, "Buff_Daffodill_SkillDamUp", 0) && Takes(echoes, "Buff_Daffodill_SkillDamUp"), "the skill is over"); echoes.Began("GA_Daffodill_Skill"); expect(Gives(echoes, "Buff_Daffodill_SkillDamUp", 0), "nothing saved");
        foreach (int awaken in new[] { 0, 1 }) { var (keys, _) = New("1021", awaken); keys.MateBegan("GA_Jin_QTE"); expect(Gives(keys, "Buff_Edgar_TreatKey", awaken), $"key with awakening {awaken}"); }
        var (curse, _) = New("1039"); curse.Began("GA_Fadia_UltraSkill"); expect(Gives(curse, "Buff_Fadia_GiveUltraMelee"), "attack of her ultimate"); curse.Began("GA_Fadia_UltraSkill_Melee"); expect(Gives(curse, "Buff_Fadia_GiveUltraMelee", 0) && !Takes(curse, "Buff_Fadia_GiveUltraMelee"), "that attack does not end it"); curse.Began("GA_Fadia_Melee"); expect(Gives(curse, "Buff_Fadia_GiveUltraMelee", 0) && Takes(curse, "Buff_Fadia_GiveUltraMelee"), "another attack ends it");
        var (words, _) = New("1023"); for (int i = 1; i <= 7; i++) words.Hit($"GE_Player_Cang_Melee{i % 5 + 1}_Damage"); words.Hit("GE_Player_Cang_Skill_Damage"); words.Hit("GE_Player_Cang_Skill_Damage"); expect(Gives(words, "Buff_Cang_SpawnWordMelee", 2), "a word every three blows");
        foreach (int awaken in new[] { 0, 3 })
        {
            var (power, rest) = New("1090", awaken); power.Effect("Buff_Elyms_Authority", true); expect(Gives(power, "Buff_Elyms_PowerE2DamUpCnt"), "first step"); power.Effect("Buff_Elyms_Authority", true); expect(Gives(power, "Buff_Elyms_PowerE2DamUpCnt", awaken), "second step");
            power.Began("GA_Elyms_Skill"); expect(Gives(power, "Buff_Elyms_PowerE2DamUp", 1 + awaken), "strength spent"); power.Ended("GA_Elyms_UltraSkillB"); expect(Gives(power, "Buff_Elyms_BackendManagement") && Takes(power, "Buff_Elyms_Authority"), "her ultimate ends the authority"); power.Effect("Buff_Elyms_Authority", false);
            power.Effect("Buff_Elyms_Authority", true); rest(16); power.TakeWants(); power.Began("GA_Elyms_Skill"); expect(Gives(power, "Buff_Elyms_PowerE2DamUp", 0), "strength lost with time");
        }
        var (rank, rankWait) = New("1074", 2); rank.Is = rank.Is with { Passive2 = true }; rankWait(0.1); var first = rank.TakeWants(); expect(first.Any(w => w is { Effect: "Buff_Exe_AtkUpL2", Value: 0.1f }) && first.All(w => w.Effect != "Buff_Exe_ChaosDmgUp_L1"), "first rank");
        for (int i = 0; i < 6; i++) rank.Dodged(); rankWait(0.1); var high = rank.TakeWants(); expect(high.Any(w => w is { Effect: "Buff_Exe_AtkUpL2", Value: 0.2f, More: true }) && high.Any(w => w is { Effect: "Buff_Exe_ChaosDmgUp_L1", Remove: false }), "rank SS"); rankWait(0.1); expect(rank.TakeWants().Count == 0, "the same rank says nothing");
        for (int i = 0; i < 4; i++) rank.Hit("GE_Player_Exe_CloneAtk_Damage"); expect(Gives(rank, "Buff_Exe_DmgUp_Pas2", 2), "two hits of a clone"); rank.SetFight(false); rankWait(0.1); expect(Gives(rank, "Buff_Exe_DmgUp_Pas2", 0) && Takes(rank, "Buff_Exe_DmgUp_Pas2") && Takes(rank, "Buff_Exe_ChaosDmgUp_L1"), "the fight of Exe is over");
        var (plain, plainWait) = New("1074"); plainWait(0.2); plain.Hit("GE_Player_Exe_CloneAtk_Damage"); plain.Hit("GE_Player_Exe_CloneAtk_Damage"); expect(plain.TakeWants().All(w => w.Remove), "Exe without awakenings");
        foreach (int pieces in new[] { 1, 3 })
        {
            var (mind, _) = New("1078", 4); expect(Whole(mind, 2) == 4, "first awakening fills her charge"); mind.Ended("GA_Nitsa_Super_Skill_Into"); for (int i = 0; i < pieces; i++) mind.Ended("GA_Nitsa_Super_Skill"); mind.TakeWants();
            mind.Effect("Buff_Nitsa_ClearBlue", true); expect(Gives(mind, "Buff_Nitsa078_Xinling", pieces) && Gives(mind, "Buff_Nitsa_Level4_DamageUp", pieces, false) && Gives(mind, "Buff_Nitsa_GSkill_AtkUp", 1, false) && Gives(mind, "Buff_Nitsa_GSkill_CritDamageUp", pieces > 1 ? 1 : 0, false) && Gives(mind, "Buff_Nitsa_DamageUpPsychicallyUp", pieces > 2 ? 1 : 0, false), $"{pieces} pieces spent");
        }
        var (soul, _) = New("1078"); soul.Call("AddOrRemoveCharge", 100); soul.Ended("GA_Nitsa_Super_Skill_Into"); soul.Ended("GA_Nitsa_Super_Skill"); soul.Ended("GA_Nitsa_Super_Skill"); soul.MateBegan("GA_Jin_QTE"); expect(Gives(soul, "Buff_Nitsa_PsycheUp", 0), "she is the one who plays");
        soul.Is = soul.Is with { Playing = false }; soul.Swapped(); soul.MateBegan("GA_Jin_QTE"); expect(Gives(soul, "Buff_Nitsa_PsycheUp") && Gives(soul, "Buff_Nitsa078_Hun", 1, false) && Whole(soul, 3) == 1 && Whole(soul, 4) == 0, "last piece first"); soul.MateBegan("GA_Jin_QTE"); soul.MateBegan("GA_Jin_QTE"); expect(Gives(soul, "Buff_Nitsa_PsycheUp") && Whole(soul, 2) == 0, "no pieces left");
        soul.SetFight(false); expect(Gives(soul, "Buff_Nitsa078_Hun", 0) && Takes(soul, "Buff_Nitsa078_Hun") && Takes(soul, "Buff_Nitsa078_Xinling"), "the fight of Nitsa is over");
        var (two, twoWait) = New("1036", 2); twoWait(0.1); expect(Gives(two, "Buff_Zankou_RealDamUp"), "strength of Zankou"); two.Effect("Buff_Zankou_MagicDur", true); twoWait(0.1); expect(Gives(two, "Buff_Zankou_MagicDotDamCritUp") && Takes(two, "Buff_Zankou_RealDamUp"), "magic of Zankou"); two.Reacted(1); expect(Gives(two, "Buff_Zankou_Lv2_ReactionCnt"), "reaction of Zankou");
        var (light, lightWait) = New("1044", 1); light.Is = light.Is with { Current = "1044" }; light.Reacted(1); light.Reacted(1); light.Began("GA_Eri044_UltraSkill"); var lit = light.TakeWants(); expect(lit.Any(w => w is { Effect: "Buff_Player_Eri044_Q_Spotlight", To: Gauge.To.Playing, Value: 75, Seconds: 25 }) && lit.Any(w => w.Effect == "Buff_Player_Eri044_Awaken1_Spotlight_DamageUp"), "spotlight");
        lightWait(5); expect(light.TakeWants().Count == 0, "the light stays");
        for (int i = 0; i < 5; i++) { light.Is = light.Is with { Current = i % 2 == 0 ? "1052" : "1044" }; lightWait(0.1); var moved = light.TakeWants(); expect(i < 3 ? moved.Any(w => w is { Remove: true, To: Gauge.To.Team }) && moved.Any(w => w is { Remove: false, Effect: "Buff_Player_Eri044_Q_Spotlight", Seconds: < 21 }) : moved.Count == 0, $"the light moves {i + 1}"); }
        foreach (int awaken in new[] { 0, 4 }) { var (flock, _) = New("1042", awaken); flock.Hit("GE_Player_BlackBird_Evolve_UltraSkill_Damage"); flock.Hit("GE_Player_BlackBird_Evolve_UltraSkill_Damage"); var all = flock.TakeWants(); expect(all.Count == (awaken == 0 ? 1 : 2) && all.All(w => w.To == Gauge.To.Team && data.Kits.Of(w.Effect) is not null), "Raven strengthens the team"); }
        // Marks on the enemies (F-367).
        var marks = new List<Gauge.Want>();
        List<(string, string?, bool)> Marks(Gauge g) { var all = g.TakeWants().Where(w => w.Enemy is not null).ToList(); marks.AddRange(all); return [.. all.Select(w => (w.Effect, w.Enemy, w.Remove))]; }
        const string Target = "Buff_BlackBird042_Skill_ChangeTarget", Bird = "Buff_BlackBird042_Skill_Bird", Peck = "GE_Player_BlackBird_SkillAssist_Damage";
        var (raven, ravenWait) = New("1042", 0, false); raven.TeamHit("GE_Player_BlackBird_Melee1_Damage", "1042", "a"); expect(Marks(raven).Count == 0, "a plain blow does not mark");
        raven.TeamHit("GE_Player_BlackBird_Skill_Damage", "1042", "a"); expect(Marks(raven).SequenceEqual([(Target, "a", false)]), "mark of Raven");
        raven.TeamHit("x", "1051", "b"); expect(Marks(raven).Count == 0, "birds only on a marked enemy"); raven.TeamHit("x", "1051", "a"); raven.TeamHit("x", "1051", "a"); expect(Marks(raven).SequenceEqual([(Bird, "a", false), (Peck, "a", false)]), "birds of Raven, every two seconds");
        raven.TeamHit(Peck, "1042", "a"); expect(Marks(raven).Count == 0, "the birds do not mark"); for (int i = 0; i < 16; i++) ravenWait(1); raven.TeamHit("x", "1051", "a"); expect(Marks(raven).Count == 0, "the mark ends");
        var (hall, hallWait) = New("1044"); foreach (string e in new[] { "a", "b", "c", "d", "e", "f" }) hall.TeamHit("GE_Player_Eri044_Skill1_Damage", "1044", e);
        var seats = Marks(hall); expect(seats.Count(s => !s.Item3) == 6 && seats.Where(s => s.Item3).Select(s => s.Item2).SequenceEqual(["a"]), "five in the public of Eri"); for (int i = 0; i < 21; i++) hallWait(1); hall.TeamHit("x", "1051", "b"); expect(Value(hall, 2) == 0, "the public leaves");
        var (tone, _) = New("1057"); tone.TeamHit("GE_Player_Akane_Skill_Damage", "1057", "a"); tone.TeamHit("GE_Player_Akane_Skill_Damage", "1057", "b"); const string Sound = "Buff_Akane_Skill_SoundMark"; expect(Marks(tone).SequenceEqual([(Sound, "a", false), (Sound, "a", true), (Sound, "b", false)]), "one enemy with the tone of Akane");
        var (cursed, _) = New("1039"); cursed.TeamHit("GE_Player_Fadia_Skill1_Damage", "1039", "a"); cursed.TeamHit("GE_Player_Fadia_Skill2_Damage", "1039", "a"); cursed.TeamHit("GE_Player_Fadia_UltraSkill1_Damage", "1039", "b"); expect(Marks(cursed).SequenceEqual([("Buff_Fadia_ZhouYin", "a", false)]), "curse of Fadia");
        foreach (int awaken in new[] { 0, 1 })
        {
            var (blue, _) = New("1078", awaken); if (awaken == 0) blue.Call("AddOrRemoveCharge", 100); blue.Ended("GA_Nitsa_Super_Skill_Into"); blue.Ended("GA_Nitsa_Super_Skill"); blue.Is = blue.Is with { Playing = false }; blue.Swapped(); blue.TeamHit("x", "1051", "a"); blue.MateBegan("GA_Jin_QTE");
            expect(Marks(blue).Select(m => m.Item1).SequenceEqual(awaken == 0 ? ["GE_Player_Nitsa_Blur_1_Damage"] : ["Buff_Nitsa_Level1ResistPsyche", "GE_Player_Nitsa_Blur_1_Damage"]), $"piece of Nitsa with awakening {awaken}");
        }
        var (linko, linkoWait) = New("1072", 0, false); linko.TeamHit("GE_Player_Jin_QTE_Damage", "1052", "a"); expect(Marks(linko).Count == 0, "Linko without her skill");
        linko.Effect("Buff_Player_Radio072_SkillEffect", true); linko.TeamHit("GE_Player_Jin_Melee1_Damage", "1052", "a"); linko.TeamHit("GE_Player_Radio072_QTE_Damage", "1072", "a"); expect(Marks(linko).Count == 0, "only the support of the others");
        linko.TeamHit("GE_Player_Jin_QTE_Damage", "1052", "a"); linko.TeamHit("GE_Player_Jin_QTE_Damage", "1052", "a"); var tuned = Marks(linko); expect(tuned.Count == 6 && tuned.All(m => m.Item2 == "a") && tuned.Any(m => m.Item1 == "Buff_Player_Radio072_TriggerSkillLTE_AOE"), $"support with the skill of Linko: {tuned.Count}");
        linko.Effect("Buff_Player_Radio072_SkillEffect", false); linko.Effect("Buff_PlayerRadio072_UltralSkill_UISlot", true); linkoWait(1); linko.TeamHit("GE_Player_Jin_QTE_Damage", "1052", "a"); expect(Marks(linko).Count == 5, "support with the ultimate of Linko");
        foreach (var w in marks) expect(data.Gauges.PackageOf(w.Effect) is not null, $"{w.Effect} is not in the game");
        {
            // The sizes are those of the 192 of the client: 1845 bits = 2 x 228 + 1 + 1088 of the path + 1 + 299 of the data.
            var enemy = new BitWriter(); enemy.WriteBit(false); enemy.WriteBit(false); enemy.WriteBit(false); for (int i = 0; i < 28; i++) enemy.WriteByte((byte)(i * 7 + 1));
            var foe = CombatSystem.ReadCharacter(new BitReader(enemy.ToRawBytes())); var she = CombatSystem.Named("1042");
            expect(foe.Bits == 227 && CombatSystem.ReadCharacter(new BitReader(she.Raw)) is { CharacterId: "1042" } back && back.Bits == she.Bits, "who takes part in a mark");
            foreach (bool remove in new[] { false, true })
            {
                var w = new BitWriter(); CombatSystem.WriteMark(w, foe, she, 300, remove); var r = new BitReader(w.ToRawBytes());
                expect(r.ReadBit() && CombatSystem.ReadCharacter(r).Key == foe.Key && r.ReadBit() && CombatSystem.ReadCharacter(r).CharacterId == "1042" && r.ReadBit() && r.ReadPackedUInt64() == 300 && r.ReadBit() && w.Position - r.Position == (remove ? 32 : 299), $"message of a mark ({remove})");
            }
        }
        // Every effect named by the rules is in the tables of the game.
        foreach (var w in silent.Values.SelectMany(l => l).Concat(lit)) expect(data.Kits.Of(w.Effect) is not null, $"{w.Effect} is not in the game");

        var (magic, _) = New("1036"); magic.Effect("Buff_Zankou_MagicDur", true); expect(Whole(magic, 2) == 1, "magician");
        var (blood, bloodWait) = New("1004"); blood.Dealt("GE_Player_Lacrimosa_Blood_Damage", 800); blood.Dealt("GE_Player_Lacrimosa_Melee1_Damage", 5); Near(Value(blood, 1), 800, "blood"); bloodWait(3.2); Near(Value(blood, 1), 0, "blood taken back");
    }

    static void Official(GameDataManager data, string path, Action<bool, string> expect, Action<string> log)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = json.RootElement;
        int effects = 0, read = 0, known = 0, several = 0;
        foreach (var (function, list) in new[] { (AbilitySystem.ApplyEffectFn, "apply"), (AbilitySystem.RemoveEffectFn, "remove") })
            foreach (var row in root.GetProperty(list).EnumerateArray())
            {
                effects++;
                if (AbilitySystem.ReadEffect(function, Convert.FromHexString(row[1].GetString()!), 0, row[0].GetInt32()) is not { } request || request.Effect is null && request.Guid == 0) { expect(false, $"{list}: {row[1]}"); continue; }
                read++;
                if (request.Times > 1) several++;
                if (request.Effect is { } name) { if (data.Kits.Of(AbilitySystem.ClassOf(name)) is not null) known++; else expect(Silent.Contains(AbilitySystem.ClassOf(name)), $"effect {AbilitySystem.ClassOf(name)} is not in the tables"); }
            }
        int grants = 0, equal = 0;
        foreach (var row in root.GetProperty("grants").EnumerateArray())
        {
            byte[] bytes = Convert.FromHexString(row[1].GetString()!);
            int bits = row[0].GetInt32();
            var r = new BitReader(bytes);
            var list = new List<(int, int, ulong, int, int)>();
            ulong pawn = 0;
            int to, from;
            List<int> gone;
            try
            {
                if (!r.ReadBit()) continue;
                to = r.ReadInt32(); from = r.ReadInt32();
                int removed = r.ReadInt32(), added = r.ReadInt32();
                gone = [.. Enumerable.Range(0, removed).Select(_ => r.ReadInt32())];
                for (int i = 0; i < added; i++)
                {
                    int id = r.ReadInt32(), handle = 0, level = 0, input = 0; ulong cdo = 0;
                    if (!r.ReadBit()) throw new InvalidDataException();
                    for (uint field = r.ReadPackedUInt32(); field != 0; field = r.ReadPackedUInt32())
                        switch (field)
                        {
                            case 1: handle = r.ReadInt32(); break;
                            case 2: cdo = r.ReadPackedUInt64(); break;
                            case 3: level = r.ReadInt32(); break;
                            case 4: input = r.ReadInt32(); break;
                            case 5: pawn = r.ReadPackedUInt64(); break;
                            case 6: r.ReadBit(); break;
                            default: throw new InvalidDataException();
                        }
                    list.Add((id, handle, cdo, input, level));
                }
                if (r.Position != bits) continue;
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentOutOfRangeException or IndexOutOfRangeException) { continue; }
            grants++;
            var w = new BitWriter();
            WorldServer.WriteAbilityGrant(w, pawn, list, to, from, gone);
            var mine = new BitReader(w.ToRawBytes()) { Position = 7 };
            int size = (int)mine.ReadPackedUInt32();
            bool same = size == bits;
            var again = new BitReader(bytes);
            for (int i = 0; i < size && same; i++) same = mine.ReadBit() == again.ReadBit();
            if (same) equal++;
        }
        foreach (var row in root.GetProperty("stolen").EnumerateArray())
        {
            byte[] bytes = Convert.FromHexString(row.GetString()!);
            var r = new BitReader(bytes) { Position = 25 };
            ulong ability = r.ReadPackedUInt64(); r.Position += 16;
            float scale = BitConverter.UInt32BitsToSingle(r.ReadUInt32()); ulong avatar = r.ReadPackedUInt64(); float attack = BitConverter.UInt32BitsToSingle(r.ReadUInt32());
            var w = new BitWriter();
            AbilitySystem.WriteStolen(w, ability, scale, avatar, attack);
            var (mine, theirs) = (new BitReader(w.ToRawBytes()), new BitReader(bytes) { Position = 24 });
            bool same = w.Position == r.Position - 24;
            for (int i = 0; i < w.Position && same; i++) same = mine.ReadBit() == theirs.ReadBit();
            expect(same, $"stolen ability {row}");
        }
        // The gauges, from the numbers of each official message: the same bits.
        int gauges = 0;
        foreach (var who in root.GetProperty("gauges").EnumerateObject())
            foreach (var row in who.Value.EnumerateArray())
            {
                byte[] bytes = Convert.FromHexString(row[2].GetString()!);
                var r = new BitReader(bytes) { Position = 1 };
                var fields = new List<(uint, Action<BitWriter>)>();
                for (uint handle = r.ReadPackedUInt32(); handle != 0; handle = r.ReadPackedUInt32())
                {
                    bool real = who.Name != "1036" && handle == 1;
                    uint value = real ? r.ReadUInt32() : r.ReadBit() ? 1u : 0;
                    fields.Add((handle, w => { if (real) w.WriteUInt32(value); else w.WriteBit(value != 0); }));
                }
                var own = Gauge.Create(data.Gauges, who.Name)!.TakeChanges(all: true).ToDictionary(c => c.Handle, c => { var w = new BitWriter(); c.Write(w); return w.Position; });
                var out_ = new BitWriter();
                out_.WriteBit(false);
                bool fits = true;
                foreach (var (handle, write) in fields) { out_.WritePackedUInt32(handle); int from = out_.Position; write(out_); fits &= own.GetValueOrDefault(handle) == out_.Position - from; }
                out_.WritePackedUInt32(0);
                expect(fits && out_.Position == row[1].GetInt32() && out_.ToRawBytes().AsSpan(0, bytes.Length).SequenceEqual(bytes), $"gauge of {who.Name}: {row[2]}");
                gauges++;
            }
        expect(read == effects && grants > 0 && equal == grants, $"effects {read} of {effects}, grants {equal} of {grants}");
        log($"teach check: official effects read {read} of {effects} ({known} with name, {several} with several at once), grants {equal} of {grants}, gauges {gauges}");
    }
}
