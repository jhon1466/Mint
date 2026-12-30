using System.Text.Json;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Offline check of modules, boards and attributes against the captures of 26 and 27/12 (F-245).</summary>
internal static class ModuleCheck
{
    const string Hero = "1051";

    public static bool Run(GameDataManager data, Action<string> log, string? official)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        var t = data.Equipment;
        Expect(t.Modules.Count == 74 && t.Lottery.Count == 12 && t.Boards.Count > 0 && data.PlayableCharacters.All(c => t.Board(c.CharacterId) is not null),
            $"tables: {t.Modules.Count} modules, no board: {string.Join(",", data.PlayableCharacters.Where(c => t.Board(c.CharacterId) is null).Select(c => c.CharacterId))}");
        if (official is not null && File.Exists(official))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(official));
            Official(data, doc.RootElement, Expect);
        }
        Play(data, Expect);
        Lent(data, Expect);
        Old(data, Expect);
        Marks(data, Expect);
        foreach (string failure in failures) log($"  {failure}");
        log($"{(failures.Count == 0 ? "PASS" : "FAIL")} modules: boards, upgrades, lotteries, recast and attributes{(official is null ? "" : ", with the official messages")}");
        return failures.Count == 0;
    }

    static List<ModuleAttribute> Attributes(JsonElement list) => [.. list.EnumerateArray().Select(a => new ModuleAttribute(a[0].GetString()!, (float)a[1].GetDouble()))];
    static List<string> Names(JsonElement list) => [.. list.EnumerateArray().Select(a => a.GetString()!)];

    static void Official(GameDataManager data, JsonElement root, Action<bool, string> expect)
    {
        // The value of each notice, byte by byte.
        var board = data.Equipment.Board(Hero)!;
        foreach (var notice in root.GetProperty("notices").EnumerateArray())
        {
            var rows = board.Cells.Select((row, r) => row.Select((s, c) => new ModuleSlot(Math.Min(s, 0), Row: r, Column: c)).ToArray()).ToArray();
            ModuleSlot Slot(JsonElement e, int id, bool first, int row, int column, int isNew) =>
                new(1, e[id].GetString()!, e[id + 1][1].GetUInt32(), first, row, column, isNew, e[id + 1][0].GetUInt32());
            foreach (var c in notice.GetProperty("cells").EnumerateArray())
                rows[c[0].GetInt32()][c[1].GetInt32()] = Slot(c, 2, c[4].GetInt32() != 0, c[5].GetInt32(), c[6].GetInt32(), c[7].GetInt32());
            var core = notice.GetProperty("core")[0];
            var grid = new ModuleGrid(rows, core[0].GetInt32() == 1 ? Slot(core, 1, false, 0, 0, core[6].GetInt32()) : new ModuleSlot(0));
            byte[] wanted = Convert.FromHexString(notice.GetProperty("par").GetString()!);
            byte[] mine = (notice.GetProperty("type").GetInt32() == 25 ? ModuleSystem.BoardValue(grid) : ModuleSystem.CoreValue(grid.Core)).Data;
            expect(mine.AsSpan().SequenceEqual(wanted), $"notice at {notice.GetProperty("t")}: {mine.Length} bytes instead of {wanted.Length}, equal until {mine.AsSpan().CommonPrefixLength(wanted)}");
        }

        // The lottery answer, bit by bit.
        var draw = root.GetProperty("draw");
        var item = draw.GetProperty("item");
        var drawn = new PlayerModule(item.GetProperty("id").GetString()!, item.GetProperty("net")[1].GetUInt32(), Names(item.GetProperty("base")), Attributes(item.GetProperty("rnd")));
        var w = new BitWriter();
        new RpcWriter(w).Int32(1);
        w.WriteBit(true);
        w.WriteUInt16(1);
        ModuleSystem.WriteItem(w, drawn, 0, item.GetProperty("net")[0].GetUInt32(), item.GetProperty("ct").GetInt64());
        expect(w.Position == draw.GetProperty("bits").GetInt32() && Convert.ToHexString(w.ToRawBytes()).Equals(draw.GetProperty("hex").GetString(), StringComparison.OrdinalIgnoreCase),
            $"official lottery answer: {w.Position} bits");

        // Health of the official characters with their weapon and modules.
        foreach (var c in root.GetProperty("chars").EnumerateArray())
        {
            string id = c.GetProperty("id").GetString()!;
            var fork = c.GetProperty("fork") is { ValueKind: JsonValueKind.Array } f ? new PlayerFork(f[0].GetString()!, 1, id, f[1].GetInt32(), f[2].GetInt32(), f[3].GetInt32()) : null;
            var modules = c.GetProperty("modules").EnumerateArray().Select((m, i) => new PlayerModule(m.GetProperty("id").GetString()!, (uint)i + 1, Names(m.GetProperty("base")),
                Attributes(m.GetProperty("rnd")), m.GetProperty("lv").GetInt32(), 0, id, m.GetProperty("row").GetInt32(), m.GetProperty("col").GetInt32())).ToList();
            var own = data.GetCharacterStats(id, c.GetProperty("lv").GetInt32(), c.GetProperty("bk").GetInt32())!;
            var stats = AttributeSystem.Total(data, id, own, fork, modules);
            double hp = c.GetProperty("hp").GetDouble();
            expect(Math.Abs(stats.Hp - hp) < 0.01, $"{id}: health {stats.Hp} instead of {hp}");
            if (id == Hero && fork is not null) expect(MathF.Round(stats.Atk) == 349 && MathF.Round(stats.BaseAtk) == 250, $"attack {stats.Atk} of {stats.BaseAtk}");
        }

        // Requests of the game: read whole.
        foreach (var request in root.GetProperty("requests").EnumerateArray())
        {
            string hex = request[2].GetString()!;
            byte[] bytes = Convert.FromHexString(hex.Length % 2 == 0 ? hex : "0" + hex);
            Array.Reverse(bytes); // written as one number
            Array.Resize(ref bytes, (request[1].GetInt32() + 7) / 8);
            var args = new RpcReader(new BitReader(bytes), request[1].GetInt32());
            string what = "";
            switch (request[0].GetInt32())
            {
                case ModuleSystem.InlayCoreFn: what = $"{args.ItemId()} {args.ItemId()}"; break;
                case ModuleSystem.OneKeyFn:
                    what = args.ItemId().ToString();
                    args.Bool();
                    var cells = Enumerable.Range(0, args.Raw.ReadUInt16()).Select(_ => (args.Raw.ReadUInt32(), args.Raw.ReadUInt32(), args.Raw.ReadInt32(), args.Raw.ReadInt32())).ToList();
                    expect(cells.Count == 4 && cells.All(c => c.Item3 is > 0 and < 6 && c.Item4 is > 0 and < 6), $"places: {string.Join(" ", cells)}");
                    what += args.ItemId();
                    break;
                case ModuleSystem.RandomFn: expect(args.Int32() == 1 && args.Enum(3) == 2, "one blue module"); break;
                case ModuleSystem.StrengthenFn: what = $"{args.ItemId()} {args.Materials(wide: false).Count}"; break;
            }
            expect(args.AtEnd, $"request {request[0]}: {args.Left} bits left, {what}");
        }
    }

    static RpcReader Read(Action<RpcWriter> write)
    {
        var w = new BitWriter();
        write(new RpcWriter(w));
        return new RpcReader(new BitReader(w.ToRawBytes()), w.Position);
    }

    static void Play(GameDataManager data, Action<bool, string> expect)
    {
        const uint S = ModuleSystem.Solt;
        var t = data.Equipment;
        var random = new Random(5);
        var who = new PlayerProfile(1, 1, "0,0,0|0,0,0|1,1,1", "x") { Characters = [new PlayerCharacter(Hero), new PlayerCharacter("1019")], RoleLevel = 1 };
        IReadOnlyList<Outgoing> said = [];
        string why = "";
        bool Ask(int function, Action<RpcWriter> write)
        {
            var args = Read(write);
            var step = ModuleSystem.Handle(data, who, function, args, (solt, serial) => solt == 1 && serial is 1 or 2 ? serial == 1 ? Hero : "1019" : null, id => id == Hero ? 1u : 2u, 7, random)!;
            why = step.Description;
            said = step.Messages;
            foreach (var m in said.OfType<StateRpc>()) m.Args(new RpcWriter(new BitWriter())); // it can be written
            if (step.Player is null) return false;
            expect(args.AtEnd, $"request {function} read whole");
            who = step.Player;
            return true;
        }
        long Has(string id) => who.Items?.FirstOrDefault(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase))?.Amount ?? 0;
        PlayerModule Of(uint serial) => who.Modules!.First(m => m.Serial == serial);
        uint Give(string id) { who = RewardSystem.Apply(data, who, [new(id, 1)]); return who.Modules![^1].Serial; }
        Action<RpcWriter> Two(uint character, uint module) => w => w.ItemId(1, character).ItemId(S, module);
        Action<RpcWriter> At(uint character, uint module, int row, int column) => w => w.ItemId(1, character).ItemId(S, module).Int32(row).Int32(column);
        int Notices(int type) => said.OfType<ItemNotice>().Count(n => n.Type == type);

        uint line = Give("cell4_style2_1_Blue"), corner = Give("cell3_style5_1_Blue"), pair = Give("cell2_style1_1_Blue"), core = Give("Cosmos_blue"), other = Give("Attack_purple");
        expect(Of(core) is { Base.Count: 1, Random.Count: 4 } && Of(line) is { Base.Count: 2, Random.Count: 4, Level: 0 } && who.Modules!.All(m => m.Random.DistinctBy(r => r.Name).Count() == 4), "new modules");

        // Fitting, as in the capture of 27/12.
        expect(!Ask(ModuleSystem.InlayFn, At(1, line, 0, 0)) && !Ask(ModuleSystem.InlayFn, At(1, line, 2, 6)) && !Ask(ModuleSystem.InlayFn, At(1, core, 2, 2)), "pieces out of the board");
        expect(Ask(ModuleSystem.InlayFn, At(1, line, 2, 2)) && Of(line) is { CharacterId: Hero, Row: 2, Column: 2 } && Notices(25) == 1 && Notices(26) == 1, $"piece fitted: {why}");
        expect(Ask(ModuleSystem.InlayFn, At(1, corner, 1, 3)) && Ask(ModuleSystem.InlayFn, At(1, pair, 5, 2)), $"more pieces: {why}");
        var grid = ModuleSystem.Grid(t, Hero, ModuleSystem.Fitted(who, Hero))!;
        expect(grid.Rows.Sum(r => r.Count(s => s.State == 1)) == 9 && grid.Rows.Sum(r => r.Count(s => s.First)) == 3 && grid.Rows[4][2].Serial == line, "cells taken");
        expect(Ask(ModuleSystem.InlayFn, At(1, pair, 1, 2)) && Of(line).CharacterId is null && Of(corner).CharacterId is null && ModuleSystem.Fitted(who, Hero).Count == 1, $"a piece on top of others takes them off: {why}");
        expect(Ask(ModuleSystem.InlayCoreFn, Two(1, core)) && Notices(29) == 1 && Ask(ModuleSystem.CoreReplaceFn, Two(1, other)) && Of(core).CharacterId is null && Of(other).CharacterId == Hero, $"cartridge changed: {why}");
        expect(Ask(ModuleSystem.ToOtherFn, At(2, pair, 1, 2)) && Of(pair).CharacterId == "1019" && ModuleSystem.Fitted(who, Hero).Count == 1, $"piece to another character: {why}");
        expect(!Ask(ModuleSystem.EraseFn, Two(1, pair)) && Ask(ModuleSystem.EraseFn, Two(2, pair)) && Ask(ModuleSystem.EraseCoreFn, Two(1, other)) && !Ask(ModuleSystem.ClearFn, w => w.ItemId(1, 1)), $"pieces taken off: {why}");
        Action<RpcWriter> Whole(uint cartridge, params (uint Id, int Row, int Column)[] places) => w =>
        {
            w.ItemId(1, 1);
            w.Raw.WriteBit(true);
            w.Raw.WriteUInt16((ushort)places.Length);
            foreach (var p in places) { w.Raw.WriteUInt32(S); w.Raw.WriteUInt32(p.Id); w.Raw.WriteInt32(p.Row); w.Raw.WriteInt32(p.Column); }
            if (cartridge != 0) w.ItemId(S, cartridge); else w.Default();
        };
        expect(!Ask(ModuleSystem.OneKeyFn, Whole(core, (line, 2, 2), (pair, 1, 2))), "whole board with pieces on top of each other");
        expect(Ask(ModuleSystem.OneKeyFn, Whole(core, (line, 2, 2), (corner, 1, 3), (pair, 5, 2))) && ModuleSystem.Fitted(who, Hero).Count == 4, $"whole board: {why}");
        expect(Notices(25) == 3 && Notices(29) == 1 && Notices(26) == 4, $"notices of a whole board: {Notices(25)} {Notices(29)} {Notices(26)}");
        var item = new BitWriter();
        InventorySystem.WriteCharacterItemNetInfo(item, Hero, 1, 1, 1, true, [], InventorySystem.CharacterProgress.Default with { Grid = ModuleSystem.Grid(t, Hero, ModuleSystem.Fitted(who, Hero)) });
        expect(item.Position > 9_000, "character item with its board");

        // Attributes: a piece adds its flat values, a suit needs its cartridge, a random attribute opens every five levels.
        var bare = data.GetCharacterStats(Hero, 20, 0)!;
        var dressed = AttributeSystem.Total(data, Hero, bare, null, ModuleSystem.Fitted(who, Hero));
        expect(dressed.Hp > bare.Hp && dressed.Atk > bare.Atk && dressed.BaseHp == bare.Hp, "attributes with modules");
        var info = t.Modules["cell4_style2_1_Blue"];
        expect(ModuleSystem.OpenAttributes(info, 4) == 0 && ModuleSystem.OpenAttributes(info, 5) == 1 && ModuleSystem.OpenAttributes(info, 20) == 4, "open attributes");

        // Upgrades.
        expect(!Ask(ModuleSystem.StrengthenFn, w => w.ItemId(S, line).Materials([(S, pair, 1)], false)), "a fitted piece is not used up");
        uint food = Give("cell2_style2_1_Blue");
        expect(!Ask(ModuleSystem.StrengthenFn, w => w.ItemId(S, line).Materials([(S, food, 1)], false)), "upgrade without gold");
        who = RewardSystem.Apply(data, who, [new("Gold", 9_000_000), new("EquipmentUpMaterial_lv1", 50), new("EquipmentUpMaterial_lv3", 200)]);
        expect(Ask(ModuleSystem.LockFn, w => w.ItemId(S, food).Bool(true)) && !Ask(ModuleSystem.StrengthenFn, w => w.ItemId(S, line).Materials([(S, food, 1)], false)) && Ask(ModuleSystem.LockFn, w => w.ItemId(S, food).Bool(false)), "a locked piece is not used up");
        long gold = Has("Gold");
        expect(Ask(ModuleSystem.StrengthenFn, w => w.ItemId(S, line).Materials([(S, food, 1)], false)) && Has("Gold") == gold - 40 && who.Modules!.All(m => m.Serial != food) &&
            t.Experience(info, 0, Of(line).Level) + Of(line).Exp == 2000 && Notices(27) == 1 && Notices(28) == 1, $"upgrade with a piece: {why}, exp {Of(line).Exp}");
        int whole = t.Experience(info, 0, info.MaxLevel);
        uint Card(string id) => who.Items!.First(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)).Serial;
        long threes = Has("EquipmentUpMaterial_lv3"), used = (whole - 2000) / 20000 + 2;
        long value(PlayerProfile p) => EquipmentTables.ExpCards.Sum(id => (p.Items!.FirstOrDefault(i => i.ItemId == id)?.Amount ?? 0) * data.Progression.Items[id].Exp);
        long before = value(who);
        expect(Ask(ModuleSystem.StrengthenFn, w => w.ItemId(S, line).Materials([(InventorySystem.StackSolt, Card("EquipmentUpMaterial_lv3"), used)], false)) && Of(line) is { Level: 20, Exp: 0 }, $"last level: {why}");
        long spent = before - value(who);
        expect(spent >= whole - 2000 && spent < whole - 2000 + 1000, $"cards back: {spent} spent for {whole - 2000}");
        expect(!Ask(ModuleSystem.StrengthenFn, w => w.ItemId(S, line).Materials([(InventorySystem.StackSolt, Card("EquipmentUpMaterial_lv3"), 1)], false)), "upgrade over the last level");
        Action<RpcWriter> Levels(params (uint Id, int Level)[] list) => w =>
        {
            w.Raw.WriteBit(true);
            w.Raw.WriteUInt16((ushort)list.Length);
            foreach (var (id, level) in list) { w.Raw.WriteUInt32(S); w.Raw.WriteUInt32(id); w.Raw.WriteInt32(level); w.Raw.WriteInt32(0); }
        };
        expect(!Ask(ModuleSystem.AllLevelsFn, Levels((pair, 5), (line, 21))) && Ask(ModuleSystem.AllLevelsFn, Levels((pair, 5), (corner, 10))) && Of(pair).Level == 5 && Of(corner).Level == 10, $"several upgrades: {why}");

        // Lotteries.
        expect(!Ask(ModuleSystem.RandomFn, w => { w.Int32(1); w.Raw.WriteBit(true); w.Raw.WriteBits(2, 3); }), "lottery without tickets");
        who = RewardSystem.Apply(data, who, [new("Equipment_BlueTicket", 1000), new("Equipment_PurpleTicket", 3000), new("Equipment_OrangeTicket", 3000)]);
        Action<RpcWriter> Lot(int count, uint quality) => w => { w.Int32(count); w.Raw.WriteBit(true); w.Raw.WriteBits(quality, 3); };
        int had = who.Modules!.Count;
        expect(!Ask(ModuleSystem.RandomFn, Lot(2, 2)) && Ask(ModuleSystem.RandomFn, Lot(10, 2)) && Has("Equipment_BlueTicket") == 200 && who.Modules!.Count == had + 10 && Notices(1) == 10, $"ten blue modules: {why}");
        expect(!Ask(ModuleSystem.RandomFn, Lot(1, 3)), "purple lottery before its account level");
        who = who with { RoleLevel = 40 };
        expect(Ask(ModuleSystem.RandomFn, Lot(1, 4)) && Has("Equipment_OrangeTicket") == 2940 && t.Modules[who.Modules![^1].ItemId].Quality.EndsWith("ORANGE"), $"orange module: {why}");
        expect(!Ask(ModuleSystem.CustomFn, Lot(1, 3)), "custom lottery without shapes");
        Action<RpcWriter> Shapes(uint quality, params uint[] shapes) => w =>
        {
            w.Raw.WriteBit(true); w.Raw.WriteBits(quality, 3); w.Raw.WriteBit(true); w.Raw.WriteUInt16((ushort)shapes.Length);
            foreach (uint shape in shapes) w.Raw.WriteBits(shape, 7);
        };
        expect(!Ask(ModuleSystem.GroupFn, Shapes(3, 2, 3)) && Ask(ModuleSystem.GroupFn, Shapes(3, 2, 2, 2, 3, 4, 5, 6, 7)) && said.Single() is PlayerComponentRpc && ModuleSystem.Login(who).Count == 1, $"shapes: {why}");
        long purple = Has("Equipment_PurpleTicket");
        expect(Ask(ModuleSystem.CustomFn, Lot(10, 3)) && purple - Has("Equipment_PurpleTicket") == 10 * (3 * 20 + 5 * 10), $"custom lottery: {why}, {purple - Has("Equipment_PurpleTicket")}");
        expect(who.Modules!.TakeLast(10).All(m => t.Modules[m.ItemId] is { Core: false } i && new[] { "Hen2", "Shu2", "Hen3", "Shu3", "Hen4", "Shu4" }.Any(s => i.Shape.EndsWith(s))), "shapes of the custom lottery");

        // Recast.
        Action<RpcWriter> Message(int type, params Wrapper[] values) => w => { w.Raw.WriteBit(type != 0); if (type != 0) w.Raw.WriteBit(true); w.Wrappers(values); };
        expect(!Ask(ModuleSystem.MessageFn, Message(0, Wrapper.ItemId(S, pair), Wrapper.Ints([]))) && !Ask(ModuleSystem.MessageFn, Message(0, Wrapper.ItemId(S, line), Wrapper.Ints([0]))), "recast without level or cards");
        who = RewardSystem.Apply(data, who, [new("flashcard", 5)]);
        var first = Of(line).Random;
        expect(Ask(ModuleSystem.MessageFn, Message(0, Wrapper.ItemId(S, line), Wrapper.Ints([0, 2]))) && Has("flashcard") == 3 && Of(line).Recast is { Count: 4 } drawn && drawn[0] == first[0] && drawn[2] == first[2] &&
            drawn[1] != first[1] && drawn.DistinctBy(a => a.Name).Count() == 4 && Of(line).Random == first, $"recast: {why}");
        expect(!Ask(ModuleSystem.MessageFn, Message(0, Wrapper.ItemId(S, line), Wrapper.Ints([0]))), "second recast before deciding");
        var proposal = Of(line).Recast!;
        expect(Ask(ModuleSystem.MessageFn, Message(1, Wrapper.ItemId(S, line), Wrapper.Bool(true))) && Of(line).Recast is null && Of(line).Random == proposal, $"recast accepted: {why}");
        expect(Ask(ModuleSystem.MessageFn, Message(0, Wrapper.ItemId(S, line), Wrapper.Ints([]))) && Has("flashcard") == 2 && Ask(ModuleSystem.MessageFn, Message(1, Wrapper.ItemId(S, line), Wrapper.Bool(false))) && Of(line).Random == proposal, $"recast left: {why}");
        expect(Ask(ModuleSystem.DiscardFn, w => w.ItemId(S, corner).Bool(true)) && !Ask(ModuleSystem.StrengthenFn, w => w.ItemId(S, corner).Materials([(InventorySystem.StackSolt, Card("EquipmentUpMaterial_lv3"), 1)], false)), "discarded module");
    }

    /// <summary>The five pieces of the tutorial as the versions before 0.1.27 kept them, and the button that puts them all (E-26).</summary>
    static void Old(GameDataManager data, Action<bool, string> expect)
    {
        const uint S = ModuleSystem.Solt;
        string[] ids = ["Cosmos_blue", "cell2_style1_1_Blue", "cell3_style3_1_Blue", "cell3_style5_1_Blue", "cell4_style2_1_Blue"];
        var before = new PlayerProfile(1, 1, "0,0,0|0,0,0|1,1,1", "x")
        {
            Characters = [new PlayerCharacter(Hero)], NextItemSerial = 40, Items = [new PlayerItem("Gold", 5, 9), .. ids.Select((id, i) => new PlayerItem(id, i == 1 ? 2 : 1, (uint)(24 + i), 7))],
        };
        var random = new Random(3);
        var who = ModuleSystem.Repair(data, before, random);
        expect(who.Items is [{ ItemId: "Gold" }] && who.Modules is { Count: 6 } && who.NextItemSerial == 41 && ids.Select((id, i) => (id, i)).All(p => who.Modules.Any(m => m.Serial == 24 + p.i && m.ItemId == p.id && m.Base.Count > 0 && m.Random.Count > 0)) &&
            who.Modules.Select(m => m.Serial).Distinct().Count() == 6 && ReferenceEquals(ModuleSystem.Repair(data, who, random), who), "old modules become real ones");
        // A free place of the board for each piece.
        var places = new List<(uint Serial, int Row, int Column)>();
        Outcome Put() => ModuleSystem.Handle(data, who, ModuleSystem.OneKeyFn, Read(w =>
        {
            w.ItemId(1, 1); w.Raw.WriteBit(places.Count > 0); if (places.Count > 0) w.Raw.WriteUInt16((ushort)places.Count);
            foreach (var p in places) { w.Raw.WriteUInt32(S); w.Raw.WriteUInt32(p.Serial); w.Raw.WriteInt32(p.Row); w.Raw.WriteInt32(p.Column); }
            w.ItemId(S, 24);
        }), (solt, serial) => (solt, serial) == (1, 1) ? Hero : null, _ => 1, 7, random)!;
        for (uint serial = 28; serial > 24; serial--)
            for (int at = 0; at < 49; at++)
            {
                places.Add((serial, at / 7, at % 7));
                if (Put().Player is not null) break;
                places.RemoveAt(places.Count - 1);
            }
        var done = Put();
        expect(places.Count == 4 && done.Player?.Modules?.Count(m => m.CharacterId == Hero) == 5 && done.Messages.Count > 5, $"auto equip: {places.Count} pieces, {done.Description}");
    }

    /// <summary>Locks of weapons and marks of the map, through the database and the tables of the client (F-249).</summary>
    static void Marks(GameDataManager data, Action<bool, string> expect)
    {
        var who = new PlayerProfile(1, 1, "0,0,0|0,0,0|1,1,1", "x") { Characters = [new PlayerCharacter(Hero)], Forks = [new PlayerFork("fork_nonos", 7), new PlayerFork("fork_nonos", 8), new PlayerFork("fork_nonos", 9)] };
        bool Ask(int function, Action<RpcWriter> write)
        {
            var step = ProgressionSystem.Handle(data, who, function, Read(write), (_, _) => null, _ => 0, new Random(1)) ?? MapMarkSystem.Handle(data, who, 4, function, Read(write))!;
            if (step.Player is null) return false;
            who = step.Player;
            return true;
        }
        void Ids(RpcWriter w, params uint[] serials) { w.Raw.WriteBit(true); w.Raw.WriteUInt16((ushort)serials.Length); foreach (uint s in serials) { w.Raw.WriteUInt32(InventorySystem.ForkSolt); w.Raw.WriteUInt32(s); } }
        expect(Ask(672, w => { Ids(w, 7, 8); w.Bool(true); }) && who.Forks!.Count(f => f.Locked) == 2 && !Ask(672, w => { Ids(w, 7, 99); w.Bool(true); }), "lock several Forks");
        expect(!Ask(ProgressionSystem.ForkStarFn, w => w.ItemId(InventorySystem.ForkSolt, 9).Materials([(InventorySystem.ForkSolt, 8, 1)], false)), "a locked Fork is not spent");
        expect(Ask(671, w => w.ItemId(InventorySystem.ForkSolt, 7).Bool(false)) && who.Forks!.Count(f => f.Locked) == 1, "unlock one Fork");
        Action<RpcWriter> Mark(bool wide, int icon) => w =>
        {
            w.Text("Map_BigWorld").Name("AreaA").Name("FloorA").Int32(2); w.Raw.WriteBit(true);
            foreach (double v in (double[])[-1234.5, 77.25, 300]) if (wide) w.Raw.WriteDouble(v); else w.Raw.WriteUInt32(BitConverter.SingleToUInt32Bits((float)v));
            w.Int32(icon).Text("aquí");
        };
        expect(Ask(566, Mark(true, 0)) && Ask(566, Mark(false, 6)) && !Ask(566, Mark(true, 7)), $"marks of the map: {MapMarkSystem.Handle(data, who, 4, 566, Read(Mark(true, 0)))?.Description} {data.MapIcons.Custom.Count}");
        var rows = MapMarkSystem.Rows(MapMarkSystem.MarksTable, who);
        if (rows.Count != 2) return;
        expect(rows[1][1].Text == "CustomIcon7" && rows[1][4].Text == "X=-1234.500 Y=77.250 Z=300.000" && rows[0][7].Int == 2 && rows[0][6].Text == "AreaA" && rows[0].Length == 9, "row of a mark");
        string first = rows[0][0].Text!;
        expect(Ask(709, w => w.Text(first).Int32(3).Text("otra")) && who.Events!.MapView!.Marks[0] is { Icon: "CustomIcon4", Text: "otra" } && Ask(625, w => w.Text(first)) && !Ask(625, w => w.Text(first)), "change and delete a mark");
        string icon = data.MapIcons.Filtered[0];
        expect(Ask(879, w => { w.Raw.WriteBit(true); w.Raw.WriteUInt16(1); RpcWriter.RawName(w.Raw, icon); }) && MapMarkSystem.Rows(MapMarkSystem.FiltersTable, who) is [[{ Text: var hidden }, { Int: 0 }]] && hidden == icon, "hide an icon");
        expect(Ask(878, _ => { }) && MapMarkSystem.Rows(MapMarkSystem.FiltersTable, who).Count == 0 && Ask(878, _ => { }) && MapMarkSystem.Rows(MapMarkSystem.FiltersTable, who).Count > 100 && !who.Events!.MapView!.Hidden.Contains("Self"), "show and hide all");
        string file = Path.Combine(Path.GetTempPath(), $"mint-marks-{Guid.NewGuid():N}.db");
        try
        {
            var store = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", file);
            store.GetOrCreatePlayer("u");
            store.Update("u", p => p with { Forks = who.Forks, Events = who.Events });
            var kept = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", file).FindPlayer("u")!;
            expect(kept.Forks!.Count(f => f.Locked) == 1 && kept.Events?.MapView is { Marks.Count: 1, Hidden.Count: > 100 }, "locks and marks in the database");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); File.Delete(file); }
        expect(Ask(624, _ => { }) && MapMarkSystem.Rows(MapMarkSystem.MarksTable, who).Count == 0, "delete all marks");
    }

    /// <summary>Lent characters carry the weapon and the modules of their tables, not those of the player.</summary>
    static void Lent(GameDataManager data, Action<bool, string> expect)
    {
        int complete = 0;
        // Two test teams of the game name weapons that its own table does not have.
        foreach (var lent in data.World.Trials.Values.Where(team => team.TrialId is not ("Trial01" or "Trial02_test")).SelectMany(team => team.Characters))
        {
            var gear = data.Equipment.Trial(lent.CharacterId, lent.Fork, lent.Board, lent.Core);
            if (lent.Fork is not ("" or "None" or "0") && gear.Fork is null) expect(false, $"{lent.TrialId}: weapon {lent.Fork}");
            if (data.GetCharacterStats(lent.CharacterId, lent.Level, lent.Breakthrough) is not { } own || gear.Modules.Count == 0) continue;
            var stats = AttributeSystem.Total(data, lent.CharacterId, own, gear.Fork, gear.Modules);
            expect(stats.Hp > own.Hp && stats.Atk > own.Atk, $"{lent.TrialId} {lent.CharacterId}: {stats.Hp}/{own.Hp} health, {stats.Atk}/{own.Atk} attack");
            complete++;
        }
        expect(complete > 20, $"{complete} lent characters with modules");
        var boss = data.World.Trials["Trial01_Boss06"].Characters.Select(c => data.Equipment.Trial(c.CharacterId, c.Fork, c.Board, c.Core)).ToList();
        expect(boss.All(g => g.Fork is null && g.Modules.Count == 0), "MANISH team without gear, as the official one");
    }
}
