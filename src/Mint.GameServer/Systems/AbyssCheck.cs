using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>The abyss without a client (F-254).</summary>
internal static class AbyssCheck
{
    // AbyssCloneDataArray of an official login (782 bits).
    const string OfficialSeasons = "02001a00000082c4f2e6e6be86dedadadedc0000000000d00700000000000000000000040002000000000000000000000028000000000000000000000000000000c000000020482c6f6e0e20020000007d0000000000000000000000000000000000";

    public static void Run(GameDataManager data, PlayerProfile p, Action<bool, string> expect)
    {
        var t = data.Abyss;
        var random = new Random(5);
        var now = new DateTimeOffset(2026, 12, 23, 11, 0, 0, TimeSpan.Zero);
        expect(t.Seasons.Count == 20 && t.Tasks.Count == 14 && t.Seasons.Values.All(s => s.Cards.Count == 29 && s.Levels.Count >= 10 && s.Points == 1000), "abyss tables");
        foreach (var s in t.Seasons.Values)
        {
            foreach (var l in s.Levels)
                expect(l.First.Count is > 0 and <= 10 && (l.OnlyHalf || l.Second.Count is > 0 and <= 10) && l.Seconds == 600 && l.Conditions.Select(c => c.Index).SequenceEqual([1, 2, 3])
                    && (l.ThreeLines || l.First.Concat(l.Second).All(g => t.Enemies.GetValueOrDefault(g) > 0)), $"waves of {s.Id} {l.Id}");
            foreach (string drop in s.Prizes.Select(x => x.Drop).Distinct())
                expect(RewardSystem.Resolve(data, drop, 40, data.WorldLevel(40), random) is { Count: > 0 }, $"prize {drop}");
            expect(s.Levels.All(l => l.Drop is "" or "None" || t.FirstPrizes.GetValueOrDefault(l.Drop) is { Count: > 0 }), $"first prizes of {s.Id}");
        }
        foreach (string layer in new[] { AbyssSystem.FirstLayer, AbyssSystem.SecondLayer }) expect(data.World.LayerNames.ContainsKey(layer), $"layer {layer}");
        foreach (string way in new[] { AbyssSystem.Start, AbyssSystem.Outside }) expect(TutorialSystem.Transfer(data, way, 0) is not null, $"transfer {way}");
        expect(AbyssSystem.Open(data, "Abyss_16", now) && AbyssSystem.Open(data, "Abyss_Common", now) && !AbyssSystem.Open(data, "Abyss_17", now) && AbyssSystem.Open(data, "Abyss_17", now.AddDays(8))
            && AbyssSystem.Open(data, "Abyss_1", now.AddDays(14 * 4)), "calendar of the seasons");
        expect(AbyssSystem.Events(data, now).Select(e => (e.Custom, e.State)).SequenceEqual([("Abyss_16", 2), ("Abyss_17", 1), ("Abyss_18", 1)]), "seasons in the limited tab");

        var bits = new BitWriter();
        AbyssSystem.WriteSeasons(bits, [new("Abyss_Common", 0, 1000, 0, [new(1, [], [], 0), new(10, [], [], 0)], []), new("Abyss_16", 0, 1000, 0, [], [])]);
        expect(OfficialSeasons.StartsWith(Convert.ToHexString(bits.ToRawBytes()), StringComparison.OrdinalIgnoreCase) && bits.Position == 782, $"seasons as in the official login: {bits.Position} {Convert.ToHexString(bits.ToRawBytes())}");

        string[] names = [.. data.Characters.Keys.Take(6)];
        var who = p with { RoleLevel = 40, Characters = [.. names.Select(id => new PlayerCharacter(id))], Events = null };
        AbyssSystem.Run? run = null;
        double clock = 1000;
        PlayerAbyssTeam Team(int half, string card, params string[] ids) => new([.. ids.Select((id, i) => new PlayerAbyssMember(i, id))], card, half);
        PlayerAbyssTeam[] both = [Team(1, "None", names[0], names[1]), Team(2, "None", names[2], names[3])];
        var read = AbyssSystem.ReadTeams(AbyssSystem.Teams(both).Data);
        expect(read.Count == 2 && read[1].Half == 2 && read[1].Members[1] is { Slot: 1 } m && m.Character == names[3], "teams there and back");

        Outcome Keep(Outcome outcome)
        {
            if (outcome.Player is not null) who = AccountSystem.AfterChange(data, who, outcome, random).Player!;
            return outcome;
        }
        Outcome Ask(int type, params Wrapper[] values)
        {
            var w = new BitWriter();
            new RpcWriter(w).Enum(type, 5).Wrappers(values);
            var step = AbyssSystem.Handle(data, who, 4, AbyssSystem.RequestFn, new RpcReader(new BitReader(w.ToRawBytes()), w.Position), run, clock, now, random)!.Value;
            run = step.Run;
            return Keep(step.Outcome);
        }
        Outcome Into(string season, int level, PlayerAbyssTeam[] teams, int type = 1) => Ask(type, Wrapper.Name(season), Wrapper.Int32(level), AbyssSystem.Teams(teams));
        List<int> Replies(Outcome? o) => [.. (o?.Messages ?? []).OfType<StateRpc>().Where(x => x.Function == AbyssSystem.ReplyFn).Select(x =>
        {
            var w = new BitWriter();
            x.Args(new RpcWriter(w));
            return new RpcReader(new BitReader(w.ToRawBytes()), w.Position).Enum(5);
        })];
        bool Has(Outcome? o, params int[] types) => types.All(Replies(o).Contains);
        Outcome? Fall() => AbyssSystem.Defeated(data, who, run!, t.Enemies[run!.Waves[run.Wave - 1]], clock, now, random) is { } o ? Keep(o) : null;
        PlayerAbyssLevel Level(string season, int level) => AbyssSystem.Of(who).Seasons.First(s => s.Id == season).Levels.First(l => l.Id == level);
        void Half() { while (run!.Fighting) { clock += 5; Fall(); } }

        expect(Into("Abyss_17", 1, both).Messages.Count == 1 && run is null && Into("Abyss_16", 2, both).Messages.Count == 1 && run is null, "closed season and level");
        expect(Into("Abyss_16", 1, [both[0], Team(2, "None", names[0])]) is { Messages.Count: 1 } && Into("Abyss_16", 1, [both[0]]) is { Messages.Count: 1 } && run is null, "teams that cannot be");
        expect(Ask(3).Player is null && Ask(12).Player is null, "nothing to do outside");

        var entered = Into("Abyss_16", 1, both);
        expect(Has(entered, 22, 14) && entered.Messages.OfType<LayerRpc>().Count() == 1 && run is { Stage: 0 }, "into the abyss");
        expect(AbyssSystem.Out(data, AbyssSystem.Mark(who, true)) is { Map: null } left && left.Transform!.StartsWith("-29712", StringComparison.Ordinal), "an account closed inside comes back to the station");
        expect(Ask(22).Messages.Count == 1 && Has(Ask(4), 4) && run!.Party.SequenceEqual(names[..2]), "first team");
        bool second = !run!.Level.OnlyHalf;
        expect(Ask(14).Player is null && Has(Ask(3), 5, 6) && run is { Fighting: true, Wave: 1 } && Ask(3).Player is null, "first wave");
        expect(AbyssSystem.Tick(data, who, run, clock + 1, now, random) is null, "the clock runs");
        Half();
        if (second)
        {
            double leftover = run.Seconds;
            expect(run is { Stage: 0, Over: false } && Ask(3).Player is null && Has(Ask(15), 14) && Ask(16).Messages.OfType<LayerRpc>().Count() == 1, "between both halves");
            clock += 60;
            expect(Has(Ask(14), 4, 5, 6) && run!.Party.SequenceEqual(names[2..4]) && Math.Abs(run.Ends - clock - leftover) < 0.01, "the clock waits for the second half");
            Half();
        }
        expect(run is { Over: true, Won: true, Choosing: false } && Level("Abyss_16", 1) is { Stars: 0b1110, Pass.Count: 2 } && AbyssSystem.Passed(who, "Abyss_16", 1), "level won with three stars");

        // Again, slower: the player chooses.
        var again = Ask(6, Wrapper.Bool(false));
        expect(Has(again, second ? 15 : 16) && (!second || Ask(3).Player is null && Ask(7, Wrapper.Bool(false)).Messages.OfType<TransferOrder>().Any()) && run is { Stage: 1, Half: 1, Rest: true, Over: false } && run.Conditions.Values.All(v => v == 0), "the level again");
        Ask(3);
        clock += 450;
        expect(AbyssSystem.Tick(data, who, run!, clock, now, random) is { } lost && Has(lost, 11) && run!.Conditions.Values.Count(v => v == 1) == 2, "two stars lost");
        Ask(11);
        double stopped = run!.Seconds;
        clock += 1000;
        expect(AbyssSystem.Tick(data, who, run, clock, now, random) is null && Math.Abs(stopped - 150) < 0.01, "the clock stops while asking");
        Ask(5);
        expect(run is { Fighting: false, Stage: 1, Half: 1 }, "the half again");
        Ask(3); clock += 450; AbyssSystem.Tick(data, who, run, clock, now, random);
        Half();
        if (second) { Ask(15); Ask(16); Ask(14); Half(); }
        expect(run is { Choosing: true, NewStars: 0b10 } && Level("Abyss_16", 1).Stars == 0b1110, "the older result waits");
        expect(Ask(18, Wrapper.Name("Abyss_16"), Wrapper.Int32(1), Wrapper.Bool(false)).Player is not null && Level("Abyss_16", 1).Stars == 0b1110 && Ask(18, Wrapper.Name("Abyss_16"), Wrapper.Int32(1), Wrapper.Bool(true)).Player is null, "the older result stays");

        // Next level, and out of time.
        expect(Has(Into("Abyss_16", 2, both, 8), 17) && run!.Level.Id == 2, "next level");
        Ask(6, Wrapper.Bool(true));
        if (run!.Changing) Ask(7, Wrapper.Bool(true));
        expect(run is { Stage: 1, Scene: 1 } && Ask(3).Player is not null, "the next level begins");
        clock += 601;
        var late = AbyssSystem.Tick(data, who, run, clock, now, random);
        expect(Has(late, 10, 11) && run is { Over: true, Won: false } && run.Conditions.Values.All(v => v == 1) && Fall() is null && AbyssSystem.Of(late!.Player!).Won.Count == 1, "out of time");
        expect(Ask(12) is { Player: not null } gone && gone.Messages.OfType<TransferOrder>().Count() == 0 && run is null, "out by the door");

        // The first levels of the season that is always open have one half and a prize for the first victory.
        expect(Has(Into("Abyss_Common", 1, [both[0]]), 22, 14) && run!.Level.OnlyHalf, "a level of one half");
        long gold = who.Items?.Where(i => i.ItemId == "Gold").Sum(i => i.Amount) ?? 0;
        Ask(4); Ask(3); Half();
        expect(run is { Over: true, Won: true } && Ask(14).Player is null && (who.Items?.Where(i => i.ItemId == "Gold").Sum(i => i.Amount) ?? 0) - gold == 20000, "first victory paid");
        Ask(12);

        // Prizes, cards and tasks.
        expect(Ask(2, Wrapper.Name("Abyss_16")) is { Player: not null } prize && Has(prize, 2) && AbyssSystem.Of(who).Seasons.First(s => s.Id == "Abyss_16").Taken == 0b10 && Ask(2, Wrapper.Name("Abyss_16")).Player is null, "prize of three stars");
        string card = t.Seasons["Abyss_16"].Cards.MaxBy(c => c.Value.Price).Key;
        int price = t.Seasons["Abyss_16"].Cards[card].Price;
        expect(Into("Abyss_16", 2, [Team(1, card, names[0]), both[1]]).Messages.Count == 1, "a card that is not bought");
        expect(Has(Ask(9, Wrapper.Name("Abyss_16"), Wrapper.Name(card)), 18) && AbyssSystem.Of(who).Seasons.First(s => s.Id == "Abyss_16").Points == 1000 - price && Ask(9, Wrapper.Name("Abyss_16"), Wrapper.Name(card)).Player is null, "card bought");
        expect(Has(Into("Abyss_16", 2, [Team(1, card, names[0]), both[1]]), 22, 14) && Ask(10, Wrapper.Name("Abyss_16"), Wrapper.Name(card)).Player is null, "the card goes in");
        expect(Ask(19).Messages.OfType<TransferOrder>().Count() == 1 && Into("Abyss_16", 1, [Team(1, card, names[0]), both[1]]).Messages.Count == 1, "a card serves one level");
        expect(Has(Ask(10, Wrapper.Name("Abyss_16"), Wrapper.Name(card)), 19) && AbyssSystem.Of(who).Seasons.First(s => s.Id == "Abyss_16").Points == 1000, "card given back");
        expect(Has(Ask(21, Wrapper.Name("Abyss_16"), Wrapper.Int32(1)), 24) && Into("Abyss_16", 2, both).Messages.Count == 1, "level forgotten");
        expect(Has(Ask(23, Wrapper.Name("Abyss_17"), Wrapper.Int32(12)), 22), "the level of three lines says no");

        Outcome Hand(int group)
        {
            var w = new BitWriter();
            new RpcWriter(w).Int32(group);
            return Keep(AbyssSystem.Handle(data, who, 4, AbyssSystem.SubmitFn, new RpcReader(new BitReader(w.ToRawBytes()), w.Position), run, clock, now, random)!.Value.Outcome);
        }
        expect(Hand(1).Player is null, "tasks not done");
        who = who with { Events = EventSystem.Of(who) with { Abyss = AbyssSystem.Of(who) with { Won = ["Abyss_Common/4", "Abyss_Common/6", "Abyss_Common/8", "Abyss_Common/10"] } } };
        expect(Hand(1).Player is not null && AbyssSystem.Rows(data, who).Count(r => r.State == 3) == 4 && Hand(1).Player is null, "tasks of the beginners");
        expect(AbyssSystem.Login(data, who, now).Count == 1, "what the login tells");
    }
}
