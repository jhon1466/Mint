using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Dungeons and weekly bosses without a client (F-253).</summary>
internal static class CloneCheck
{
    public static void Run(GameDataManager data, PlayerProfile p, Action<bool, string> expect)
    {
        var t = data.Clones;
        var random = new Random(5);
        var now = new DateTimeOffset(2026, 12, 23, 11, 0, 0, TimeSpan.Zero);
        const long Role = 1000000001;
        expect(t.Clones.Count == 27 && t.Weekly["Weekly_Clone"] == 3 && t.Clones.Values.Count(c => c.Map.Length > 0) == 5, $"dungeon tables: {t.Clones.Count} ({string.Join(",", t.Clones.Keys)})");
        foreach (var c in t.Clones.Values)
        {
            expect(c.Map.Length == 0 || data.World.Levels.ContainsKey(c.Map), $"level {c.Map} of {c.Id}");
            expect(data.World.Transfers.TryGetValue(c.Exit, out var door) && door.Level == QuestSystem.BigWorld, $"way out of {c.Id}: {c.Exit}");
            expect(c.Nodes.Count > 0 && c.Nodes.All(n => t.Enemies.GetValueOrDefault(n.Spawn) > 0 && (n.Second.Length == 0 || t.Enemies.GetValueOrDefault(n.Second) > 0)), $"enemies of {c.Id}");
            foreach (var n in c.Nodes.Where(n => n.Drop is not ("" or "None")))
                foreach (int level in (int[])[1, 20, 40, 60, 80]) expect(RewardSystem.Resolve(data, n.Drop, level, data.WorldLevel(level), random) is { Count: > 0 }, $"drop {n.Drop} at level {level}");
        }
        // The official state of a player who is in no dungeon.
        var bits = new BitWriter();
        CloneSystem.WriteState(bits, null);
        expect(Convert.ToHexString(bits.ToRawBytes()) == "01FEFFFFFF4100" && bits.Position == 56, "state outside, as in the official login");

        var who = p with { RoleLevel = 30 };
        CloneSystem.Run? run = null;
        double clock = 1000;
        Outcome Send(int function, int type = 0, params Wrapper[] values)
        {
            var w = new BitWriter();
            if (function == CloneSystem.RequestFn) OpActivitySystem.HottaMessage(function, type, values).Args(new RpcWriter(w));
            var step = CloneSystem.Handle(data, who, 4, function, new RpcReader(new BitReader(w.ToRawBytes()), w.Position), run, Role, clock, now, random)!.Value;
            return Keep(step.Outcome, step.Run);
        }
        Outcome Keep(Outcome outcome, CloneSystem.Run? next)
        {
            run = next;
            if (outcome.Player is not null) who = AccountSystem.AfterChange(data, who, outcome, random).Player!;
            return outcome;
        }
        Outcome Ask(int type, params Wrapper[] values) => Send(CloneSystem.RequestFn, type, values);
        Outcome Into(string id, int level) => Ask(0x4C, Wrapper.Name(id), Wrapper.Int32(level), Wrapper.Enum(1));
        Outcome? Fall(int count) => CloneSystem.Defeated(data, who, run!, count, Role, clock, random) is { } o ? Keep(o, run) : null;
        int Data(Outcome o)
        {
            var w = new BitWriter();
            o.Messages.OfType<StateRpc>().Last(m => m.Function == CloneSystem.DataFn).Args(new RpcWriter(w));
            return new RpcReader(new BitReader(w.ToRawBytes()), w.Position).HottaMessage().Type;
        }
        long Value() => CityStaminaSystem.Now(data, who, "Stamina", now).Value;

        expect(Into("LibraryText", 1).Player is null && Into("DLC_talent_001", 9).Player is null && Ask(0x50, Wrapper.Bool(false)).Player is null && Send(CloneSystem.ExitFn).Player is null, "what is not open");
        expect(Into("DLC_levelbreakthrough_001", 1).Player is null, "an ascension trial without its quest");

        // A dungeon under the city, with the double reward.
        var entered = Into("DLC_talent_001", 1);
        expect(entered.Messages.OfType<TransferOrder>().Single().Point is { Level: QuestSystem.BigWorld } at && at.Transform.StartsWith("-60632.000000,47006.000000,-2480", StringComparison.Ordinal) && CloneSystem.Of(who).Inside == "DLC_talent_001", "into the dungeon");
        expect(CloneSystem.Out(data, who) is { Map: null } left && left.Transform!.StartsWith("-60654", StringComparison.Ordinal) && CloneSystem.Of(left).Inside == "", "an account closed inside comes back outside");
        expect(Data(Ask(0x4D)) == 0x6A && Ask(0x4D).Messages.Count == 0 && Fall(5) is null && Ask(0x50, Wrapper.Bool(false)).Player is null, "the fight");
        expect(Data(Fall(1)!) == 0x57 && CloneSystem.Of(who).Beaten.SequenceEqual(["DLC_talent_001"]) && Fall(1) is null, "the dungeon is won");
        long before = Value();
        var paid = Ask(0x50, Wrapper.Bool(true));
        expect(before - Value() == 80 && paid.Description.Contains("double", StringComparison.Ordinal) && Data(paid) == 0x6A && Ask(0x50, Wrapper.Bool(true)).Player is null, $"double reward: {paid.Description}");
        expect(Ask(0x51, Wrapper.Bool(false)).Messages.OfType<TransferOrder>().Any() && run is { Step: CloneSystem.Step.Entering, Number: 1, Paid: false }, "again");
        expect(Send(CloneSystem.ExitFn) is { Player: not null } gone && gone.Messages.OfType<TransferOrder>().Single().LoadingType == 4 && run is null && CloneSystem.Of(who).Inside == "", "out of the dungeon");
        // The reward without the fight.
        before = Value();
        expect(Ask(0x54, Wrapper.Name("DLC_talent_001"), Wrapper.Int32(1)).Player is not null && before - Value() == 40 && Ask(0x54, Wrapper.Name("DLC_talent_002"), Wrapper.Int32(1)).Player is null, "reward without the fight");
        while (Value() >= 40) Ask(0x54, Wrapper.Name("DLC_talent_001"), Wrapper.Int32(1));
        before = Value();
        var poor = Ask(0x54, Wrapper.Name("DLC_talent_001"), Wrapper.Int32(1));
        expect(poor.Messages.Count == 1 && Value() == before, "no stamina, no reward");

        // A weekly boss with a second form, three rewards a week.
        for (int i = 0; i < 4; i++)
        {
            now = now.AddDays(i == 0 ? 0 : 1);
            who = who with { Events = EventSystem.Of(who) with { Staminas = null } };
            expect(Into("WeeklyClone_Boss36", 1).Messages.OfType<TransferOrder>().Single().Point.Level == "DLC_WuChao_Week", "into the level of the boss");
            Ask(0x4D);
            expect(Data(Fall(1)!) == 0x6B && Ask(0x50, Wrapper.Bool(false)).Player is null && Ask(0x5F).Description.Contains("T2", StringComparison.Ordinal) && Data(Fall(1)!) == 0x57, "both forms of the boss");
            before = Value();
            Ask(0x50, Wrapper.Bool(true));
            expect(before - Value() == (i < 3 ? 60 : 0) && CloneSystem.Taken(who, "Weekly_Clone", now) == Math.Min(i + 1, 3), $"weekly reward {i + 1}: {before - Value()} stamina");
            Send(CloneSystem.ExitFn);
        }
        expect(CloneSystem.Taken(who, "Weekly_Clone", now.AddDays(3)) == 0, "a new week");
        expect(CloneSystem.Login(who, null, now).Count == 2, "what the login tells");

        // Ascension: its quest moves with the dungeon.
        var climb = who with { Quests = [.. who.Quests ?? [], new PlayerQuest("Sy100001", new Dictionary<string, int>())] };
        who = climb;
        expect(Into("DLC_levelbreakthrough_001", 1).Player is not null && Ask(0x4D).Player is not null && Fall(6) is { } done && Data(done) == 0x57, "ascension trial");
        expect(who.Quests!.All(q => q.QuestId != "Sy100001") || who.Quests!.First(q => q.QuestId == "Sy100001").Progress.Values.Any(v => v > 0), "the quest of the ascension moves");
    }
}
