using System.Globalization;
using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>
/// Pukaland, the amusement park (F-315). The client plays the games and reports the result; the server opens the session, checks the
/// result, charges it, gives the tickets and keeps the album. Read in HTGame.exe (0x8B87740, 0x8B98E80, 0x8B9AC20, 0x8B9F530): no capture has a game.
/// </summary>
internal static class PukalandSystem
{
    public const int RequestFn = 735, ReplyFn = 378, OpenedFn = 701, ClaimFn = 868;
    // Client to server.
    public const int Start = 1, Submit = 2, Handler = 3, Move = 4, Abort = 5, Ride = 6, Found = 7, Punched = 8, Walls = 9;
    // Server to client.
    public const int Started = 1, Settled = 2, RideStarted = 3, MazeRecords = 5, TrialEnded = 6, Stamped = 7;
    public const int Success = 0, ParkClosed = 2, AlreadyPlaying = 4, InvalidGame = 5, InvalidConfig = 6, OutsideRange = 3, NotEnoughFons = 7;
    public const int Accepted = 1, Mismatch = 2, InvalidResult = 3, Expired = 4, Insufficient = 5;
    /// <summary>Operations of the four games with a handler in the server: maze, drop tower, haunted house and shooting range (F-323).</summary>
    public const int PropTaken = 2, MazeWalls = 3, TakeDanceWeapon = 4, LeaveDanceWeapon = 5, HouseChanged = 6, TakeWeapon = 7;
    const int MazeRecordsChanged = 4;
    /// <summary>Farthest place to which a game may take the player; the widest one reaches 40 000.</summary>
    const double FarthestMove = 100_000;
    /// <summary>Hidden things of the maze and how many there are for each account (DA_Pukaland_Maze, RecordCount). The cards are counted in the bag.</summary>
    static readonly Dictionary<string, int> MazeProps = new() { ["Cookie"] = 4 };
    const int RideInvalid = 1, RideDisabled = 2, RideInsufficient = 4;
    const int ReasonGame = 2098, ReasonTickets = 220, ReasonFound = 226, TypeAlbum = 26;
    const string Fons = "Fons", Ticket = "PukalandTicket", Card = "PukalandDiscountCard";
    /// <summary>The golden card leaves the price at a tenth for ever (its text in DT_ItemConfig, "永久1折").</summary>
    const double CardFactor = 0.1;
    const string TypePrefix = "EHTPukalandMiniGameType::", GradePrefix = "EHTPukalandResultGrade::", ValidationPrefix = "EHTPukalandSettlementValidation::";

    const string HouseEffect = "GE_HauntedHouse";
    /// <summary>What the player wears during a game. In the haunted house, no jumps, running nor attacks (HTPukalandHauntedHouseLogicActor.GameplayEffectClass).</summary>
    public static IReadOnlyList<string> EffectsOf(PukalandGame game) => game.Type == "HauntedHouse" ? [.. game.Effects, HouseEffect] : game.Effects;
    /// <summary>What a game left in the bag, on the way out of the haunted house.</summary>
    public static Outcome Leave(GameDataManager data, PlayerProfile player) => Clean(player, data.Pukaland.Games.Values.SelectMany(g => g.Items), "", []);

    static readonly string[] Types = ["None", "MineRollerCoaster", "GiantPendulum", "DropTower", "HauntedHouse", "GingerbreadStack", "BananaToss", "OctopusSpinCup", "Mole", "AirGun", "Maze", "DartToss", "MatchingGame"];
    static readonly string[] Grades = ["None", "S", "A", "B", "C"];
    static readonly string[] Validations = ["None", "Accepted", "SessionMismatch", "InvalidResult", "SessionExpired", "InsufficientFons"];

    /// <summary>Weapon and effect of the games that lend one (DA_Pukaland_AirGun, DA_PukalandSkyDanceTower).</summary>
    static readonly Dictionary<string, (string Weapon, string Effect)> Tools = new()
    {
        ["AirGun"] = ("/Game/Blueprints/Weapon/Player/Weapon_Female051_Puka_AirGun", "Buff_PukaAirGunSate"),
        ["DropTower"] = ("/Game/Blueprints/GameFeatures/Pukaland/SkyDance/BP_PukalandDanceWeapon", "Buff_PukaSkyDanceState"),
    };
    public static (string Weapon, string Effect)? ToolOf(PukalandGame game) => Tools.TryGetValue(game.Type, out var tool) ? tool : null;

