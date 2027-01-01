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
        // Advanced anomalies are fought in the city: each one opens its arena, asks for a group of its table of pools and closes the arena (E-110).
        expect(data.Vision.Dungeons.Count == 13, "13 advanced anomalies");
        foreach (var adv in data.Vision.Dungeons.Values)
        {
            expect(adv.Guid.Length == 4 && adv.Guid.Any(g => g != 0), $"{adv.Id}: its enemies have no spawner");
            var fight = new CloneSystem.Run(adv, adv.Nodes[0]);
            var begun = CloneSystem.Begin(who, data, fight, Role, clock)!;
            expect(begun.Messages.OfType<ControllerRpc>().Any(m => m.Function == AbyssSystem.PoolFn) && data.Clones.Enemies.GetValueOrDefault(fight.Group) > 0, $"{adv.Id}: its enemies are not asked for");
            string layer = data.Vision.SceneLayers.GetValueOrDefault(data.Vision.Advanced[adv.Id].Scenes[0], "");
            expect(data.World.LayerNames.TryGetValue(layer, out string? name), $"{adv.Id}: arena {layer} is not on the map");
            CloneSystem.Run? inside = fight;
            var gone13 = CloneSystem.Handle(data, who, 4, CloneSystem.ExitFn, new RpcReader(new BitReader([]), 0), inside, Role, clock, now, random)!.Value;
            expect(gone13.Outcome.Messages.OfType<LayerRpc>().Any(l => l.Layer == name && l.Action == QuestSystem.LayerUnloaded), $"{adv.Id}: its arena stays open");
        }

        // Ascension: its quest moves with the dungeon.
        var climb = who with { Quests = [.. who.Quests ?? [], new PlayerQuest("Sy100001", new Dictionary<string, int>())] };
        who = climb;
        expect(Into("DLC_levelbreakthrough_001", 1).Player is not null && Ask(0x4D).Player is not null && Fall(6) is { } done && Data(done) == 0x57, "ascension trial");
        expect(who.Quests!.All(q => q.QuestId != "Sy100001") || who.Quests!.First(q => q.QuestId == "Sy100001").Progress.Values.Any(v => v > 0), "the quest of the ascension moves");

        // Test drive (F-340): every vehicle that the table lets try has its track, and the player comes back to the street.
        run = null;
        foreach (var (vehicle, clone) in data.Progression.TestDrives.Values)
        {
            var going = CloneSystem.TestDrive(data, p, vehicle, null);
            expect(going.Outcome.Player is { } driver && CloneSystem.Of(driver).Inside == clone && going.Run is { Drive: true } r && data.World.Levels.ContainsKey(r.Clone.Map)
                && going.Outcome.Messages.OfType<TransferOrder>().Single().Point.Level == r.Clone.Map, $"test drive of {vehicle}: {going.Outcome.Description}");
        }
        const string Street = "1.000000,2.000000,3.000000|0.000000,0.000000,0.000000|1.000000,1.000000,1.000000";
        var (track, ride) = CloneSystem.TestDrive(data, p, "Vehicle002", null);
        who = CloneSystem.From(ride.Player!, Street);
        run = track;
        var place = new BitWriter();
        CloneSystem.StateProperty(track!).Args(new RpcWriter(place));
        expect(System.Text.Encoding.Latin1.GetString(Shifted(place)).Contains("VehicleTrialCloneUseVehicleID") , "the track is not told which vehicle to make");
        expect(CloneSystem.TestDrive(data, who, "Vehicle002", run).Outcome.Player is null && CloneSystem.TestDrive(data, p, "Vehicle015", null).Outcome.Player is null, "a second test drive, or one that is not in the table");
        expect(CloneSystem.Begin(who, data, run!, Role, clock) is { Messages.Count: 0 } && Fall(5) is null && Ask(0x50).Player is null, "a track has neither enemies nor rewards");
        expect(CloneSystem.Out(data, who) is { Map: null, Transform: Street }, "a player left on the track does not wake up in the street");
        var home = Send(CloneSystem.ExitFn);
        expect(run is null && CloneSystem.Of(who) is { Inside: "", Back: null } && home.Messages.OfType<TransferOrder>().Single().Point is { Level: QuestSystem.BigWorld, Transform: Street }, "way out of the track");
        who = p with { RoleLevel = 30 };
        expect(Ask(0x4C, Wrapper.Name("DLC_RT_C1_clone"), Wrapper.Int32(0), Wrapper.Bool(false), Wrapper.Name("Vehicle021")).Player is not null && run is { Vehicle: "Vehicle021" }, "test drive asked as a dungeon");
    }

    /// <summary>The bits at each of the eight alignments, to look for a text in them.</summary>
    static byte[] Shifted(BitWriter w)
    {
        var all = new List<byte>();
        for (int shift = 0; shift < 8; shift++)
        {
            var r = new BitReader(w.ToRawBytes());
            r.ReadBits(shift);
            for (int i = 0; i < (w.Position - shift) / 8; i++) all.Add(r.ReadByte());
        }
        return [.. all];
    }
}
