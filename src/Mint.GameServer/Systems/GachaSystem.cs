using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>
/// The dice boards ("Monopoly", F-207). The client only asks for rolls: the server throws the dice, moves the piece and
/// decides the prizes, and the client plays what it receives. Message formats come from the 27/12 capture (21 rolls,
/// re-encoded byte by byte in gacha-check) and, for the history and the S choice, from the readers of HTGame.exe.
/// </summary>
internal static class GachaSystem
{
    public const int RequestFn = 710, ReplyFn = 340, LoginFn = 323, GiftsFn = 465;
    // EMonopolyRPCMsgCToS
    const int RollRequest = 1, EndRequest = 4, HistoryRequest = 5, HistorySizeRequest = 6, ChooseRequest = 7, SeenRequest = 8, RedPointRequest = 10, SkinRequest = 12;
    // EMonopolyRPCMsgSToC
    const int RollReply = 1, HistoryReply = 6, HistorySizeReply = 7, ChooseReply = 8, FailedReply = 10, GiftReply = 11, SkinReply = 13;

    /// <summary>All the boards of limited characters share this state (the official login sends only these two).</summary>
    const string SharedBoard = "Lottery_Nanali", PermanentBoard = "Lottery_Permanent";
    public const string PermanentPool = "CardPool_NewRole", LimitedPool = "CardPool_Character";
    const string Skin = "LotteryDiceSkin"; // the one every account has

    /// <summary>Dice of the account: the default one and those whose item it has (E-22).</summary>
    public static IReadOnlyList<string> OwnedSkins(GameDataManager data, PlayerProfile player) =>
        [Skin, .. data.Progression.DiceSkins.Where(s => s != Skin && player.Items?.Any(i => i.ItemId.Equals(s, StringComparison.OrdinalIgnoreCase)) == true)];

    static string CurrentSkin(GameDataManager data, PlayerProfile player) =>
        OwnedSkins(data, player).FirstOrDefault(s => s == player.Events?.DiceSkin) ?? Skin;
    public const string Gem = "Annulith", RareTicket = "Dice_ticket_01";
    public const int GemsPerRoll = 160;
    // Beginner rules of the permanent board (game texts): five cheaper ten-rolls and one S character to choose.
    const int CheapTens = 5, CheapPrice = 8, ChoiceRolls = 50;
    /// <summary>The first roll of the account in the permanent board: named so in the tables, and it matches the official one.</summary>
    const string FirstDrop = "drop_Monopoly_first_drop";
    const int GuaranteeClass = 50; // Cell_Guarantee
    // Reasons of the inventory notices in the capture.
    const int TenReason = 27, SingleReason = 29;
    public const int PageSize = 5, HistoryDays = 180, HistoryMax = 1000; // defaults of the client's own state

    /// <summary>Dice and picks. The checks replace it to repeat the official rolls.</summary>
    internal class Lot(Random random)
    {
        public virtual int Dice() => random.Next(1, 7);
        /// <summary>Index of one of the options, by weight.</summary>
        public virtual int Pick(IReadOnlyList<(string Item, double Weight)> options)
        {
            double at = random.NextDouble() * options.Sum(o => o.Weight);
            for (int i = 0; i < options.Count; i++)
                if ((at -= options[i].Weight) < 0) return i;
            return options.Count - 1;
        }
    }