    /// <summary>Each game asks for its weapon with its own code.</summary>
    public static int ToolCode(PukalandGame game) => game.Type switch { "AirGun" => TakeWeapon, "DropTower" => TakeDanceWeapon, _ => -1 };

    public static bool IsTool(string effect) => Tools.Values.Any(t => t.Effect.Equals(effect, StringComparison.OrdinalIgnoreCase));

    /// <summary>A game from its start to the next one. It lasts as long as the connection.</summary>
    internal sealed record Game(PukalandGame Info, byte[] Token, DateTimeOffset Since, IReadOnlySet<string> DoneBefore)
    {
        public bool Over { get; init; }
        public bool Armed { get; init; }
        public IReadOnlyDictionary<string, long> Found { get; init; } = new Dictionary<string, long>();
        /// <summary>Tasks that the result on the screen already names.</summary>
        public int Told { get; init; }
    }

    /// <summary>FHTPukalandMiniGameResult.</summary>
    internal sealed record Result(byte[] Token, string Game, string Type, string Validation, string Grade, int Score, int Tickets,
        bool Completed, bool Started, bool Trial, bool Challenge, bool Perfect, bool Depleted, bool First, IReadOnlyList<string> Tasks);

    public static PlayerPukaland Of(PlayerProfile player) => EventSystem.Of(player).Pukaland ?? PlayerPukaland.Empty;
    static PlayerProfile With(PlayerProfile player, PlayerPukaland park) => player with { Events = EventSystem.Of(player) with { Pukaland = park } };
    static long Amount(PlayerProfile player, string item) => (player.Items ?? []).Where(i => i.ItemId.Equals(item, StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
    static int Balance(PlayerProfile player) => (int)Math.Min(int.MaxValue, Amount(player, Ticket));
    public static long Price(PlayerProfile player, long full) => full > 0 && Amount(player, Card) > 0 ? (long)Math.Round(full * CardFactor, MidpointRounding.AwayFromZero) : Math.Max(0, full);
    static long Today(DateTimeOffset now) => ShopSystem.PeriodStart("Daily", now);

    // --- album

    static int Done(PlayerProfile player, PukalandTask task) => Math.Min(task.Amount, task.Punches.Select(p => Of(player).Punches.GetValueOrDefault(p)).DefaultIfEmpty().Max());
    static IEnumerable<string> Finished(GameDataManager data, PlayerProfile player) => data.Pukaland.Tasks.Values.Where(t => Done(player, t) >= t.Amount).Select(t => t.Id);

    public static IEnumerable<(string Id, long Done, long Amount, int State, int Type, int Refresh)> Rows(GameDataManager data, PlayerProfile player) =>
        data.Pukaland.Tasks.Values.Select(t => (t.Id, (long)Done(player, t), (long)t.Amount, EventSystem.IsSubmitted(player, t.Id) ? 3 : Done(player, t) >= t.Amount ? 2 : 1, TypeAlbum, 0));

    static PlayerProfile Stamp(PlayerProfile player, string punch, int progress)
    {
        var park = Of(player);
        return progress <= park.Punches.GetValueOrDefault(punch) ? player : With(player, park with { Punches = new Dictionary<string, int>(park.Punches) { [punch] = progress } });
    }

    /// <summary>Stamps that depend on the grade. A lower grade number is better.</summary>
    static PlayerProfile StampResult(GameDataManager data, PlayerProfile player, PukalandGame game, Result result, int grade)
    {
        foreach (var punch in data.Pukaland.Punches.Values.Where(p => !p.Ride && p.Grade is not null && p.Source.Equals(game.Id, StringComparison.OrdinalIgnoreCase)))
        {
            int asked = Array.IndexOf(Grades, punch.Grade);
            if (grade > 0 && (punch.AtLeast ? grade <= asked : grade == asked) && (!punch.Completed || result.Completed) && (!punch.First || result.First) && (!punch.Challenge || result.Challenge))
                player = Stamp(player, punch.Id, 1);
        }
        return player;
    }

    // --- requests

    public static (Outcome Outcome, Game? Playing)? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, Game? playing,
        (double X, double Y, double Z)? at, DateTimeOffset now, Random random)
    {
        if (channel != 4) return null;
        if (function == OpenedFn)
        {
            if (Of(player).Opened) return (new Outcome(player, "park page open", []), playing);
            var after = With(player, Of(player) with { Opened = true });
            return (new Outcome(after, "park page opened", [EventSystem.Property(OpenedProperty(after))]), playing);
        }
        if (function == ClaimFn) return (Claim(data, player, args.Enum(2), args.Name(), args.Bool(), random), playing);
        if (function != RequestFn) return null;
        var (type, values) = args.HottaMessage();
        switch (type)
        {
            case Start: return Begin(data, player, Word(values, 0), playing, at, now);
            case Submit: return End(data, player, Read(Struct(values, 1)), Raw(values, 0), playing, now, random);
            case Handler: return Operate(data, player, values, playing);
            case Move: return (Take(player, values, at), playing);
            case Abort:
                if (playing is not { Over: false } || !playing.Token.AsSpan().SequenceEqual(Raw(values, 0))) return (Outcome.Refuse("park: no game to leave"), playing);
                return (Clean(player, playing, $"{playing.Info.Id}: left", []), playing with { Over = true, Armed = false });
            case Ride: return (Board(data, player, Word(values, 0), Raw(values, 1)), playing);
            case Found: return Pick(data, player, values, playing);
            case Punched: return Punch(data, player, Report(Struct(values, 0)), playing);
            case Walls: return (Build(data, player, Word(values, 0), Texts(values, 1), Texts(values, 2)), playing);
            default: return (Outcome.Refuse($"park message {type}"), playing);
        }
    }

    static (Outcome, Game?) Begin(GameDataManager data, PlayerProfile player, string id, Game? playing, (double X, double Y, double Z)? at, DateTimeOffset now)
    {
        // A refusal is an answer too: without it the screen waits for ever.
        int type = Math.Max(0, Array.IndexOf(Types, data.Pukaland.Games.GetValueOrDefault(id)?.Type));
        (Outcome, Game?) No(int why, string text) => (new Outcome(player, $"{id}: {text}", [StartReply(player, id, type, why, new byte[16])]), playing);
        if (!data.Pukaland.Games.TryGetValue(id, out var game)) return No(InvalidGame, "unknown park game");
        if (!game.Enabled) return No(InvalidConfig, "closed park game");
        if (game.Type == "HauntedHouse" && !CloneSystem.InHouse(player)) return No(OutsideRange, "it is played inside");
        if (playing is { Over: false } && now - playing.Since < TimeSpan.FromSeconds(playing.Info.Longest)) return No(AlreadyPlaying, $"{playing.Info.Id} has not ended");
        var door = game.Entrance;
        if (at is { } place && door != default && Math.Sqrt(Math.Pow(place.X - door.X, 2) + Math.Pow(place.Y - door.Y, 2) + Math.Pow(place.Z - door.Z, 2)) > game.Range) return No(OutsideRange, "too far");
        long price = game.Trial ? 0 : Price(player, game.Price);
        if (Amount(player, Fons) < price) return No(NotEnoughFons, $"{price} fons needed");
        var next = new Game(game, Guid.NewGuid().ToByteArray(), now, Finished(data, player).ToHashSet(StringComparer.OrdinalIgnoreCase));
        // What a game cut short left behind goes away first.
        var clean = Clean(player, data.Pukaland.Games.Values.SelectMany(g => g.Items), $"{game.Id}: started", [.. game.Type == "Maze" ? [Hideouts(player, game.Id)] : Array.Empty<StateRpc>(), StartReply(player, game.Id, type, Success, next.Token)]);
        return (clean, next);
    }

    /// <summary>
    /// "Take me there" (0x8B88380): the game leaves the screen black until the player has arrived, and gives up after some seconds (E-91).
    /// The order is that of any other transfer, in the same map and with the camera of the place.
    /// </summary>
    static Outcome Take(PlayerProfile player, IReadOnlyList<Wrapper> values, (double X, double Y, double Z)? at)
    {
        if (values.FirstOrDefault(v => v.Type == RacingSystem.PlaceType) is not { } place) return Outcome.Refuse("park: a transfer without a place");
        var p = RacingSystem.Numbers(place);
        if (at is { } from && Math.Sqrt(Math.Pow(p[4] - from.X, 2) + Math.Pow(p[5] - from.Y, 2) + Math.Pow(p[6] - from.Z, 2)) > FarthestMove) return Outcome.Refuse("park: a transfer too far away");
        int loading = values.Count > 1 ? (int)values[1].Number : 0;
        string rotator = WorldTables.Rotator(p[0], p[1], p[2], p[3]);
        double[] camera = [.. rotator.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture))];
        string where = FormattableString.Invariant($"{p[4]:F6},{p[5]:F6},{p[6]:F6}|{rotator}|1.000000,1.000000,1.000000");
        return new Outcome(player, "park: to the place of the game", [new TransferOrder("None", loading, new TransferPoint(QuestSystem.MapOf(player), where, (camera[0], camera[1], camera[2])))]);
    }

    static (Outcome, Game?) Operate(GameDataManager data, PlayerProfile player, IReadOnlyList<Wrapper> values, Game? playing)
    {
        int step = values.Count > 0 ? (int)values[0].Number : 0;
        if (playing is not { Over: false }) return (Outcome.Refuse($"park operation {step} without a game"), playing);
        if (step == ToolCode(playing.Info)) return (new Outcome(player, $"{playing.Info.Id}: weapon", []), playing with { Armed = true });
        if (playing.Info.Type == "DropTower" && step == LeaveDanceWeapon) return (new Outcome(player, $"{playing.Info.Id}: weapon left", []), playing with { Armed = false });
        if (playing.Info.Type == "Maze" && Word(values, 1).Equals(playing.Info.Id, StringComparison.OrdinalIgnoreCase))
        {
            if (step == MazeWalls) return (Build(data, player, playing.Info.Id, Texts(values, 3), Texts(values, 2)), playing); // first those that go (0x8BA9900)
            if (step == PropTaken && MazeProps.ContainsKey(Word(values, 2)))
            {
                string prop = Word(values, 2);
                int taken = values.Count > 3 ? (int)values[3].Number : 0;
                if (taken <= 0) return (Outcome.Refuse($"{playing.Info.Id}: {taken} of {prop}"), playing);
                var left = Hidden(player);
                left[prop] = Math.Max(0, left[prop] - taken);
                var after = With(player, Of(player) with { MazeProps = left });
                return (new Outcome(after, $"{playing.Info.Id}: {prop}, {left[prop]} left", [Hideouts(after, playing.Info.Id)]), playing);
            }
        }
        return (new Outcome(player, $"{playing.Info.Id}: operation {step}", []), playing);
    }

    /// <remarks>
    /// The scenery of the game (DataLayerAssets) is not touched here nor at the start: the client puts it (0x8B86A30) and takes it away when the
    /// screen of the result closes, after giving the controls back (0x8B7ECE0). Taken away earlier, the cart vanished with the player on it (E-92).
    /// </remarks>
    static (Outcome, Game?) End(GameDataManager data, PlayerProfile player, Result result, byte[] token, Game? playing, DateTimeOffset now, Random random)
    {
        (Outcome, Game?) No(int why)
        {
            var reply = Settlement(player, result with { Tickets = 0, Validation = Validations[why], First = false }, why);
            string text = $"{result.Game}: result refused ({Validations[why]})";
            return why == Mismatch || playing is null ? (new Outcome(player, text, [reply]), playing)
                : (Clean(player, playing, text, [reply]), playing with { Over = true, Armed = false });
        }
        if (playing is not { Over: false } || !playing.Token.AsSpan().SequenceEqual(token) || !token.AsSpan().SequenceEqual(result.Token)
            || !playing.Info.Id.Equals(result.Game, StringComparison.OrdinalIgnoreCase) || playing.Info.Type != result.Type) return No(Mismatch);
        var game = playing.Info;
        double seconds = (now - playing.Since).TotalSeconds;
        int grade = Array.IndexOf(Grades, result.Grade);
        if (seconds > game.Longest) return No(Expired);
        if (grade < 0 || result.Score < 0 || result.Score > Math.Min(game.MostScore, game.ScoreRate * seconds)
            || !result.Completed && (result.Perfect || result.Challenge) || result.Completed && seconds < game.MinSettlement || result.Challenge && seconds < game.MinClear) return No(InvalidResult);
        if (result.Depleted)
        {
            if (!game.Depletes) return No(InvalidResult);
            grade = Array.IndexOf(Grades, "C");
            result = result with { Completed = true, Grade = "C", Score = 0 };
        }
        var over = playing with { Over = true, Armed = false };
        if (game.Trial)
        {
            var quest = result.Completed ? QuestSystem.Report(data, player, "PUKALAND_MINIGAME", 1, random, what: [game.Id]) : null;
            StateRpc ended = Message(TrialEnded, Wrapper.Guid(token), Wrapper.Name(game.Id), Wrapper.Enum(Array.IndexOf(Types, game.Type)), Wrapper.Bool(result.Completed));
            return (Clean(quest?.Player ?? player, playing, $"{game.Id}: trial {(result.Completed ? "completed" : "not completed")}{(quest is null ? "" : "; " + quest.Description)}",
                [ended, .. quest?.Messages ?? []]), over);
        }

        long price = Price(player, game.Price);
        if (price > 0 && Amount(player, Fons) < price) return No(Insufficient);
        var paid = price > 0 ? RewardSystem.Spend(player, [new(Fons, price)]) : player;
        if (paid is null) return No(Insufficient);
        var park = Of(paid);
        var record = park.Records.FirstOrDefault(r => r.Game == game.Id) ?? new PukalandRecord(game.Id);
        if (record.Day != Today(now)) record = record with { Day = Today(now), Tickets = 0 };
        bool first = result.Completed && result.Challenge && !record.Cleared;
        int tickets = Math.Clamp((grade > 0 ? game.Rewards[grade - 1] : 0) + (first ? game.FirstClear : 0), 0, Math.Max(0, Math.Min(game.MostTickets, game.DailyTickets - record.Tickets)));
        record = record with
        {
            Tickets = record.Tickets + tickets, Cleared = record.Cleared || first, Best = Math.Max(record.Best, result.Score),
            Grade = grade > 0 && (record.Grade == 0 || grade < record.Grade) ? grade : record.Grade,
        };
        var after = With(paid, park with { Records = [.. park.Records.Where(r => r.Game != game.Id), record] });
        result = result with { First = first, Tickets = tickets, Trial = false, Validation = Validations[Accepted] };
        after = StampResult(data, after, game, result, grade);
        var rich = tickets > 0 ? RewardSystem.Apply(data, after, [new(Ticket, tickets)]) : after;
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, paid, ReasonGame);
        ProgressionSystem.AddStacks(messages, after, rich, ReasonTickets);
        var tasks = New(data, rich, playing);
        messages.Add(Settlement(rich, result with { Tasks = tasks }, Accepted));
        messages.Add(EventSystem.Property(RecordsProperty(rich)));
        string note = "";
        if (result.Completed && QuestSystem.Report(data, rich, "PUKALAND_MINIGAME", 1, random, what: [game.Id]) is { Player: { } told } mission)
        {
            rich = told;
            messages.AddRange(mission.Messages);
            note = "; " + mission.Description;
        }
        return (Clean(rich, playing, $"{game.Id}: grade {result.Grade}, score {result.Score}, {price} fons, {tickets} tickets{note}", messages), over with { Told = tasks.Count });
    }

    static List<string> New(GameDataManager data, PlayerProfile player, Game playing) => [.. Finished(data, player).Where(t => !playing.DoneBefore.Contains(t))];

    /// <summary>Items that belong to a game leave the bag with it.</summary>
    static Outcome Clean(PlayerProfile player, Game playing, string what, IReadOnlyList<Outgoing> messages) => Clean(player, playing.Info.Items, what, messages);
    static Outcome Clean(PlayerProfile player, IEnumerable<KeyValuePair<string, (long Most, bool Clear)>> items, string what, IReadOnlyList<Outgoing> messages)
    {
        var gone = items.DistinctBy(i => i.Key).Where(i => i.Value.Clear).Select(i => new RewardSystem.Reward(i.Key, Amount(player, i.Key))).Where(r => r.Amount > 0).ToList();
        if (gone.Count == 0 || RewardSystem.Spend(player, gone) is not { } after) return new Outcome(player, what, messages);
        var all = messages.ToList();
        ProgressionSystem.AddStacks(all, player, after, ReasonFound);
        return new Outcome(after, what, all);
    }

    /// <summary>An item of the game that is being played: battery and spray of the haunted house, magic clock of the maze.
    /// Its effect belongs to the client, which waits for this notice of the bag (OnInventoryUseItem, 0x8B8DDC0; E-88).</summary>
    public static Outcome? Use(PlayerProfile player, PlayerItem item, long amount, IReadOnlyList<Wrapper> parameters, Game? playing)
    {
        if (playing is not { Over: false } || !playing.Info.Items.TryGetValue(item.ItemId, out var rule) || !rule.Clear) return null;
        if (amount < 1 || RewardSystem.Spend(player, [new(item.ItemId, amount)]) is not { } after) return Outcome.Refuse($"{playing.Info.Id}: {item.ItemId} x{amount} of {item.Amount}");
        var messages = new List<Outgoing> { new PlayerComponentRpc(PlayerComponent.Inventory, QuickBarSystem.UsedFn,
            w => w.Name(item.ItemId).Int64(amount).Wrappers([.. parameters]).Bool(false).Int32(QuickBarSystem.UseReason)) };
        ProgressionSystem.AddStacks(messages, player, after, QuickBarSystem.UseReason);
        return new Outcome(after, $"{playing.Info.Id}: {item.ItemId} x{amount} used", messages);
    }

    static (Outcome, Game?) Pick(GameDataManager data, PlayerProfile player, IReadOnlyList<Wrapper> values, Game? playing)
    {
        string item = Word(values, 1);
        long count = values.Count > 2 ? values[2].Number : 0;
        if (playing is not { Over: false } || !playing.Token.AsSpan().SequenceEqual(Raw(values, 0)) || !playing.Info.Items.TryGetValue(item, out var rule)) return (Outcome.Refuse($"park item {item} outside its game"), playing);
        long had = playing.Found.GetValueOrDefault(item);
        count = Math.Min(count, rule.Most - had);
        if (count <= 0) return (Outcome.Refuse($"{playing.Info.Id}: no more {item}"), playing);
        var after = RewardSystem.Apply(data, player, [new(item, count)]);
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, ReasonFound);
        return (new Outcome(after, $"{playing.Info.Id}: {item} x{count}", messages), playing with { Found = new Dictionary<string, long>(playing.Found, StringComparer.OrdinalIgnoreCase) { [item] = had + count } });
    }

    static Outcome Board(GameDataManager data, PlayerProfile player, string id, byte[] request)
    {
        StateRpc Reply(int why) => Message(RideStarted, Wrapper.Name(id), Wrapper.Guid(request), Wrapper.Enum(why));
        if (!data.Pukaland.Rides.TryGetValue(id, out var ride)) return new Outcome(player, $"unknown ride {id}", [Reply(RideInvalid)]);
        if (!ride.Enabled) return new Outcome(player, $"closed ride {id}", [Reply(RideDisabled)]);
        long price = Price(player, ride.Price);
        if ((price > 0 ? RewardSystem.Spend(player, [new(Fons, price)]) : player) is not { } paid) return new Outcome(player, $"{id}: {price} fons needed", [Reply(RideInsufficient)]);
        var after = ride.Prize.Count > 0 ? RewardSystem.Apply(data, paid, [.. ride.Prize.Select(p => new RewardSystem.Reward(p.Item, p.Amount))]) : paid;
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, paid, ReasonGame);
        ProgressionSystem.AddStacks(messages, paid, after, ReasonTickets);
        messages.Add(Reply(Success));
        return new Outcome(after, $"ride {id} for {price} fons", messages);
    }

    static (Outcome, Game?) Punch(GameDataManager data, PlayerProfile player, (string Id, bool Add, int Value, bool Ride, string Source, byte[] Token) report, Game? playing)
    {
        if (!data.Pukaland.Punches.TryGetValue(report.Id, out var punch) || punch.Ride != report.Ride || !punch.Source.Equals(report.Source, StringComparison.OrdinalIgnoreCase))
            return (Outcome.Refuse($"unknown park stamp {report.Id} of {report.Source}"), playing);
        // The last ones arrive when the result is already on the screen.
        bool mine = playing is not null && playing.Token.AsSpan().SequenceEqual(report.Token) && playing.Info.Id.Equals(report.Source, StringComparison.OrdinalIgnoreCase);
        if (!punch.Ride && !mine) return (Outcome.Refuse($"park stamp {report.Id} without its game"), playing);
        int goal = data.Pukaland.Tasks.Values.Where(t => t.Punches.Contains(punch.Id, StringComparer.OrdinalIgnoreCase)).Select(t => t.Amount).DefaultIfEmpty(1).Max();
        int had = Of(player).Punches.GetValueOrDefault(punch.Id);
        var after = Stamp(player, punch.Id, report.Add ? (int)Math.Min(goal, had + (long)Math.Max(0, report.Value)) : goal);
        if (ReferenceEquals(after, player)) return (new Outcome(player, $"park stamp {punch.Id}: already there", []), playing);
        var messages = new List<Outgoing>();
        if (mine && playing!.Over && New(data, after, playing) is var tasks && tasks.Count != playing.Told)
        {
            messages.Add(Message(Stamped, Wrapper.Guid(playing.Token), Wrapper.Name(playing.Info.Id), Wrapper.Names(tasks)));
            playing = playing with { Told = tasks.Count };
        }
        return (new Outcome(after, $"park stamp {punch.Id}: {Of(after).Punches[punch.Id]}/{goal}", messages), playing);
    }

    static Outcome Claim(GameDataManager data, PlayerProfile player, int kind, string game, bool grades, Random random)
    {
        var page = data.Pukaland.Pages.FirstOrDefault(p => p.Kind == kind && p.Game.Equals(game, StringComparison.OrdinalIgnoreCase));
        var ready = ((page.Game is null ? null : grades && kind != 3 ? page.Grades : page.Others) ?? []).Select(id => data.Pukaland.Tasks.GetValueOrDefault(id)).OfType<PukalandTask>()
            .Where(t => Done(player, t) >= t.Amount && !EventSystem.IsSubmitted(player, t.Id)).ToList();
        return ready.Count == 0 ? Outcome.Refuse($"park album {kind}/{game}: nothing to claim")
            : EventSystem.Pay(data, player, player with { Events = EventSystem.Of(player) with { Submitted = [.. EventSystem.Of(player).Submitted ?? [], .. ready.Select(t => t.Id)] } },
                [.. ready.Select(t => t.Drop)], $"park album {game}: {ready.Count} tasks", random, _ => []);
    }

    /// <summary>The hedges of the maze are layers of the map: those that appear and those that go.</summary>
    static Outcome Build(GameDataManager data, PlayerProfile player, string id, IReadOnlyList<string> up, IReadOnlyList<string> down)
    {
        if (!data.Pukaland.Games.TryGetValue(id, out var game) || game.Type != "Maze") return Outcome.Refuse($"park walls of {id}");
        var known = data.World.LayerNames;
        List<StateRpc> Each(IReadOnlyList<string> names, int action) => [.. names.Where(n => n.StartsWith("W_Pukaland_Maze_", StringComparison.OrdinalIgnoreCase) && known.ContainsKey(n)).Select(n => QuestSystem.Layer(known[n], action))];
        List<StateRpc> on = Each(up, QuestSystem.LayerActive), off = Each(down, QuestSystem.LayerInactive);
        return new Outcome(player, $"{game.Id}: {on.Count} walls up, {off.Count} down", [.. on, .. off]);
    }

    // --- messages

    static StateRpc Message(int type, params Wrapper[] values) => OpActivitySystem.HottaMessage(ReplyFn, type, values);
    /// <summary>The kind of game goes before the answer: the client (0x8B891C0) compares it with its table and starts nothing if it differs (E-86).</summary>
    static StateRpc StartReply(PlayerProfile player, string id, int type, int why, byte[] token) =>
        Message(Started, Wrapper.Name(id), Wrapper.Enum(type), Wrapper.Enum(why), Wrapper.Guid(token), Records(player), Wrapper.Int32(Balance(player)), Wrapper.Bool(why == Success));
    static StateRpc Settlement(PlayerProfile player, Result result, int validation) => Message(Settled, Wrapper.Guid(result.Token), Wrapper.Name(result.Game),
        Wrapper.Enum(Math.Max(0, Array.IndexOf(Types, result.Type))), Wrapper.Enum(validation), Write(result), Records(player), Wrapper.Int32(Balance(player)));

    /// <summary>What is still hidden in the maze for this account.</summary>
    static Dictionary<string, int> Hidden(PlayerProfile player) => MazeProps.ToDictionary(p => p.Key, p => Of(player).MazeProps?.GetValueOrDefault(p.Key, p.Value) ?? p.Value);

    /// <summary>FHTPukalandMazeRecord: game, begun and how many of each thing remain. The maze hides them by this message (0x8BC8060).</summary>
    static StateRpc Hideouts(PlayerProfile player, string id)
    {
        var left = Hidden(player);
        var bytes = new Bytes().Int(1).Text(id).Byte(1).Int(0).Int(left.Count); // a map writes first the keys to remove
        foreach (var (prop, count) in left) bytes.Text(prop).Int(count);
        return Message(MazeRecords, Wrapper.Name(id), Wrapper.Int32(MazeRecordsChanged), new Wrapper(36, bytes.ToArray(), "FHTPukalandMazeRecord"));
    }

    static Wrapper Records(PlayerProfile player)
    {
        var bytes = new Bytes().Int(Of(player).Records.Count);
        foreach (var r in Of(player).Records) bytes.Text(r.Game).Int(r.Tickets).Byte((byte)(r.Cleared ? 1 : 0)).Int(r.Best).Text(GradePrefix + Grades[r.Grade]);
        return new Wrapper(36, bytes.ToArray(), "FHTPukalandPunchRecord");
    }

    internal static Wrapper Write(Result r)
    {
        var bytes = new Bytes().Raw(r.Token).Text(r.Game).Text(TypePrefix + r.Type).Text(ValidationPrefix + r.Validation).Text(GradePrefix + r.Grade).Int(r.Score).Int(r.Tickets);
        foreach (bool flag in new[] { r.Completed, r.Started, r.Trial, r.Challenge, r.Perfect, r.Depleted, r.First }) bytes.Byte((byte)(flag ? 1 : 0));
        bytes.Int(r.Tasks.Count);
        foreach (string task in r.Tasks) bytes.Text(task);
        return new Wrapper(38, bytes.ToArray(), "FHTPukalandMiniGameResult");
    }

    internal static Wrapper WriteReport(string id, bool add, int value, bool ride, string source, string type, byte[] token) => new(38, new Bytes().Text(id)
        .Text("EHTPukalandPunchReportType::" + (add ? "AddProgress" : "Complete")).Int(value).Text("EHTPukalandPunchSourceType::" + (ride ? "AtmosphereGame" : "MiniGame"))
        .Text(source).Text(TypePrefix + type).Raw(token).ToArray(), "FHTPukalandPunchReport");

    internal static Result Read(byte[] raw)
    {
        var b = new Cursor(raw);
        return new Result(b.Raw(16), b.Text(), Short(b.Text()), Short(b.Text()), Short(b.Text()), b.Int(), b.Int(), b.Flag(), b.Flag(), b.Flag(), b.Flag(), b.Flag(), b.Flag(), b.Flag(), b.Texts());
    }

    static (string Id, bool Add, int Value, bool Ride, string Source, byte[] Token) Report(byte[] raw)
    {
        var b = new Cursor(raw);
        string id = b.Text();
        bool add = Short(b.Text()) == "AddProgress";
        int value = b.Int();
        bool ride = Short(b.Text()) == "AtmosphereGame";
        string source = b.Text();
        b.Text();
        return (id, add, value, ride, source, b.Raw(16));
    }

    static string Short(string name) => name.Split("::")[^1];
    static string Word(IReadOnlyList<Wrapper> values, int index) => index < values.Count && values[index].Type == 15 ? values[index].Word : "";
    static byte[] Raw(IReadOnlyList<Wrapper> values, int index) => index < values.Count && values[index] is { Type: 29, Data.Length: 16 } v ? v.Data : throw new InvalidDataException($"Parameter {index} is not an identifier.");
    static byte[] Struct(IReadOnlyList<Wrapper> values, int index) => index < values.Count && values[index].Type == 38 ? values[index].Data : throw new InvalidDataException($"Parameter {index} is not a structure.");
    static List<string> Texts(IReadOnlyList<Wrapper> values, int index) => index < values.Count && values[index].Type == 36 ? new Cursor(values[index].Data).Texts() : [];

    /// <summary>Properties of a structure one after another; names and enumerated values travel as text.</summary>
    sealed class Cursor(byte[] raw)
    {
        int _at;
        public byte[] Raw(int count)
        {
            if (count < 0 || _at + count > raw.Length) throw new InvalidDataException("The structure is cut.");
            _at += count;
            return raw[(_at - count).._at];
        }
        public int Int() => BitConverter.ToInt32(Raw(4));
        public bool Flag() => Raw(1)[0] != 0;
        public string Text() => Int() is var n && n is 0 ? "" : n is > 0 and <= 256 ? Encoding.UTF8.GetString(Raw(n)).TrimEnd('\0') : throw new InvalidDataException($"Text of {n}.");
        public List<string> Texts() => Int() is var n && n is >= 0 and <= 256 ? [.. Enumerable.Range(0, n).Select(_ => Text())] : throw new InvalidDataException($"List of {n}.");
    }

    // --- login

    static (string, Action<BitWriter>) OpenedProperty(PlayerProfile player) => ("bConfigActPukalandHasRead", w => w.WriteBit(Of(player).Opened));
    static (string, Action<BitWriter>) RecordsProperty(PlayerProfile player) => ("PukalandPunchRecords", w =>
    {
        w.WriteUInt16((ushort)Of(player).Records.Count);
        foreach (var r in Of(player).Records)
        {
            RpcWriter.RawName(w, r.Game);
            w.WriteInt32(r.Tickets);
            w.WriteBit(r.Cleared);
            w.WriteInt32(r.Best);
            w.WriteBits((ulong)r.Grade, 3);
        }
    });

    /// <summary>Tickets of another day do not count for the limit of today.</summary>
    public static IEnumerable<(string Name, Action<BitWriter> Value)> Properties(PlayerProfile player, DateTimeOffset now)
    {
        if (Of(player).Opened) yield return OpenedProperty(player);
        if (Of(player).Records.Count > 0)
            yield return RecordsProperty(With(player, Of(player) with { Records = [.. Of(player).Records.Select(r => r.Day == Today(now) ? r : r with { Tickets = 0 })] }));
    }
}
