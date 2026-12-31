using System.Text.Json;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Offline check of the lotteries: the official rolls bit by bit, the published probabilities and the rules.</summary>
internal static class GachaCheck
{
    /// <summary>Gives the dice and items of the capture, in order; without them it is a normal lottery.</summary>
    sealed class Script(Random random, IEnumerable<int> dice, IEnumerable<string> items) : GachaSystem.Lot(random)
    {
        readonly Queue<int> _dice = new(dice);
        readonly Queue<string> _items = new(items);
        public int Left => _dice.Count + _items.Count;
        public override int Dice() => _dice.Count > 0 ? _dice.Dequeue() : base.Dice();
        public override int Pick(IReadOnlyList<(string Item, double Weight)> options)
        {
            if (_items.Count == 0) return base.Pick(options);
            string wanted = _items.Dequeue();
            for (int i = 0; i < options.Count; i++) if (options[i].Item.Equals(wanted, StringComparison.OrdinalIgnoreCase)) return i;
            throw new InvalidDataException($"{wanted} is not among {string.Join(",", options.Select(o => o.Item))}");
        }
    }

    public static bool Run(GameDataManager data, string capture, Action<string> log, string? accountsCopy = null, params string[] uids)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

        static (byte[] Raw, int Bits) Write(Action<RpcWriter> args)
        {
            var w = new BitWriter();
            args(new RpcWriter(w));
            return (w.ToRawBytes(), w.Position);
        }
        static RpcReader Request(int type, int bits, params Wrapper[] values)
        {
            var (raw, length) = Write(w => { w.Raw.WriteBit(type != 0); if (type != 0) w.Raw.WriteBits((ulong)type, bits); w.Wrappers(values); });
            return new RpcReader(new BitReader(raw), length);
        }
        Outcome Board(PlayerProfile p, int type, GachaSystem.Lot lot, params Wrapper[] values) => GachaSystem.Handle(data, p, Request(type, 4, values), now, lot);
        Outcome RollOn(PlayerProfile p, string module, int count, GachaSystem.Lot lot) => Board(p, 1, lot, Wrapper.Int32(count), Wrapper.Name(module), Wrapper.Bool(false));
        Outcome Fork(PlayerProfile p, int type, GachaSystem.Lot lot, params Wrapper[] values) => ForkLotterySystem.Handle(data, p, Request(type, 3, values), now, lot);
        static int ReplyType(Outgoing message) { var (raw, bits) = Write(((StateRpc)message).Args); return new RpcReader(new BitReader(raw), bits).Enum(((StateRpc)message).Function == 340 ? 4 : 3); }
        // E-70: what the client does with a chase round (0x84f0210). It takes the first dice of the list and only accepts the catch
        // if that one names the cell; with any other the piece stops there for ever. The number of arrivals it waits for is the list's.
        int aligned = 0; // all the replies have the same alignment: the first one found is tried first
        List<string> ChaseRounds(Outgoing message)
        {
            var (raw, bits) = Write(((StateRpc)message).Args);
            var found = new List<string>();
            foreach (int shift in Enumerable.Range(0, 8).Select(i => (i + aligned) % 8))
            {
                var bytes = new byte[bits / 8];
                for (int i = 0; i + shift < bits && i / 8 < bytes.Length; i++) if ((raw[(i + shift) / 8] >> ((i + shift) % 8) & 1) != 0) bytes[i / 8] |= (byte)(1 << (i % 8));
                if (bytes.AsSpan().IndexOf("EMonopolyChaseResultType::EMCRT_"u8) < 0) continue;
                aligned = shift;
                string text = System.Text.Encoding.Latin1.GetString(bytes);
                foreach (string round in text.Split("EMonopolyChaseResultType::EMCRT_").Skip(1))
                {
                    var dice = round.Split("ChaseCellId\0").Skip(1).Select(d => System.Text.RegularExpressions.Regex.Match(d, "NameProperty\0.*?([A-Za-z0-9_]+)\0StartCellId|NameProperty\0[^A-Za-z0-9]*([A-Za-z0-9_]+)\0", System.Text.RegularExpressions.RegexOptions.Singleline)).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToList();
                    if (dice.Count >= 3) found.Add($"{round.Split('\0')[0]}|{string.Join(",", dice)}");
                }
                break;
            }
            return found;
        }
        static long Amount(PlayerProfile p, string id) => p.Items?.FirstOrDefault(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase))?.Amount ?? 0;
        PlayerProfile Account(long amount, params string[] items) => new(1, 1, "", "", Characters: [new("1051")],
            Items: [.. items.Select((id, i) => new PlayerItem(id, amount, (uint)i + 1))], NextItemSerial: 100);

        // The official rolls, from the same account: same dice and prizes, same bits.
        using (var json = JsonDocument.Parse(File.ReadAllText(capture)))
        {
            var official = json.RootElement;
            void Same(string what, StateRpc rpc, JsonElement row)
            {
                var (raw, bits) = Write(rpc.Args);
                byte[] expected = Convert.FromHexString(row[1].GetString()!);
                int size = (bits + 7) / 8, at = 0;
                while (at < Math.Min(size, expected.Length) && raw[at] == expected[at]) at++;
                Expect(bits == row[0].GetInt32() && at == size, $"{what}: {bits} bits of {row[0].GetInt32()}, first difference in byte {at}");
            }
            var player = Account(100, "DiceNormal") with { Characters = [new("1051"), new("1020"), new("1033")] };
            var logins = official.GetProperty("logins");
            Same("login of a new account", (StateRpc)GachaSystem.Login(data, player)[0], logins[0]);
            Expect(GachaSystem.Login(data, player).Count == 1, "gifts of a new account");
            GachaBoard[] boards = [new(GachaSystem.LimitedPool, "44", false, 29, 124, 12), new(GachaSystem.PermanentPool, "65", false, 12, 76, 6, "1003")];
            string[] seen = [.. official.GetProperty("seen").EnumerateArray().Select(s => s.GetString()!)];
            Same("login of an old account", GachaSystem.LoginMessage(data.Lottery, boards, [boards[1], boards[0]], seen, false), logins[1]);
            Same("gifts of an old account", GachaSystem.GiftsMessage([.. official.GetProperty("gifts").EnumerateArray().Select(g =>
                GachaSystem.GiftData(g[1].GetInt32(), [.. g[2].EnumerateArray().Select(d => d.GetString()!)], g[0].GetString()!))]), logins[2]);
            foreach (var roll in official.GetProperty("rolls").EnumerateArray())
            {
                var script = new Script(new Random(1), roll.GetProperty("dice").EnumerateArray().Select(d => d.GetInt32()), roll.GetProperty("items").EnumerateArray().Select(d => d.GetString()!));
                var result = RollOn(player, "Lottery_Permanent", roll.GetProperty("count").GetInt32(), script);
                if (result.Player is null || script.Left > 0) { failures.Add($"official roll: {result.Description}, {script.Left} results left"); break; }
                Same($"official roll of {roll.GetProperty("count").GetInt32()}", (StateRpc)result.Messages[0], roll.GetProperty("reply"));
                Same("gifts after a roll", (StateRpc)result.Messages[1], roll.GetProperty("gifts"));
                player = result.Player;
            }
            Expect(player.Characters!.Count == 3 && Amount(player, "Characterawaken_Haniel") == 1 && Amount(player, "Characterawaken_Adler") == 1, "repeated characters");
            // 1 + 8 + 8 dice of 100, plus those that the rolls gave back.
            Expect(player.Gacha!.Boards is [{ Tens: 2, Total: 21, SinceS: 21, Chase: { ChaseId: "49", Rolled: 2 } }], "board after the official rolls");

            // The history: 21 rolls in pages of 5, newest first, and the state survives the database.
            Expect(Board(player, 6, new(new Random(1)), Wrapper.Enum(1)).Messages is [StateRpc size] && ReplyType(size) == 7, "history size");
            Expect(Board(player, 5, new(new Random(1)), Wrapper.Int32(5), Wrapper.Enum(1)).Messages is [StateRpc page] && ReplyType(page) == 6, "history page");
            Expect(player.Gacha.History!.Count == 21 && player.Gacha.History[0] is { ItemId: "1020", Dice: 1, Cell: 4 }, "history rows");
            Reopen(player, Expect);
        }

        // Rules, with an account that has everything.
        var rich = Account(1_000_000, "DiceNormal", "Dicelimite", "Annulith", "WeaponGacha");
        var lot = new GachaSystem.Lot(new Random(7));
        Expect(RollOn(Account(1, "DiceNormal"), "Lottery_Permanent", 10, lot) is { Player: not null, Messages: [StateRpc failed] } && ReplyType(failed) == 10, "roll without dice");
        Expect(RollOn(rich, "Lottery_Nothing", 1, lot).Messages is [StateRpc nothing] && ReplyType(nothing) == 10, "unknown board");
        var gems = RollOn(Account(1280, "Annulith"), "Lottery_Permanent", 10, lot);
        Expect(gems.Messages.Count > 1 && Amount(gems.Player!, "Annulith") == 0, "8 dice for the first ten rolls, paid with gems");
        var own = Account(1, "Dicelimite_Jin", "Dicelimite");
        own = own with { Items = [own.Items![0], own.Items[1]] };
        Expect(RollOn(own, "Lottery_Xun", 1, new Script(new Random(3), [3], [])) is { Player: { } spent } && spent.Items!.All(i => i.ItemId != "Dicelimite_Jin"), "the dice of the banner go first");

        // Long run on both kinds of board: guarantees, gifts, chases and probabilities.
        foreach (string module in new[] { "Lottery_Permanent", "Lottery_Xun" })
        {
            var info = data.Lottery.Module(module)!;
            var p = rich;
            int catches = 0, blocked = 0;
            int rolls = 0, s = 0, longest = 0, since = 0, won = 0, lost = 0;
            var cells = new Dictionary<int, int>();
            for (int i = 0; i < 1500; i++)
            {
                var r = RollOn(p with { Forks = [.. (p.Forks ?? []).TakeLast(1)], Items = [.. p.Items!.Select(x => x.ItemId is "DiceNormal" or "Dicelimite" ? x with { Amount = 100_000 } : x)] }, module, 10, lot);
                if (r.Player is null || r.Messages.Count < 2) { failures.Add($"{module}: {r.Description}"); break; }
                var before = p.Gacha?.Boards?[0].Chase;
                foreach (string sent in ChaseRounds(r.Messages[0]).Where(x => x.StartsWith("Chase_Success|")))
                {
                    string[] dice = sent.Split('|')[1].Split(',');
                    catches++;
                    if (dice[2] == "None" || dice[2] != dice[0]) blocked++;
                }
                p = r.Player;
                foreach (var pull in p.Gacha!.History!.TakeLast(10))
                {
                    rolls++; since++;
                    cells[pull.Cell] = cells.GetValueOrDefault(pull.Cell) + 1;
                    longest = Math.Max(longest, since);
                    if (data.Progression.Items[pull.ItemId] is { Type: "CHARACTER", Quality: "ORANGE" }) { s++; since = 0; }
                    if (pull.Items.Count(x => x == "Dice_ticket_01") > 0 && pull.Items[^1] == "Dice_ticket_01" && pull.Items.Count > 1) won++;
                }
                if (before is not null && p.Gacha.Boards![0].Chase != before) lost++;
            }
            Expect(catches > 0 && blocked == 0, $"{module}: {blocked} of {catches} catches would stop the board");
            log($"{module}: {catches} catches sent, {blocked} would stop the board");
            var board = p.Gacha!.Boards!.Single();
            Expect(longest <= 90 && longest > 70, $"{module}: {longest} rolls without an S");
            Expect(board.Total == rolls && board.Tens == rolls / 10, $"{module}: {board.Total} rolls counted");
            double rate = 100.0 * s / rolls;
            Expect(rate is > 1.5 and < 2.4, $"{module}: {rate:0.00}% S");
            if (info.Gifts.Count > 0)
                Expect(p.Gacha.Modules!.Single().Paid == 200 && info.Gifts.All(g => Amount(p, GachaSystem.Canonical(data, data.DropSequences[data.DropGroups[g.Drop][0].SequenceId][0].ItemId)) == 1), $"{module}: gifts");
            Expect(p.Characters!.GroupBy(c => c.CharacterId).All(g => g.Count() == 1), $"{module}: repeated character in the account");
            Expect(p.Items!.Where(i => i.ItemId.StartsWith("Characterawaken", StringComparison.OrdinalIgnoreCase)).All(i => i.Amount <= 6), $"{module}: awakening items");
            log($"{module}: {rolls} rolls, {rate:0.00}% S, at most {longest} without one, guaranteed {cells.GetValueOrDefault(50)}, chases won {won}");
        }

        // A chase: from cell 48 a 1 starts it at 49 (guard in 4); 6 and 6 pass it, three ones do not.
        PlayerProfile At(string cell, GachaChase? chase = null, int sinceS = 0, bool super = false, int total = 20) => rich with { Gacha = new PlayerGacha([new GachaBoard(GachaSystem.PermanentPool, cell, super, sinceS, total, 9, null, chase)]) };
        PlayerProfile Step(PlayerProfile p, int dice) => RollOn(p, "Lottery_Permanent", 1, new Script(new Random(5), [dice], [])).Player!;
        var chase1 = Step(At("48"), 1);
        Expect(chase1.Gacha!.Boards![0].Chase is { ChaseId: "49", Rolled: 0 }, "chase started");
        var caught = Step(Step(chase1, 6), 6);
        Expect(caught.Gacha!.Boards![0] is { Chase: null, Cell: "7" } && Amount(caught, "Dice_ticket_01") >= 30, $"chase won: {caught.Gacha.Boards[0]}");
        foreach (var (name, from, die, expected) in new[] { ("caught", chase1, 6, "Chasing"), ("caught", Step(chase1, 6), 6, "Chase_Success"), ("escaped", Step(Step(chase1, 1), 1), 1, "Chase_Failed") })
        {
            var sent = ChaseRounds(RollOn(from, "Lottery_Permanent", 1, new Script(new Random(5), [die], [])).Messages[0]);
            log($"chase round: {string.Join(" / ", sent)}");
            Expect(sent.Count == 1 && sent[0].StartsWith(expected + "|"), $"{name}: {expected} expected");
            if (sent.Count != 1) continue;
            string[] dice = sent[0].Split('|')[1].Split(',');
            Expect(expected == "Chase_Success" ? dice.Length == 3 && dice[0] != "None" && dice[2] == dice[0] : dice.Length == 4 && dice.All(d => d == "None"), $"{expected}: dice the client reads {string.Join(",", dice)}");
        }
        var escaped = Step(Step(Step(chase1, 1), 1), 1);
        Expect(escaped.Gacha!.Boards![0].Chase is null && Amount(escaped, "Dice_ticket_01") < 30, "chase lost");
        // The 70th roll without an S opens the special board, the 90th gives it without moving.
        Expect(Step(At("20", null, 69), 1).Gacha!.Boards![0] is { SinceS: 0 } or { Super: true, SinceS: 70 }, "special board");
        Expect(Step(At("20", null, 89, true), 1).Gacha!.Boards![0] is { SinceS: 0, Super: false, Cell: "20" }, "guaranteed S");
        // The choice of an S after 50 rolls, only once.
        Expect(Board(At("20"), 7, lot, Wrapper.Name("Lottery_Permanent"), Wrapper.Name("1003")).Player is null, "choice before 50 rolls");
        var choice = Board(At("20", total: 50), 7, lot, Wrapper.Name("Lottery_Permanent"), Wrapper.Name("1003"));
        Expect(choice.Player?.Characters!.Any(c => c.CharacterId == "1003") == true && ReplyType(choice.Messages[0]) == 8, "choice of an S");
        Expect(Board(choice.Player ?? rich, 7, lot, Wrapper.Name("Lottery_Permanent"), Wrapper.Name("1023")).Player is null, "second choice");
        // Copies 2 to 7 of an S give the awakening item; later ones only tickets.
        var full = rich with { Characters = [new("1051"), new("1003")], Obtained = new() { ["characterawaken_sagiri"] = 6 }, Gacha = At("20", total: 50).Gacha };
        var eighth = Board(full, 7, lot, Wrapper.Name("Lottery_Permanent"), Wrapper.Name("1003")).Player!;
        Expect(Amount(eighth, "Characterawaken_Sagiri") == 0 && Amount(eighth, "Dice_ticket_01") == 80, "eighth copy");
        Expect(Board(rich, 12, lot, Wrapper.Name("LotteryDiceSkin")).Messages is [StateRpc skin] && ReplyType(skin) == 13, "dice skin");

        // Forks: published 4.19 % S (1.68 % the promoted one), 13.47 % A.
        var pool = data.Lottery.Forks["ForkLottery_Nanali"];
        var state = new GachaForks();
        int orange = 0, purple = 0, promoted = 0, worstS = 0, worstUp = 0;
        const int Forks = 300_000;
        for (int i = 0; i < Forks; i++)
        {
            (int hadS, int hadUp) = (state.SinceS, state.SinceUp);
            (string fork, string quality, state) = ForkLotterySystem.Take(data, pool, state, lot);
            if (quality == "ORANGE") orange++;
            if (quality == "PURPLE") purple++;
            if (state.SinceUp == 0) promoted++;
            (worstS, worstUp) = (Math.Max(worstS, hadS + 1), Math.Max(worstUp, hadUp + 1));
        }
        (double sRate, double aRate, double upRate) = (100.0 * orange / Forks, 100.0 * purple / Forks, 100.0 * promoted / Forks);
        log($"Forks: {sRate:0.00}% S, {upRate:0.00}% promoted, {aRate:0.00}% A; S in {worstS}, promoted in {worstUp}");
        Expect(Math.Abs(sRate - 4.19) < 0.2 && Math.Abs(aRate - 13.47) < 0.4 && Math.Abs(upRate - 1.68) < 0.15 && worstS <= 60 && worstUp <= 80, "Fork probabilities");
        var bought = Fork(rich, 0, lot, Wrapper.Name(pool.Id));
        Expect(bought.Player is { Forks.Count: 10 } b && Amount(b, "WeaponGacha") == 999_990 && b.Gacha!.History!.Count == 10 && ReplyType(bought.Messages[0]) == 0, $"Fork purchase: {bought.Description}");
        Expect(Fork(Account(1599, "Annulith"), 0, lot, Wrapper.Name(pool.Id)).Player is null, "Forks without keys");
        Expect(Fork(rich, 1, lot, Wrapper.Name(pool.Id)).Messages is [StateRpc g1] && ReplyType(g1) == 1, "Fork guarantee");
        Expect(Fork(bought.Player!, 2, lot).Messages is [StateRpc g2] && ReplyType(g2) == 2, "Fork history size");
        Expect(Fork(bought.Player!, 3, lot, Wrapper.Int32(1)).Messages is [StateRpc g3] && ReplyType(g3) == 3, "Fork history page");
        var picked = Fork(bought.Player!, 4, lot, Wrapper.Name("ForkLottery_Xun"), Wrapper.Name("ForkLottery_Kaesi"));
        Expect(picked.Player?.Gacha?.Forks?.Selected == "ForkLottery_Kaesi", "Fork lottery chosen");
        Reopen(picked.Player!, Expect);
        // Every board and Fork lottery of the tables can be played.
        foreach (var module in data.Lottery.Modules)
            Expect(RollOn(rich, module.Id, 10, lot).Messages.Count > 1 == data.Lottery.Cells["1"].Prizes.ContainsKey(module.Id), $"board {module.Id}");
        foreach (string id in data.Lottery.Forks.Keys) Expect(Fork(rich, 0, lot, Wrapper.Name(id)).Player is not null, $"Fork lottery {id}");

        // Accounts of a copy of a real database: ten rolls, and nothing else of the account changes.
        if (accountsCopy is not null)
            foreach (string uid in uids)
            {
                PlayerDatabase Open() => new("0,0,0", "x", accountsCopy);
                if (Open().FindPlayer(uid) is not { } found) { failures.Add($"account {uid} not found"); continue; }
                var given = RewardSystem.Apply(data, found, [new("DiceNormal", 10)]);
                var played = RollOn(given, "Lottery_Permanent", 10, lot).Player;
                Open().Update(uid, _ => played!);
                var read = Open().FindPlayer(uid)!;
                string Rest(PlayerProfile p) => JsonSerializer.Serialize(p with { Gacha = null, Items = null, Forks = null, Characters = null, Obtained = null, NextItemSerial = 0 });
                Expect(JsonSerializer.Serialize(read.Gacha) == JsonSerializer.Serialize(played!.Gacha) && Rest(read) == Rest(found), $"account {uid} after the rolls");
                Expect(found.Characters?.All(c => read.Characters!.Any(r => r.CharacterId == c.CharacterId && r.Level == c.Level)) != false, $"characters of {uid}");
            }

        foreach (string failure in failures) log("FAIL " + failure);
        log(failures.Count == 0 ? "gacha-check PASS" : $"gacha-check: {failures.Count} failures");
        return failures.Count == 0;
    }

    static void Reopen(PlayerProfile player, Action<bool, string> expect)
    {
        string path = Path.Combine(Path.GetTempPath(), $"mint-gacha-{Guid.NewGuid():N}.db");
        PlayerDatabase Open() => new("0,0,0", "x", path);
        try
        {
            Open().GetOrCreatePlayer("1");
            Open().Update("1", p => p with { Gacha = player.Gacha });
            var read = Open().GetOrCreatePlayer("1").Gacha;
            expect(JsonSerializer.Serialize(read) == JsonSerializer.Serialize(player.Gacha), "lottery state after reopening the database");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (string file in new[] { path, path + "-wal", path + "-shm" }) if (File.Exists(file)) File.Delete(file);
        }
    }
}