    internal sealed record LotteryItem(string Id, long Count = 0, bool IsNew = false)
    {
        public static readonly LotteryItem None = new("None");
    }
    internal sealed record Award(LotteryItem Item, LotteryItem Fixed, IReadOnlyList<LotteryItem> Drops, IReadOnlyList<LotteryItem> Extra, IReadOnlyList<LotteryItem> Melted)
    {
        public static readonly Award None = new(LotteryItem.None, LotteryItem.None, [], [], []);
    }
    internal sealed record Dice(int Number, IReadOnlyList<string> Cells, string Start, string End, string Caught = "None")
    {
        public static readonly Dice None = new(0, [], "None", "None");
    }
    internal sealed record Round(int Index, bool Ten, string Chase, string Module, string Status, int ChaseIndex, Award Prize, Award Extra, Award ChasePrize,
        bool Super, bool NextSuper, bool Guaranteed, int SinceS, int Chased, Dice Roll, Dice ChaseRoll, IReadOnlyList<Dice> Rolls, string Zone, int Total);

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, DateTimeOffset now, Random random) =>
        channel == 4 && function == RequestFn ? Handle(data, player, args, now, new Lot(random)) : null;

    internal static Outcome Handle(GameDataManager data, PlayerProfile player, RpcReader args, DateTimeOffset now, Lot lot)
    {
        int type = args.Enum(4);
        var values = Values(args);
        switch (type)
        {
            case RollRequest: return Roll(data, player, Name(values, 1), Int(values, 0), now, lot);
            case EndRequest or RedPointRequest: return new Outcome(player, "board seen", []); // the official server does not answer
            case SeenRequest:
                return data.Lottery.Module(Name(values, 0)) is { } seen
                    ? new Outcome(player with { Gacha = Update(State(player), seen.Id, m => m with { Seen = true }) }, $"{seen.Id} opened", []) : Outcome.Refuse("unknown board");
            case HistorySizeRequest:
            {
                int card = Int(values, 0), pages = Pages(History(player, card).Count);
                return new Outcome(player, "board history", [Reply(HistorySizeReply, Wrapper.Int32(pages), Wrapper.Int32(card))]);
            }
            case HistoryRequest:
            {
                int page = Int(values, 0), card = Int(values, 1);
                return new Outcome(player, $"board history page {page}", [Reply(HistoryReply, Wrapper.Int32(page), Wrapper.Int32(card),
                    HistoryRows([.. History(player, card).Skip((Math.Max(1, page) - 1) * PageSize).Take(PageSize)]))]);
            }
            case ChooseRequest: return Choose(data, player, values);
            case SkinRequest:
                return OwnedSkins(data, player).FirstOrDefault(s => s.Equals(Name(values, 0), StringComparison.OrdinalIgnoreCase)) is { } dice
                    ? new Outcome(player with { Events = (player.Events ?? PlayerEvents.Empty) with { DiceSkin = dice } }, $"dice skin {dice}", [Reply(SkinReply, Wrapper.Name(dice))])
                    : Outcome.Refuse($"dice skin {Name(values, 0)} is not owned");
            default: return Outcome.Refuse($"board request {type} is not known");
        }
    }

    // ---- rolls ----

    static Outcome Roll(GameDataManager data, PlayerProfile player, string moduleId, int count, DateTimeOffset now, Lot lot)
    {
        // The client waits for an answer with its dice locked, so a refusal is also a message.
        Outcome Failed(string why) => new(player, $"roll refused: {why}", [new StateRpc(ReplyFn, w => { WriteType(w, FailedReply); w.Default(); })]);
        if (data.Lottery.Module(moduleId) is not { } module) return Failed($"unknown board {moduleId}");
        if (count is not (1 or 10)) return Failed($"{count} rolls");
        if (!data.Lottery.Cells.Values.Any(c => c.Prizes.ContainsKey(module.Id))) return Failed($"{module.Id} has no prizes in this version");

        var gacha = State(player);
        var board = Board(gacha, module.Pool) ?? new GachaBoard(module.Pool, module.Start);
        int price = count == 10 && module.Pool == PermanentPool && board.Tens < CheapTens ? CheapPrice : count;
        if (Pay(player, [module.SuperCost, module.MainCost], price) is not { } after) return Failed("not enough dice");

        bool chasing = board.Chase is not null;
        var rounds = new List<Round>();
        var history = new List<GachaPull>();
        int lastDice = 0;
        for (int i = 0; i < count; i++)
        {
            bool first = board.Total == 0 && module.Pool == PermanentPool;
            board = board with { Total = board.Total + 1, SinceS = board.SinceS + 1 };
            int sinceS = board.SinceS;
            bool super = board.Super, guaranteed = sinceS >= module.Guarantee;
            var prize = Award.None;
            var roll = new Dice(0, [], board.Cell, board.Cell);
            int cellClass = GuaranteeClass;
            if (guaranteed) (after, prize) = Draw(data, after, module.GuaranteeDrop, lot); // the piece stays where it is
            else
            {
                roll = Move(data.Lottery, board.Cell, first ? 1 : lot.Dice());
                var types = data.Lottery.Cells[roll.End].Prizes[module.Id];
                var cell = module.Cells.First(c => c.Type.Equals(super ? types.Super ?? types.Base : types.Base, StringComparison.OrdinalIgnoreCase));
                cellClass = cell.Class;
                (after, prize) = Draw(data, after, first ? FirstDrop : cell.Drop, lot);
                board = board with { Cell = roll.End };
            }

            var (chaseId, status, chaseIndex, chased) = ("None", "None", -1, 0);
            var (chaseRoll, chasePrize) = (Dice.None, Award.None);
            var rolls = new List<Dice> { roll };
            if (board.Chase is { } chase && !guaranteed && data.Lottery.Module(chase.ModuleId)?.Chases.FirstOrDefault(c => c.Id == chase.ChaseId) is { } target)
            {
                string guard = GuardCell(data.Lottery, target, chase.Rolled);
                (chaseId, chaseIndex, chased) = (chase.ChaseId, chase.Rolled + 1, chase.Rolled + 1);
                if (roll.Cells.Contains(guard))
                {
                    // Not captured, read in the client (F-304): it looks for the caught cell only in the first dice of the list, so the
                    // empty one of the other chase rounds cannot go before it (E-70: the piece stopped there for ever).
                    status = "Chase_Success";
                    rolls = [roll = roll with { Caught = guard }];
                    (after, chasePrize) = Draw(data, after, target.Drop, lot);
                    board = board with { Chase = null };
                }
                else
                {
                    status = chased >= target.Rolls ? "Chase_Failed" : "Chasing";
                    chaseRoll = Move(data.Lottery, guard, target.Dice);
                    board = board with { Chase = chased >= target.Rolls ? null : chase with { Rolled = chased } };
                    rolls.Insert(0, new Dice(lastDice, [], "None", "None"));
                }
            }
            else if (!guaranteed && board.Chase is null && module.Chases.FirstOrDefault(c => c.Active == roll.End) is { } started)
            {
                (chaseId, status) = (started.Id, "SpawnChase");
                board = board with { Chase = new GachaChase(started.Id, module.Id) };
                chasing = true;
            }
            lastDice = roll.Number;

            var extra = Award.None;
            if (board.Total % 10 == 0) (after, extra) = Draw(data, after, module.ExtraDrop, lot);
            if (IsS(data, prize.Item.Id) || IsS(data, extra.Item.Id)) board = board with { SinceS = 0, Super = false };
            else if (sinceS >= module.Upgrade) board = board with { Super = true };

            rounds.Add(new Round(i, count == 10, chaseId, module.Id, status, chaseIndex, prize, extra, chasePrize, super, board.Super, guaranteed, sinceS, chased,
                roll, chaseRoll, rolls, Zone(data.Lottery, board.Cell), board.Total));
            history.Add(new GachaPull(false, prize.Item.Id, roll.Number, cellClass,
                [.. prize.Drops.Concat(extra.Drops).Concat(chasePrize.Drops).Select(d => d.Id)], module.Pool, module.Id, now.LocalDateTime.Ticks));
        }
        if (count == 10) board = board with { Tens = board.Tens + 1 };

        gacha = Update(State(player), module.Id, m => m with { Rolls = m.Rolls + count });
        gacha = gacha with { Boards = Replace(gacha.Boards, board, b => b.Pool == board.Pool), History = Remember(gacha.History, history, now) };
        var gifts = new List<RewardSystem.Reward>();
        var progress = gacha.Modules!.First(m => m.ModuleId == module.Id);
        foreach (var gift in module.Gifts.Where(g => g.Rolls > progress.Paid && g.Rolls <= progress.Rolls).OrderBy(g => g.Rolls))
        {
            (after, var given) = Draw(data, after, gift.Drop, lot);
            gifts.AddRange((given.Melted.Count > 0 ? given.Melted : given.Drops).Select(d => new RewardSystem.Reward(d.Id, d.Count)));
            gacha = Update(gacha, module.Id, m => m with { Paid = gift.Rolls });
        }
        after = after with { Gacha = gacha };

        var messages = new List<Outgoing> { RollMessage(data.Lottery, rounds, count, board, module.Id, chasing ? board.Chase is { } c2 ? [c2] : [] : null) };
        messages.Add(Reply(GiftReply, Wrapper.Name(module.Id), new Wrapper(38, Gift(module, gacha).ToArray(), "FMonopolyLotteryGiftData")));
        ProgressionSystem.AddStacks(messages, player, after, count == 10 ? TenReason : SingleReason, toast: true, markNew: true);
        if (gifts.Count > 0) messages.Add(ProgressionSystem.Popup(gifts));
        return new Outcome(after, $"{module.Id}: {count} rolls, {string.Join(", ", rounds.Select(r => r.Prize.Item.Id))}", messages);
    }

    /// <summary>Where the piece goes. A cell with a side path is left through it.</summary>
    internal static Dice Move(LotteryTables t, string from, int steps)
    {
        var path = new List<string>();
        string at = from;
        for (int i = 0; i < steps; i++) path.Add(at = i == 0 && t.Cells[at].Skip is { } side ? side : t.Cells[at].Next);
        return new Dice(steps, path, from, at);
    }

    /// <summary>The one that runs away starts at its cell and moves after each roll of the player.</summary>
    static string GuardCell(LotteryTables t, LotteryChase chase, int rolled)
    {
        string cell = chase.Spawn;
        for (int i = 0; i < rolled; i++) cell = Move(t, cell, chase.Dice).End;
        return cell;
    }

    static string Zone(LotteryTables t, string cell) => t.Cells.TryGetValue(cell, out var c) && c.Zone.Length > 0 ? c.Zone : "None";

    /// <summary>Takes a prize of a drop group and gives it to the account; what it already has is turned into tickets.</summary>
    /// <remarks>
    /// One row of weight 1 beside smaller ones is always given and the others are the choices (the probabilities published by
    /// the game and the captured rolls agree); otherwise the weights of all the rows decide.
    /// </remarks>
    internal static (PlayerProfile Player, Award Award) Draw(GameDataManager data, PlayerProfile player, string drop, Lot lot)
    {
        if (!data.DropGroups.TryGetValue(drop, out var rows)) throw new InvalidDataException($"Drop {drop} is not in the tables.");
        var options = rows.Select(r => (Row: r, Item: data.DropSequences[r.SequenceId])).ToList();
        var sure = options.Count > 1 && options.Count(o => o.Row.Weight == 1.0) == 1 && options.All(o => o.Row.Weight <= 1.0)
            ? options.First(o => o.Row.Weight == 1.0) : default;
        if (sure.Row is not null) options.Remove(sure);
        LotteryItem Take((DropGroupRow Row, List<DropSequenceRow> Item) o)
        {
            var item = o.Item.Count == 1 ? o.Item[0] : o.Item[lot.Pick([.. o.Item.Select(s => (s.ItemId, (double)s.Weight))])];
            return new LotteryItem(Canonical(data, item.ItemId), (long)item.MinNum * Math.Max(1, o.Row.Multiplier));
        }
        var chosen = Take(options[options.Count == 1 ? 0 : lot.Pick([.. options.Select(o => (o.Item[0].ItemId, o.Row.Weight))])]);
        var (fixedItem, extra, melted) = (LotteryItem.None, new List<LotteryItem>(), new List<LotteryItem>());
        var gained = new List<RewardSystem.Reward>();
        if (sure.Row is not null)
        {
            fixedItem = Take(sure);
            gained.Add(new(fixedItem.Id, fixedItem.Count));
        }
        var info = data.Progression.Items.GetValueOrDefault(chosen.Id);
        if (info?.Type == "FORK")
        {
            chosen = chosen with { IsNew = !HasFork(player, chosen.Id) };
            gained.Add(new(chosen.Id, chosen.Count));
            extra.AddRange(ForkExtra(data, info.Quality).Select(e => new LotteryItem(e.ItemId, e.Amount)));
            gained.AddRange(extra.Select(e => new RewardSystem.Reward(e.Id, e.Count)));
        }
        else if (info?.Type is "CHARACTER" or "FASHION" or "GLIDE" or "VEHICLE_SKIN")
        {
            bool owned = info.Type == "CHARACTER" ? player.Characters?.Any(c => Same(c.CharacterId, chosen.Id)) == true : Amount(player, chosen.Id) > 0;
            if (owned)
            {
                melted.AddRange(Melt(data, player, chosen.Id).Select(m => new LotteryItem(m.ItemId, m.Amount)));
                gained.AddRange(melted.Select(m => new RewardSystem.Reward(m.Id, m.Count)));
            }
            else
            {
                chosen = chosen with { IsNew = true };
                gained.Add(new(chosen.Id, chosen.Count));
            }
        }
        else gained.Add(new(chosen.Id, chosen.Count));
        return (RewardSystem.Apply(data, player, gained), new Award(chosen, fixedItem, sure.Row is null ? [chosen] : [fixedItem, chosen], extra, melted));
    }

    /// <summary>A repeated character gives one awakening item and tickets until there are enough to awaken it fully; then only tickets.</summary>
    static IReadOnlyList<ItemCost> Melt(GameDataManager data, PlayerProfile player, string id)
    {
        var result = new List<ItemCost>();
        foreach (var part in data.Progression.Items[id].Melt ?? [])
        {
            string item = Canonical(data, part.ItemId);
            var info = data.Progression.Items.GetValueOrDefault(item);
            if (info?.Type == "CHARACTER_FRAGMENT")
            {
                long had = Math.Max(player.Obtained?.GetValueOrDefault(item.ToLowerInvariant()) ?? 0,
                    Amount(player, item) + (player.Characters?.FirstOrDefault(c => Same(c.CharacterId, id))?.AwakenLevel ?? 0));
                if (had >= info.MaxAmount) { result.AddRange(info.Melt ?? []); continue; }
            }
            result.Add(part with { ItemId = item });
        }
        return [.. result.GroupBy(r => r.ItemId, StringComparer.OrdinalIgnoreCase).Select(g => new ItemCost(g.Key, g.Sum(r => r.Amount)))];
    }

    internal static IReadOnlyList<ItemCost> ForkExtra(GameDataManager data, string quality) =>
        data.Lottery.Forks.Values.FirstOrDefault()?.Extra.GetValueOrDefault(quality) ?? [];

    internal static bool HasFork(PlayerProfile player, string id) => player.Forks?.Any(f => Same(f.ForkId, id)) == true;
    static bool IsS(GameDataManager data, string id) => data.Progression.Items.GetValueOrDefault(id) is { Type: "CHARACTER", Quality: "ORANGE" };
    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    static long Amount(PlayerProfile player, string id) => player.Items?.FirstOrDefault(i => Same(i.ItemId, id))?.Amount ?? 0;

    internal static string Canonical(GameDataManager data, string id) => data.Progression.ItemId(id);

    /// <summary>Takes the price from each currency in turn; what is missing is paid with gems.</summary>
    internal static PlayerProfile? Pay(PlayerProfile player, IReadOnlyList<string> currencies, int price)
    {
        var cost = new List<RewardSystem.Reward>();
        long left = price;
        foreach (string currency in currencies.Where(c => c is not ("" or "None")))
            if (Math.Min(left, Amount(player, currency)) is > 0 and var part)
            {
                cost.Add(new(currency, part));
                left -= part;
            }
        if (left > 0) cost.Add(new(Gem, left * GemsPerRoll));
        return RewardSystem.Spend(player, cost);
    }

    static Outcome Choose(GameDataManager data, PlayerProfile player, IReadOnlyList<Wrapper> values)
    {
        string[] names = [Name(values, 0), Name(values, 1)];
        if (names.Select(data.Lottery.Module).FirstOrDefault(m => m is not null) is not { } module) return Outcome.Refuse("unknown board");
        if (module.Choice.FirstOrDefault(c => names.Any(n => Same(n, c))) is not { } wanted) return Outcome.Refuse($"{string.Join("/", names)} cannot be chosen");
        var gacha = State(player);
        if (Board(gacha, module.Pool) is not { Chosen: null } board || board.Total < ChoiceRolls) return Outcome.Refuse("the S character cannot be chosen yet");
        PlayerProfile after;
        if (player.Characters?.Any(c => Same(c.CharacterId, wanted)) == true)
            after = RewardSystem.Apply(data, player, [.. Melt(data, player, wanted).Select(m => new RewardSystem.Reward(m.ItemId, m.Amount))]);
        else after = RewardSystem.Apply(data, player, [new(wanted, 1)]);
        board = board with { Chosen = wanted };
        after = after with { Gacha = gacha with { Boards = Replace(gacha.Boards, board, b => b.Pool == board.Pool) } };
        var messages = new List<Outgoing> { Reply(ChooseReply, Wrapper.Name(module.Id), new Wrapper(38, Map(data.Lottery, board).ToArray(), "FMonopolyMapData")) };
        ProgressionSystem.AddStacks(messages, player, after, TenReason, toast: true, markNew: true);
        return new Outcome(after, $"S character chosen: {wanted}", messages);
    }

    // ---- state ----

    internal static PlayerGacha State(PlayerProfile player) => player.Gacha ?? PlayerGacha.Empty;
    static GachaBoard? Board(PlayerGacha gacha, string pool) => gacha.Boards?.FirstOrDefault(b => b.Pool == pool);

    static List<T> Replace<T>(IReadOnlyList<T>? list, T value, Func<T, bool> same)
    {
        var result = (list ?? []).ToList();
        int at = result.FindIndex(x => same(x));
        if (at >= 0) result[at] = value; else result.Add(value);
        return result;
    }

    static PlayerGacha Update(PlayerGacha gacha, string module, Func<GachaModule, GachaModule> change) =>
        gacha with { Modules = Replace(gacha.Modules, change(gacha.Modules?.FirstOrDefault(m => m.ModuleId == module) ?? new GachaModule(module)), m => m.ModuleId == module) };

    internal static IReadOnlyList<GachaPull> Remember(IReadOnlyList<GachaPull>? history, IReadOnlyList<GachaPull> added, DateTimeOffset now)
    {
        long oldest = now.LocalDateTime.AddDays(-HistoryDays).Ticks;
        return [.. (history ?? []).Concat(added).Where(p => p.Ticks >= oldest).TakeLast(HistoryMax)];
    }

    /// <summary>Rolls of a kind of board (ECardPoolType: 1 permanent, 2 limited), the last one first.</summary>
    static List<GachaPull> History(PlayerProfile player, int card)
    {
        string pool = card switch { 1 => PermanentPool, 2 => LimitedPool, _ => "" };
        return [.. (State(player).History ?? []).Where(p => !p.Fork && p.Pool == pool).Reverse()];
    }

    internal static int Pages(int rows) => (rows + PageSize - 1) / PageSize;

    // ---- messages ----

    /// <summary>Boards of the account when it enters the world, and the progress of their gifts.</summary>
    public static IReadOnlyList<Outgoing> Login(GameDataManager data, PlayerProfile player)
    {
        if (data.Lottery.Modules.Count == 0) return [];
        var gacha = State(player);
        GachaBoard[] boards = [Board(gacha, LimitedPool) ?? new(LimitedPool), Board(gacha, PermanentPool) ?? new(PermanentPool)];
        var messages = new List<Outgoing>
        {
            LoginMessage(data.Lottery, boards, [.. (gacha.Boards ?? []).Where(b => b.Total > 0)],
                [.. (gacha.Modules ?? []).Where(m => m.Seen).Select(m => m.ModuleId)], boards[1].Total == 0, OwnedSkins(data, player), CurrentSkin(data, player)),
        };
        var rolled = (gacha.Modules ?? []).Where(m => m.Rolls > 0 && data.Lottery.Module(m.ModuleId) is not null).ToList();
        if (rolled.Count > 0) messages.Add(GiftsMessage([.. rolled.Select(m => Gift(data.Lottery.Module(m.ModuleId)!, gacha))]));
        return messages;
    }

    internal static StateRpc LoginMessage(LotteryTables t, IReadOnlyList<GachaBoard> boards, IReadOnlyList<GachaBoard> rolled, IReadOnlyList<string> seen, bool beginner, IReadOnlyList<string>? skins = null, string skin = Skin)
    {
        var maps = Join(boards, b => Map(t, b));
        var chases = Join(rolled, b => Chases(t, b));
        return new StateRpc(LoginFn, w => w.Wrappers(new Wrapper(36, maps, "FMonopolyMapData"), new Wrapper(36, chases, "FMonopolyCachedChaseData"),
            Wrapper.Names(seen), Wrapper.Bool(beginner), Wrapper.Names([.. skins ?? [Skin]]), Wrapper.Name(skin)));
    }

    internal static StateRpc GiftsMessage(IReadOnlyList<Bytes> gifts)
    {
        var all = Join(gifts, g => g);
        return new StateRpc(GiftsFn, w => w.Wrappers(new Wrapper(36, all, "FMonopolyLotteryGiftData")));
    }

    /// <param name="chases">The chase in progress, an empty list to take it away, or null if there was none.</param>
    static StateRpc RollMessage(LotteryTables t, IReadOnlyList<Round> rounds, int count, GachaBoard board, string module, IReadOnlyList<GachaChase>? chases)
    {
        var values = new List<Wrapper>
        {
            new(36, Join(rounds, Write), "FMonopolyRoundData"), Wrapper.Int32(count), new(38, Map(t, board).ToArray(), "FMonopolyMapData"),
            Wrapper.Name(module), Wrapper.Bool(chases is not null),
        };
        if (chases is not null) values.Add(new Wrapper(38, Chases(t, board).ToArray(), "FMonopolyCachedChaseData"));
        return Reply(RollReply, [.. values]);
    }

    static void WriteType(RpcWriter w, int type)
    {
        w.Raw.WriteBit(true);
        w.Raw.WriteBits((ulong)type, 4);
    }

    static StateRpc Reply(int type, params Wrapper[] values) => new(ReplyFn, w => { WriteType(w, type); w.Wrappers(values); });

    internal static byte[] Join<T>(IReadOnlyList<T> values, Func<T, Bytes> write)
    {
        var bytes = new Bytes().Int(values.Count);
        foreach (var value in values) bytes.Append(write(value));
        return bytes.ToArray();
    }

    static string MapType(bool super) => super ? "EMonopolyMapType::EMMT_Super_Map" : "EMonopolyMapType::EMMT_Base_Map";
    const string NoSidePath = "EMonopolySidePathType::EMSPT_None";

    /// <summary>FMonopolyMapData.</summary>
    static Bytes Map(LotteryTables t, GachaBoard b) => new Bytes()
        .Text(b.Pool == PermanentPool ? PermanentBoard : SharedBoard).Text(MapType(b.Super)).Text(b.Cell).Text("None").Text(MapType(b.Super)).Text(NoSidePath).Text(b.Pool)
        .Text(Zone(t, b.Cell)).Int(b.SinceS).Int(b.Total).Int(b.Total % 10).Int(b.Total).Byte(b.Chosen is null ? (byte)0 : (byte)1).Int(b.Tens).Text("None");

    /// <summary>FMonopolyLotteryGiftData. How the client asks for a gift is not known, so Mint gives them and they appear as taken.</summary>
    static Bytes Gift(LotteryModule module, PlayerGacha gacha)
    {
        var progress = gacha.Modules?.FirstOrDefault(m => m.ModuleId == module.Id) ?? new GachaModule(module.Id);
        var taken = module.Gifts.Where(g => g.Rolls <= progress.Paid).OrderBy(g => g.Rolls).Select(g => g.Drop).ToList();
        return GiftData(progress.Rolls, taken, module.Id);
    }

    internal static Bytes GiftData(int rolls, IReadOnlyList<string> taken, string module)
    {
        var names = Join(taken, n => new Bytes().Text(n));
        return new Bytes().Int(rolls).Raw(names).Raw(names).Text(module);
    }

    /// <summary>FMonopolyCachedChaseData.</summary>
    static Bytes Chases(LotteryTables t, GachaBoard b)
    {
        string module = b.Chase?.ModuleId ?? (b.Pool == PermanentPool ? PermanentBoard : SharedBoard);
        var bytes = new Bytes().Text(module);
        if (b.Chase is not { } chase || t.Module(chase.ModuleId)?.Chases.FirstOrDefault(c => c.Id == chase.ChaseId) is not { } target) return bytes.Int(0).Text(b.Pool);
        var moves = Enumerable.Range(0, chase.Rolled).Select(i => Move(t, GuardCell(t, target, i), target.Dice)).ToList();
        return bytes.Int(1)
            .Name("ChaseId", chase.ChaseId).Name("ModuleID", chase.ModuleId).Name("CurrentCellId", GuardCell(t, target, chase.Rolled)).Number("RolledTime", chase.Rolled)
            .Enum("ChaseStatus", "EMonopolyChaseResultType", "EMCRT_SpawnChase").Name("TargetCellId", "None").Structs("ChaseDiceDatas", "MonopolyDiceData", moves, Write)
            .Text("None").Text(b.Pool);
    }

    static Bytes Write(Round r)
    {
        var bytes = new Bytes().Int(r.Index).Byte(r.Ten ? (byte)1 : (byte)0).Text(r.Chase).Text(r.Module).Text($"EMonopolyChaseResultType::EMCRT_{r.Status}").Int(r.ChaseIndex)
            .Append(Write(r.Prize)).Append(Write(r.Extra)).Append(Write(r.ChasePrize)).Byte(r.Super != r.NextSuper ? (byte)1 : (byte)0).Text(MapType(r.Super)).Text(MapType(r.NextSuper))
            .Byte(r.Guaranteed ? (byte)1 : (byte)0).Int(r.SinceS).Int(r.Rolls.Count).Int(0).Int(r.Chased).Append(Write(r.Roll)).Append(Write(r.ChaseRoll)).Int(r.Rolls.Count);
        foreach (var roll in r.Rolls) bytes.Append(Write(roll));
        return bytes.Text(NoSidePath).Text(r.Zone).Int(r.Total);
    }

    static Bytes Write(Dice d) => new Bytes().Enum("PlayerType", "EMonopolyGamePlayerType", "EMGPT_Character").Number("DiceNum", d.Number).Names("CellIds", d.Cells)
        .Name("ChaseCellId", d.Caught).Name("StartCellId", d.Start).Name("EndCellId", d.End).Number("MaxValue", 1).Number("Value", 0).Flag("bShowSidePath", false).Text("None");

    static Bytes Write(Award a) => new Bytes().Struct("AwardItem", "LotteryItem", Write(a.Item)).Struct("FixedItem", "LotteryItem", Write(a.Fixed))
        .Structs("DropList", "LotteryItem", a.Drops, Write).Structs("ExtraList", "LotteryItem", a.Extra, Write).Structs("DecomposeList", "LotteryItem", a.Melted, Write)
        .Flag("bIsExtra", false).Flag("bIsChase", false).Text("None");

    static Bytes Write(LotteryItem i) => new Bytes().Name("ItemID", i.Id).Name("GoodsID", "None").Flag("bIsNew", i.IsNew).Flag("bIsEnough", true)
        .Tag("ItemCount", new Bytes().Raw(BitConverter.GetBytes(i.Count)), "Int64Property", 0).Text("None");

    /// <summary>TArray of FMonopolyLotteryRecordData {DiceNum, ItemID, CellClass, ItemIds, PoolID, Time, ModuleID}; the time is shown as it comes.</summary>
    static Wrapper HistoryRows(IReadOnlyList<GachaPull> rows) => new(36, Join(rows, p => new Bytes().Int(p.Dice).Text(p.ItemId).Int(p.Cell)
        .Raw(Join(p.Items, i => new Bytes().Text(i))).Text(p.Pool).Raw(BitConverter.GetBytes(p.Ticks)).Text(p.Module)), "FMonopolyLotteryRecordData");

    // ---- tagged properties ----

    const string Package = "/Script/HTGame";
    internal static Bytes Name(this Bytes b, string name, string value) => b.Tag(name, new Bytes().Text(value), "NameProperty", 0);
    internal static Bytes Names(this Bytes b, string name, IReadOnlyList<string> values) =>
        b.Tag(name, new Bytes().Raw(Join(values, v => new Bytes().Text(v))), "ArrayProperty", 1, "NameProperty", 0);
    internal static Bytes Number(this Bytes b, string name, int value) => b.Tag(name, new Bytes().Int(value), "IntProperty", 0);
    /// <summary>A bool has no value: it is a bit of the flags.</summary>
    internal static Bytes Flag(this Bytes b, string name, bool value) => b.Text(name).Text("BoolProperty").Int(0).Int(0).Byte(value ? (byte)0x10 : (byte)0);
    internal static Bytes Enum(this Bytes b, string name, string type, string value) =>
        b.Tag(name, new Bytes().Text($"{type}::{value}"), "EnumProperty", 2, type, 1, Package, 0, "ByteProperty", 0);
    internal static Bytes Struct(this Bytes b, string name, string type, Bytes value) => b.Tag(name, value, "StructProperty", 1, type, 1, Package, 0);
    internal static Bytes Structs<T>(this Bytes b, string name, string type, IReadOnlyList<T> values, Func<T, Bytes> write) =>
        b.Tag(name, new Bytes().Raw(Join(values, write)), "ArrayProperty", 1, "StructProperty", 1, type, 1, Package, 0);

    // ---- parameters ----

    internal static IReadOnlyList<Wrapper> Values(RpcReader args) =>
        args.Bool() ? CombatSystem.ReadNamedWrappers(args.Raw, args.Raw.Position + args.Left) : [];
    internal static int Int(IReadOnlyList<Wrapper> values, int index) =>
        index < values.Count && values[index] is { Type: 6 or 31, Data.Length: 4 } v ? BitConverter.ToInt32(v.Data) : throw new InvalidDataException($"Parameter {index} is not a number.");
    internal static string Name(IReadOnlyList<Wrapper> values, int index)
    {
        if (index >= values.Count || values[index] is not { Type: 15, Data.Length: > 4 } v) throw new InvalidDataException($"Parameter {index} is not a name.");
        return System.Text.Encoding.UTF8.GetString(v.Data, 4, v.Data.Length - 5);
    }
}
