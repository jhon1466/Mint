using System.Text;
using System.Text.Json;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.Gate;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Houses and furniture (F-247): buying, decoration plans, placing, shelves, collection and the special pieces.
/// Rules, prices and reasons were read in the game itself, which keeps the code of the server. No capture shows a house.
/// </summary>
internal static class HomeSystem
{
    public const int BuyFn = 504, BoughtFn = 183, CollectFn = 523, CollectedFn = 182, ShowFn = 819, HideFn = 781, RoomFn = 795, RoomReplyFn = 416;
    // ERoomMsgCToS
    internal const int QueryShelf = 0, PutFigure = 1, PlaceItem = 2, StoreItem = 3, BuyPlan = 4, UsePlan = 5, ChangeView = 6, ScreenClosed = 7, ActivateSpecial = 8, UpgradeSpecial = 9,
        TakeReward = 10, Photo = 13, RoomMark = 14, FurnitureMark = 15, EnterRoom = 18, LeaveRoom = 19, Interact = 20, Invite = 21, SendAway = 22,
        UseMotion = 23, BirthdayGift = 33, PickUpGift = 36, NpcGift = 39, CookReward = 40, CharacterCookReward = 41, HideNpc = 42, DockShip = 51, RemoveShip = 55,
        SetSpecial = 30, PreviewFurniture = 31, StoreSpecials = 32, PlaceSpecials = 35, PutFigures = 50;
    // ERoomMsgSToC
    internal const int MotionReply = 24, BenefitReply = 13, OilReply = 23, CottonReply = 26;
    const int HouseReason = 0x7E0, PlaceReason = 0x7F1, StoreReason = 0x3B, FigureReason = 0x837, FigureBackReason = 0xE4, PlanReason = 0x7ED, GiftReason = 0x99,
        ActivateReason = 0x7F6, CollectReason = 0x3C, RewardReason = 0x49;
    const int SpecialType = 26;
    internal const int MaxPlaced = 5000;
    const string Owl = "Owl", Telephone = "Telephone", Bed = "DreamWeaver", Flower = "BangBangFlower", Robot = "RepairRobot", Mailbox = "Mailbox", None = "None";

    static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    public static PlayerHome Of(PlayerProfile player) => EventSystem.Of(player).Home ?? PlayerHome.Empty;
    internal static PlayerProfile With(PlayerProfile player, PlayerHome home) => player with { Events = EventSystem.Of(player) with { Home = home } };
    public static bool Owns(PlayerProfile player, string house) => Of(player).Houses.Contains(house, StringComparer.OrdinalIgnoreCase);

    // ---- state ----------------------------------------------------------------------------------------------------

    /// <summary>The plan a house comes with. The table gives L_2 one that belongs to another house: it has none of its own.</summary>
    static string? FirstPlan(GameDataManager data, HouseInfo house) =>
        data.Homes.Plans.TryGetValue(house.Plan, out var plan) && Same(plan.Room, house.Id) ? plan.Id : null;
    static string? Plan(GameDataManager data, PlayerProfile player, HouseInfo house) => Of(player).Rooms.GetValueOrDefault(house.Id) ?? FirstPlan(data, house);
    static bool HasPlan(GameDataManager data, PlayerProfile player, RoomPlan plan) => Of(player).Plans.Contains(plan.Id, StringComparer.OrdinalIgnoreCase);

    static int Comfort(GameDataManager data, PlayerProfile player, string room) =>
        Of(player).Placed.Where(p => Same(p.Room, room)).Sum(p => data.Homes.Attributes.GetValueOrDefault(p.Item).Comfort);
    public static int Collection(GameDataManager data, PlayerProfile player) =>
        Math.Min(HomeTables.MaxCollect, Of(player).Collected.Sum(id => data.Homes.Attributes.GetValueOrDefault(id).Collect));

    internal static SpecialPiece Piece(PlayerProfile player, string id) => Of(player).Special.FirstOrDefault(s => Same(s.Id, id)) ?? new SpecialPiece(id);
    static PlayerProfile With(PlayerProfile player, SpecialPiece piece) =>
        With(player, Of(player) with { Special = [.. Of(player).Special.Where(s => !Same(s.Id, piece.Id)), piece] });
    static SpecialLevel? LevelOf(SpecialFurniture info, int level) => info.Levels.FirstOrDefault(l => l.Level == level);
    /// <summary>The data of an active special piece, or null.</summary>
    static SpecialLevel? Active(GameDataManager data, PlayerProfile player, string type) =>
        data.Homes.Of(type) is { } info && Piece(player, info.Id) is { Level: > 0 } piece ? LevelOf(info, piece.Level) : null;

    /// <summary>What must have happened outside of the house, looked at every time.</summary>
    static bool Met(PlayerProfile player, SpecialFurniture info) => Piece(player, info.Id).Met || info.Activate switch
    {
        "Quest" => info.Conditions.All(c => QuestSystem.IsDone(player, c.ItemId)),
        "AddItem" => info.Conditions.All(c => (player.Characters ?? []).Any(x => Same(x.CharacterId, c.ItemId)) || (player.Items ?? []).Any(i => Same(i.ItemId, c.ItemId) && i.Amount >= c.Amount)),
        "Interact" when info.Type == Flower => Of(player).Comfort >= (info.Conditions.FirstOrDefault()?.Amount ?? 0),
        _ => false,
    };
    static long Progress(PlayerProfile player, SpecialFurniture info) => info.Type == Flower ? Of(player).Comfort : Piece(player, info.Id).Progress;

    /// <summary>Start of the period of its rewards.</summary>
    static SpecialPiece Renew(SpecialPiece piece, SpecialLevel level, DateTimeOffset now) =>
        ShopSystem.PeriodStart(level.Weekly ? "Weekly" : "Daily", now) is var start && piece.Reset < start ? piece with { Reset = start, Used = 0 } : piece;

    /// <summary>What a piece that stores something has by now.</summary>
    static SpecialPiece Fill(SpecialPiece piece, SpecialLevel level, DateTimeOffset now)
    {
        long time = now.ToUnixTimeSeconds();
        if (level.UnitTime <= 0 || level.MaxValue <= 0) return piece;
        if (piece.Stock >= level.MaxValue || piece.Since == 0) return piece with { Since = time };
        long units = Math.Max(0, time - piece.Since) / level.UnitTime;
        int stock = (int)Math.Min(level.MaxValue, piece.Stock + units * level.UnitValue);
        return piece with { Stock = stock, Since = stock >= level.MaxValue ? time : piece.Since + units * level.UnitTime };
    }

    /// <summary>Highest level of the collection that is reached.</summary>
    public static int CollectionLevel(GameDataManager data, PlayerProfile player) =>
        Collection(data, player) is var points ? data.Homes.Collection.Where(l => l.Value.Points <= points).Select(l => l.Key).DefaultIfEmpty(0).Max() : 0;

    /// <summary>More city stamina with the bed net active.</summary>
    public static int ExtraStamina(GameDataManager data, PlayerProfile player) => (int)(Active(data, player, Bed)?.Fixed ?? 0);
    /// <summary>Attributes that the active pieces give to the team.</summary>
    public static IEnumerable<string> Attributes(GameDataManager data, PlayerProfile? player) => player is null ? [] :
        Of(player).Special.Where(s => s.Level > 0).Select(s => data.Homes.Special.TryGetValue(s.Id, out var info) ? LevelOf(info, s.Level)?.Attribute : null).OfType<string>().Where(a => a.Length > 0);
    /// <summary>Part of the stamina that a dodge still costs.</summary>
    public static float DodgeCost(GameDataManager data, PlayerProfile? player) => player is null ? 1 : 1 + (Active(data, player, "Skateboard")?.Saving ?? 0);

    // ---- messages -------------------------------------------------------------------------------------------------

    internal static StateRpc Reply(int type, params Wrapper[] values) => new(RoomReplyFn, w => w.Int32(type).Wrappers(values));
    static byte[] Numbers(params double[] values) => [.. values.SelectMany(BitConverter.GetBytes)];
    internal static Wrapper Vector(double x, double y, double z) => new(17, Numbers(x, y, z));
    internal static Wrapper Transform(Place p) => new(23, Numbers(p.Qx, p.Qy, p.Qz, p.Qw, p.X, p.Y, p.Z, p.Sx, p.Sy, p.Sz));

    static Outcome Failed(PlayerProfile player, int type, string id, string why) => new(player, why, [Reply(type, Wrapper.Name(id), Wrapper.Bool(false))]);

    internal static double[] Doubles(IReadOnlyList<Wrapper> values, int index, int count) =>
        index < values.Count && values[index].Data.Length == count * 8 && Enumerable.Range(0, count).Select(i => BitConverter.ToDouble(values[index].Data, i * 8)).ToArray() is var list &&
        list.All(d => double.IsFinite(d) && Math.Abs(d) < 1e9) ? list : throw new InvalidDataException($"Parameter {index} is not {count} numbers.");
    static Place At(IReadOnlyList<Wrapper> values, int index) => At(Doubles(values, index, 10));
    internal static Place At(IReadOnlyList<double> d) => new(d[0], d[1], d[2], d[3], d[4], d[5], d[6], d[7], d[8], d[9]);
    internal static double[] List(Place p) => [p.Qx, p.Qy, p.Qz, p.Qw, p.X, p.Y, p.Z, p.Sx, p.Sy, p.Sz];
    internal static uint Key(PlacedFurniture p) => HomeTables.Id(p.Item, p.At[4], p.At[5], p.At[6]);
    internal static string Word(IReadOnlyList<Wrapper> values, int index) => index < values.Count && values[index].Type is 14 or 15 ? values[index].Word is None ? "" : values[index].Word : "";
    static bool Yes(IReadOnlyList<Wrapper> values, int index) => index < values.Count && values[index].Type == 1 && values[index].Number != 0;

    static void WriteNames(BitWriter w, IReadOnlyCollection<string> names)
    {
        w.WriteUInt16((ushort)names.Count);
        foreach (string name in names) RpcWriter.RawName(w, name);
    }

    static (string, Action<BitWriter>) PlansInUse(GameDataManager data, PlayerProfile player) => ("CurDecorationPlans", w =>
    {
        var plans = data.Homes.Houses.Values.Select(h => (h.Id, Plan: Plan(data, player, h))).Where(p => p.Plan is not null).ToList();
        w.WriteUInt16((ushort)plans.Count);
        foreach (var (house, plan) in plans) { RpcWriter.RawName(w, house); RpcWriter.RawName(w, plan!); }
    });
    static (string, Action<BitWriter>) PlansBought(PlayerProfile player) => ("SaveDecorationPlan", w => WriteNames(w, Of(player).Plans));
    static (string, Action<BitWriter>) ComfortValue(PlayerProfile player) => ("MaxComfort", w => w.WriteInt32(Of(player).Comfort));
    static (string, Action<BitWriter>) Shown(PlayerProfile player) => ("CurrentDisplayRealEstate", w => RpcWriter.RawName(w, Of(player).Display));
    static (string, Action<BitWriter>) AwardsTaken(PlayerProfile player) => ("FurnitureCollectAwardArray", w =>
    {
        w.WriteUInt16((ushort)Of(player).Awards.Count);
        foreach (int level in Of(player).Awards) w.WriteInt32(level);
    });
    static (string, Action<BitWriter>) RobotValue(GameDataManager data, PlayerProfile player) => ("RepairRobotValue", w =>
        w.WriteUInt64((ulong)(data.Homes.Of(Robot) is { } robot ? Piece(player, robot.Id).Progress : 0)));
    static (string, Action<BitWriter>) Guests(GameDataManager data, PlayerProfile player) => ("InviteCharacterDataArray", w =>
    {
        var rooms = Of(player).Guests.GroupBy(g => g.Room, StringComparer.OrdinalIgnoreCase).ToList();
        w.WriteUInt16((ushort)rooms.Count);
        foreach (var room in rooms)
        {
            RpcWriter.RawName(w, room.Key);
            w.WriteUInt16((ushort)room.Count());
            foreach (var guest in room) { RpcWriter.RawName(w, guest.Character); w.WriteInt32(guest.Index); }
            w.WriteInt32(room.Max(g => data.Homes.Guests.GetValueOrDefault(g.Character)?.Gender ?? 0)); // who else can live there
        }
    });
    internal const int ManualFn = 477;
    internal const string DecorationPage = "RealEstate_zhuangxiu";
    static (string, Action<BitWriter>) Manual(PlayerProfile player) => ("TeachGuideUnLockArray", w =>
    {
        w.WriteUInt16((ushort)(Of(player).Decorator ? 1 : 0));
        if (Of(player).Decorator) RpcWriter.RawName(w, DecorationPage);
    });
    /// <summary>State of every special piece that the account knows about: FFurnitureActivateState.</summary>
    static (string, Action<BitWriter>) States(GameDataManager data, PlayerProfile player) => ("FurnitureActivateStates", w =>
    {
        var known = data.Homes.Special.Values.Select(i => (Info: i, State: Piece(player, i.Id), Met: Met(player, i), Done: Progress(player, i)))
            .Where(s => s.Met || s.State.Level > 0 || s.Done > 0).ToList();
        w.WriteUInt16((ushort)known.Count);
        foreach (var (info, state, met, done) in known)
        {
            RpcWriter.RawName(w, info.Id);
            w.WriteBit(met);
            w.WriteInt32((int)Math.Min(int.MaxValue, done));
            w.WriteBit(state.Level > 0);
            w.WriteInt32(state.Level);
            w.WriteInt32(state.Used);
            w.WriteUInt64((ulong)state.Reset);
        }
    });

    public static (string, Action<BitWriter>)[] Properties(GameDataManager data, PlayerProfile player) =>
        [PlansInUse(data, player), PlansBought(player), States(data, player), AwardsTaken(player), Shown(player), ComfortValue(player), RobotValue(data, player), Guests(data, player), Manual(player),
            .. Of(player).Motions is null ? [] : new[] { MotionsUsed(player) }, .. Of(player).Cooked > 0 || Of(player).CookedBy is not null ? CooksOfDay(player) : [], .. Of(player).Camps is null ? [] : new[] { CampSystem.Names(player) }];

    /// <summary>Rows of the tables of the home, or null for another table.</summary>
    public static List<RecordValue[]>? Rows(string table, PlayerProfile player, GameDataManager? data)
    {
        var home = Of(player);
        return table switch
        {
            "RealEstateDataRec" => [.. home.Houses.Select(h => new RecordValue[] { RecordValue.Wide(h), 1 })],
            "FurnitureActivateDataRec" => [.. home.Collected.Select(f => new RecordValue[] { RecordValue.Ansi(f), 1 })],
            "FurnitureAttributeDataRec" => data is null || home.Collected.Count == 0 ? [] : [[RecordValue.Ansi("Collect"), Collection(data, player)]],
            "RoomDecorationRec" => data is null ? [] : [.. home.Houses.Select(h => (House: h, Plan: data.Homes.Houses.TryGetValue(h, out var info) ? Plan(data, player, info) : null))
                .Where(r => r.Plan is not null).Select(r => new RecordValue[] { RecordValue.Wide(r.House), RecordValue.Wide(r.Plan!), 0 })],
            "SpecialFurnitureLevelRec" => [.. home.Special.Where(s => s.Level > 0).Select(s => new RecordValue[] { RecordValue.Wide(s.Id), s.Level })],
            "FurnitureLayoutDataRec" => data is null ? [] : [.. home.Placed.Select(p => Row(data, p, p.Room))],
            CampSystem.Table => data is null ? [] : [.. (home.Camps ?? []).SelectMany(c => (c.Pieces ?? []).Select(p => Row(data, p, $"{c.Room}{c.Index}")))],
            "FishKeepFishTankDataRec" => AquariumSystem.Rows(player),
            _ => null,
        };
    }
    public static readonly IReadOnlySet<string> Tables = new HashSet<string> { "FishKeepFishTankDataRec", "RealEstateDataRec", "FurnitureActivateDataRec", "FurnitureAttributeDataRec", "RoomDecorationRec", "SpecialFurnitureLevelRec", "FurnitureLayoutDataRec", CampSystem.Table };

    internal static int TypeOf(GameDataManager data, string item) => data.Homes.Special.ContainsKey(item) ? SpecialType : data.Homes.Furniture.GetValueOrDefault(item)?.Type ?? 0;
    static RecordValue[] Row(GameDataManager data, PlacedFurniture p, string room) =>
    [
        RecordValue.Long(Key(p)), RecordValue.Wide(p.Item), TypeOf(data, p.Item), RecordValue.Wide(HomeTables.Write(At(p.At))), RecordValue.Wide(p.Used), RecordValue.Wide(ShelfText(p)), RecordValue.Wide(room),
    ];

    internal static string ShelfText(PlacedFurniture p) => p.Shelf is not { Count: > 0 } shelf ? "" :
        JsonSerializer.Serialize(new { HandmadeItems = shelf.OrderBy(s => s.Key).Select(s => new { index = s.Key, itemID = s.Value }) });

    // ---- changes --------------------------------------------------------------------------------------------------

    /// <summary>Furniture comes back to the bag. It is not something new won, so no task counts it.</summary>
    internal static PlayerProfile Return(GameDataManager data, PlayerProfile player, IEnumerable<string> items) =>
        ProgressionSystem.Merge(items.Where(i => i.Length > 0 && !data.Homes.Special.ContainsKey(i)).Select(i => new ItemCost(i, 1))) is { Count: > 0 } back
            ? RewardSystem.Apply(data, player, back) with { Obtained = player.Obtained } : player;
    internal static IEnumerable<string> Contents(PlacedFurniture p) => [p.Item, p.Used, .. p.Shelf?.Values ?? []];

    /// <summary>Everything that follows from another set of placed furniture.</summary>
    internal static PlayerProfile Placed(GameDataManager data, PlayerProfile player, IReadOnlyList<PlacedFurniture> placed)
    {
        var home = Of(player) with { Placed = placed };
        int comfort = placed.GroupBy(p => p.Room, StringComparer.OrdinalIgnoreCase).Select(r => ComfortOf(data, r)).DefaultIfEmpty(0).Max();
        player = With(player, home with { Comfort = Math.Max(home.Comfort, comfort) });
        if (data.Homes.Of(Bed) is { } bed && !Piece(player, bed.Id).Met && placed.Any(p => data.Homes.Furniture.GetValueOrDefault(p.Item)?.Kind is "EBed"))
            player = With(player, Piece(player, bed.Id) with { Met = true });
        return player;
    }

    static int ComfortOf(GameDataManager data, IEnumerable<PlacedFurniture> pieces) => pieces.Sum(p => data.Homes.Attributes.GetValueOrDefault(p.Item).Comfort);

    /// <summary>PlayerState.RoomDetailArray: number of the field in the capture of 27/12 (F-370).</summary>
    public const uint RoomsHandle = 146;

    /// <summary>
    /// Each house with its comfort now and its pieces. The screens of the house read the comfort only from here (0xA0E5260);
    /// MaxComfort is the best that there has been. The official server leaves out the places of the pieces.
    /// </summary>
    internal static StateField Rooms(GameDataManager data, PlayerProfile player) => new(RoomsHandle, w =>
    {
        var houses = Of(player).Houses;
        w.WriteUInt16((ushort)houses.Count);
        uint handle = 0;
        foreach (string house in houses)
        {
            var pieces = Of(player).Placed.Where(p => Same(p.Room, house)).ToList();
            w.WritePackedUInt32(++handle);
            RpcWriter.RawName(w, house);
            w.WritePackedUInt32(++handle);
            w.WriteInt32(ComfortOf(data, pieces));
            w.WritePackedUInt32(++handle);
            w.WriteUInt16((ushort)pieces.Count);
            for (int i = 0; i < pieces.Count; i++)
            {
                w.WritePackedUInt32((uint)i + 1);
                RpcWriter.RawName(w, pieces[i].Item);
            }
            w.WritePackedUInt32(0);
            handle++; // FurnitureTransformList
        }
        w.WritePackedUInt32(0);
    });

    /// <summary>Every change of a house or of its pieces, whatever did it.</summary>
    public static void Follow(GameDataManager data, PlayerProfile before, PlayerProfile after, List<Outgoing> messages)
    {
        if (!ReferenceEquals(Of(before).Placed, Of(after).Placed) || !ReferenceEquals(Of(before).Houses, Of(after).Houses)) messages.Add(Rooms(data, after));
    }

    /// <summary>ServerPlayerRequestTransfer: [level][transform][loading screen].</summary>
    public const int BesideFn = 729;
    const double BesideReach = 3000;
    /// <summary>Effects with which the player holds the water gun or the spray; they give their ability at level 1.</summary>
    internal static readonly string[] Tools = ["Buff_GA_Male_WaterPistol", "Buff_GA_Female_WaterPistol", "Buff_GA_Male_spray", "Buff_GA_Female_spray"];
    /// <summary>HomeGameMode of the pawn (EHTHomeGameMode): how it holds the tool.</summary>
    public const uint HomeGameModeHandle = 136;
    /// <summary>What the server puts in the hand with an effect, the same for both sexes (GC_Buff_Weapon_Home_Spary and _WaterPistol, F-372).</summary>
    internal static (string Weapon, uint Mode)? ToolOf(string effect) => !Tools.Contains(effect) ? null
        : effect.EndsWith("spray", StringComparison.Ordinal) ? (WeaponSystem.Folder + "Weapon_Female051_Home_Spary", 2u) : (WeaponSystem.Folder + "Weapon_Female051_Home_WaterPistol", 1u);

    /// <summary>Some actions with a guest begin with the player in front of it: the official server only does it inside a house (0x8597070, F-371).</summary>
    public static Outcome Beside(PlayerProfile player, RpcReader args, string room, (double X, double Y, double Z)? from)
    {
        string level = args.Text();
        var place = args.Transform();
        int loading = args.VarList() is [int type, ..] ? type : 0;
        if (room.Length == 0 || !Same(level, QuestSystem.MapOf(player))) return Outcome.Refuse("nobody is moved outside of a house");
        if (!new[] { place.X, place.Y, place.Z, place.Qx, place.Qy, place.Qz, place.Qw }.All(double.IsFinite)
            || from is { } at && Math.Sqrt(Math.Pow(at.X - place.X, 2) + Math.Pow(at.Y - place.Y, 2) + Math.Pow(at.Z - place.Z, 2)) > BesideReach) return Outcome.Refuse($"the place is not in {room}");
        double yaw = Math.Atan2(2 * (place.Qw * place.Qz + place.Qx * place.Qy), 1 - 2 * (place.Qy * place.Qy + place.Qz * place.Qz)) * 180 / Math.PI;
        string transform = FormattableString.Invariant($"{place.X:F6},{place.Y:F6},{place.Z:F6}|0.000000,{yaw:F6},0.000000|1.000000,1.000000,1.000000");
        return new Outcome(player, $"beside the guest in {room} (loading type {loading})", [new TransferOrder("None", loading, new TransferPoint(level, transform))]);
    }

    internal static StateRpc State(GameDataManager data, PlayerProfile player) => EventSystem.Property(ComfortValue(player), States(data, player));

    /// <summary>What other systems did that a special piece waits for: money spent on vehicles, city stamina and deliveries.</summary>
    public static PlayerProfile Track(GameDataManager data, PlayerProfile before, PlayerProfile after, List<Outgoing> messages)
    {
        PlayerProfile start = after;
        void Count(string type, long amount, bool meets)
        {
            if (amount <= 0 || data.Homes.Of(type) is not { } info) return;
            var piece = Piece(after, info.Id);
            after = With(after, piece with { Met = piece.Met || meets, Progress = piece.Level > 0 || type == Robot ? piece.Progress + amount : piece.Progress });
        }
        Count(Bed, TycoonSystem.Count(after, "CommonStaminaUsed") - TycoonSystem.Count(before, "CommonStaminaUsed"), false);
        Count(Robot, TycoonSystem.Count(after, VehicleMoney) - TycoonSystem.Count(before, VehicleMoney), true);
        Count(Mailbox, TycoonSystem.Count(after, Deliveries) - TycoonSystem.Count(before, Deliveries), true);
        bool changed = !ReferenceEquals(start, after) || data.Homes.Special.Values.Any(i => i.Activate is "Quest" or "AddItem" && Met(after, i) && !Met(before, i));
        if (changed) messages.Add(EventSystem.Property(States(data, after), RobotValue(data, after)));
        return after;
    }
    /// <summary>Counters of <see cref="PlayerTycoon"/>: fons spent on vehicles, and deliveries of the city finished.</summary>
    public const string VehicleMoney = "vehiclemoney", Deliveries = "deliveries";

    public static (string Room, Outcome Outcome)? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, string room, DateTimeOffset now, Random random)
    {
        if (channel != 4) return null;
        switch (function)
        {
            case BuyFn: return (room, Buy(data, player, args.Name(), random));
            case ShowFn: return (room, Display(player, args.Name()));
            case HideFn: return (room, Display(player, None));
            case CollectFn:
                var (kind, list) = args.HottaMessage();
                return (room, kind switch
                {
                    0 => Awards(data, player, random),
                    1 => Collect(data, player, [Word(list, 0)]),
                    2 => Collect(data, player, [.. (player.Items ?? []).Select(i => i.ItemId)]),
                    _ => Outcome.Refuse($"collection message {kind}"),
                });
            case CampSystem.SetNameFn: return (room, CampSystem.SetName(player, room, args.Int32(), args.Text(), args.Text()));
            case CampSystem.FlagFn: return (room, new Outcome(player, $"camp room: {args.Bool()}", []));
            case RoomFn:
                int type = args.Int32();
                var values = GachaSystem.Values(args);
                if (type == EnterRoom)
                {
                    string entered = Word(values, 0);
                    var news = new List<Outgoing>();
                    var arrived = AquariumSystem.Live(data, player, now, random, news);
                    return (entered, new Outcome(arrived, $"in room {entered}", news));
                }
                if (type == LeaveRoom) return ("", new Outcome(player, "out of the room", []));
                return (room, Room(data, player, type, values, room, now, random));
            default: return null;
        }
    }

    static Outcome Buy(GameDataManager data, PlayerProfile player, string id, Random random)
    {
        if (!data.Homes.Houses.TryGetValue(id, out var house) || !house.CanBuy) return Outcome.Refuse($"house {id} is not for sale");
        if (Owns(player, id)) return Outcome.Refuse($"house {house.Id} is already owned");
        if (house.Right.Length > 0 && !TycoonSystem.Rights(data, player).Contains(house.Right, StringComparer.OrdinalIgnoreCase)) return Outcome.Refuse($"house {house.Id} needs {house.Right}");
        if (RewardSystem.Spend(player, [new(house.Currency, house.Price)]) is not { } paid) return Outcome.Poor($"house {house.Id}: not enough {house.Currency}");
        var home = Of(paid);
        var after = With(paid, home with { Houses = [.. home.Houses, house.Id], Plans = FirstPlan(data, house) is { } plan ? [.. home.Plans, plan] : home.Plans });
        after = Placed(data, after, [.. home.Placed, .. (data.Homes.Spots.GetValueOrDefault(house.Id) ?? [])
            .Where(s => data.Homes.Furniture.ContainsKey(s.Item)) // three pieces of the table are not in the game any more
            .Select(s => new PlacedFurniture(house.Id, s.Item, List(s.At), s.Used)).DistinctBy(Key)]);
        if (data.TeleportPoints.TryGetValue(house.Teleport, out var point) && (after.Teleports ?? []).All(t => t.PointId != point.Id))
            after = after with { Teleports = [.. after.Teleports ?? [], new PlayerTeleport(point.Id)] };
        // The owl works from the first house on, with nothing to do (text of its condition).
        if (data.Homes.Of(Owl) is { } owl && Piece(after, owl.Id).Level == 0) after = With(after, Piece(after, owl.Id) with { Met = true, Level = 1 });
        if (data.Homes.Of(Telephone) is { } phone) after = With(after, Piece(after, phone.Id) with { Met = true });
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, HouseReason);
        messages.Add(EventSystem.Property(PlansBought(after), PlansInUse(data, after), ComfortValue(after), States(data, after)));
        messages.Add(new StateRpc(BoughtFn, w => w.Name(house.Id)));
        if (QuestSystem.Report(data, after, "REALESTATE_BUY", 1, random, what: [house.Id]) is { Player: { } reported } step) { after = reported; messages.AddRange(step.Messages); }
        return new Outcome(after, $"house {house.Id} bought for {house.Price} {house.Currency}", messages);
    }

    static Outcome Display(PlayerProfile player, string house)
    {
        if (house is "" or None) house = None;
        else if (Of(player).Houses.FirstOrDefault(h => Same(h, house)) is { } own) house = own;
        else return Outcome.Refuse($"house {house} is not owned");
        var after = With(player, Of(player) with { Display = house });
        return new Outcome(after, $"house shown: {house}", [EventSystem.Property(Shown(after))]);
    }

    /// <summary>Enters furniture of the bag in the collection.</summary>
    static Outcome Collect(GameDataManager data, PlayerProfile player, IReadOnlyList<string> items)
    {
        var home = Of(player);
        var fresh = items.Select(i => player.Items?.FirstOrDefault(x => Same(x.ItemId, i) && x.Amount > 0)?.ItemId).OfType<string>()
            .Where(i => data.Homes.Attributes.ContainsKey(i) && !home.Collected.Contains(i, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (fresh.Count == 0) return Outcome.Refuse("no new furniture for the collection");
        var after = With(player, home with { Collected = [.. home.Collected, .. fresh] });
        return new Outcome(after, $"{fresh.Count} pieces in the collection, {Collection(data, after)} points", [OpActivitySystem.HottaMessage(CollectedFn, 4, Wrapper.Names(fresh))]);
    }

    /// <summary>Rewards of every level of the collection that is reached and was not taken.</summary>
    static Outcome Awards(GameDataManager data, PlayerProfile player, Random random)
    {
        var home = Of(player);
        int points = Collection(data, player);
        var levels = data.Homes.Collection.Where(l => l.Value.Points <= points && !home.Awards.Contains(l.Key)).ToList();
        var rewards = new List<ItemCost>();
        foreach (var (level, (_, drop)) in levels)
        {
            if (RewardSystem.Resolve(data, drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } content) return Outcome.Refuse($"collection level {level}: unknown content {drop}");
            rewards.AddRange(content.Select(c => new ItemCost(c.ItemId, c.Amount)));
        }
        if (levels.Count == 0) return Outcome.Refuse("no collection reward to take");
        var gained = ProgressionSystem.Merge(rewards);
        var after = RewardSystem.Apply(data, With(player, home with { Awards = [.. home.Awards, .. levels.Select(l => l.Key)] }), gained);
        var messages = new List<Outgoing> { ProgressionSystem.Popup(gained) };
        ExplorationSystem.AddRoleExp(data, messages, player, after);
        ProgressionSystem.AddStacks(messages, player, after, CollectReason);
        messages.Add(EventSystem.Property(AwardsTaken(after)));
        messages.Add(OpActivitySystem.HottaMessage(CollectedFn, 3));
        return new Outcome(after, $"collection rewards {string.Join(", ", levels.Select(l => l.Key))}", messages);
    }

    // ---- rooms ----------------------------------------------------------------------------------------------------

    static Outcome Room(GameDataManager data, PlayerProfile player, int type, IReadOnlyList<Wrapper> values, string room, DateTimeOffset now, Random random)
    {
        var t = data.Homes;
        string first = Word(values, 0);
        bool own = room.Length > 0 && Owns(player, room);
        switch (type)
        {
            case QueryShelf:
            {
                var at = Doubles(values, 1, 3);
                return Find(player, room, first, at) is not { } shelf ? Outcome.Refuse($"no {first} there") : new Outcome(player, $"shelf {first}", [Shelf(shelf)]);
            }
            case PutFigure: return own ? Figures(data, player, room, first, Doubles(values, 1, 3), [(GachaSystem.Int(values, 3), Word(values, 2))], values) : Outcome.Refuse("not in an own house");
            case PutFigures: return own ? Figures(data, player, room, first, Doubles(values, 1, 3), Listed(Word(values, 2)), null) : Outcome.Refuse("not in an own house");
            // The fifth value is the house, not a covering (0xA0F3280, E-146): coverings are changed with ChangeView.
            case PlaceItem: return own && Same(Word(values, 4), room) ? Lay(data, player, room, first, At(values, 1), At(values, 2)) : Outcome.Refuse($"{first}: not in the own house {Word(values, 4)}");
            case StoreItem:
            {
                if (!own) return Outcome.Refuse("not in an own house");
                var place = At(values, 1);
                if (Find(player, room, first, [place.X, place.Y, place.Z]) is not { } piece || t.Special.ContainsKey(piece.Item)) return Outcome.Refuse($"no {first} there");
                var after = Return(data, Placed(data, player, [.. Of(player).Placed.Where(p => !ReferenceEquals(p, piece))]), Contents(piece));
                var messages = new List<Outgoing>();
                after = AquariumSystem.Relocate(after, piece, null, messages);
                ProgressionSystem.AddStacks(messages, player, after, StoreReason);
                messages.Add(Reply(StoreItem, Wrapper.Name(piece.Item), new Wrapper(35, new byte[4]), Wrapper.Name(piece.Used.Length > 0 ? piece.Used : None), values[1]));
                return new Outcome(after, $"{piece.Item} stored", messages);
            }
            // The decoration screen was open: the first time its page of the manual opens (0xA00E860).
            case ScreenClosed: return Of(player).Decorator ? new Outcome(player, "decoration screen closed", [])
                : With(player, Of(player) with { Decorator = true }) is var reader ? new Outcome(reader, $"manual page {DecorationPage}", [EventSystem.Property(Manual(reader)), new StateRpc(ManualFn, w => w.Name(DecorationPage))]) : null!;
            case BuyPlan: return Decorate(data, player, first);
            case UsePlan:
            {
                if (!t.Houses.TryGetValue(first, out var house) || !Owns(player, first)) return Outcome.Refuse($"house {first} is not owned");
                if (!t.Plans.TryGetValue(Word(values, 1), out var plan) || !Same(plan.Room, house.Id) || !HasPlan(data, player, plan)) return Outcome.Refuse($"plan {Word(values, 1)} is not owned");
                var after = With(player, Of(player) with { Rooms = new Dictionary<string, string>(Of(player).Rooms) { [house.Id] = plan.Id } });
                return new Outcome(after, $"{house.Id} with plan {plan.Id}", [EventSystem.Property(PlansInUse(data, after)), Reply(UsePlan, Wrapper.Name(house.Id), Wrapper.Name(plan.Id))]);
            }
            case ChangeView: return Lie(data, player, room, own, values);
            case ActivateSpecial: return Activate(data, player, first, now);
            case UpgradeSpecial: return Upgrade(data, player, first, now);
            case TakeReward: return Take(data, player, first, now, random);
            case Photo:
            {
                if (!t.Special.TryGetValue(first, out var info) || info.Activate != "Photo") return Outcome.Refuse($"{first} does not ask for a photo");
                if (Met(player, info)) return Outcome.Refuse($"{info.Id} already has its photo");
                var after = With(player, Piece(player, info.Id) with { Met = true });
                return new Outcome(after, $"photo of {info.Id}", [EventSystem.Property(States(data, after))]);
            }
            case RoomMark or FurnitureMark or Interact or PreviewFurniture: return new Outcome(player, $"room message {type}", []);
            case Invite:
            {
                // House, character and place, as the dispatcher of the game reads them (0xA104221, rules in 0xA0E9860).
                string who = Word(values, 1);
                int index = values.Count > 2 ? GachaSystem.Int(values, 2) : -1;
                if (!t.Houses.TryGetValue(first, out var house) || !Owns(player, first)) return Outcome.Refuse($"house {first} is not owned");
                if (!t.Guests.TryGetValue(who, out var info) || (player.Characters ?? []).All(c => !Same(c.CharacterId, who))) return Outcome.Refuse($"character {who} can not be invited");
                int level = LikeabilitySystem.Roles(data, player).FirstOrDefault(r => Same(r.RoleId, info.Affinity))?.Level ?? 0;
                if (level < info.Level) return Outcome.Refuse($"character {who}: affinity {level} of {info.Level}");
                if (index < 0 || index >= house.Guests) return Outcome.Refuse($"place {index} for a guest");
                var all = Of(player).Guests;
                var replaced = all.FirstOrDefault(g => Same(g.Room, house.Id) && g.Index == index && !Same(g.Character, who));
                var rest = all.Where(g => g != replaced && !Same(g.Character, who)).ToList();
                if (rest.Any(g => Same(g.Room, house.Id) && t.Guests.GetValueOrDefault(g.Character)?.Gender != info.Gender))
                    return new Outcome(null, $"{who} does not go with the guests of {house.Id}", [Notice("gender_is_not_match"), Reply(Invite, values[0], values[1], values[2], Wrapper.Bool(false))]);
                bool known = all.Any(g => Same(g.Character, who));
                var after = With(player, Of(player) with { Guests = [.. rest, new PlayerGuest(house.Id, info.Id, index)] });
                if (!known) after = TycoonSystem.Add(after, "InviteCharacter");
                return new Outcome(after, $"{info.Id} moves into {house.Id}", [Reply(Invite, [values[0], values[1], values[2], Wrapper.Bool(true), .. replaced is null ? Array.Empty<Wrapper>() : [Wrapper.Name(replaced.Character)]]),
                    EventSystem.Property(Guests(data, after))]); // the answer first: with it the client looks in its old list for the body that has to go (E-147)
            }
            case SendAway:
            {
                string who = Word(values, 1);
                if (Of(player).Guests.FirstOrDefault(g => Same(g.Character, who) && Same(g.Room, first)) is not { } guest) return Outcome.Refuse($"{who} does not live in {first}");
                var after = With(player, Of(player) with { Guests = [.. Of(player).Guests.Where(g => g != guest)] });
                return new Outcome(after, $"{who} left {guest.Room}", [Reply(SendAway, values[0], values[1]), EventSystem.Property(Guests(data, after))]);
            }
            case SetSpecial:
            {
                string id = Word(values, 1);
                if (!own || !Same(first, room) || !t.Special.TryGetValue(id, out var info) || !info.Houses.Contains(room, StringComparer.OrdinalIgnoreCase)) return Outcome.Refuse($"{id} does not go in {first}");
                var rest = Of(player).Placed.Where(p => !(Same(p.Room, room) && Same(p.Item, id)));
                // With the flag off the piece is only put away.
                var after = Placed(data, player, Yes(values, 2) ? [.. rest, new PlacedFurniture(room, info.Id, List(At(values, values.Count > 4 ? 4 : 3)))] : [.. rest]);
                return new Outcome(after, $"{info.Id} in {room}", []);
            }
            case StoreSpecials:
                if (!own) return Outcome.Refuse("not in an own house");
                return new Outcome(Placed(data, player, [.. Of(player).Placed.Where(p => !(Same(p.Room, room) && t.Special.ContainsKey(p.Item)))]), $"special pieces of {room} put away", []);
            case PlaceSpecials:
            {
                if (!own) return Outcome.Refuse("not in an own house");
                var here = Of(player).Placed.Where(p => Same(p.Room, room)).Select(p => p.Item).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var added = (t.SpecialSpots.GetValueOrDefault(room) ?? []).Where(s => !here.Contains(s.Item) && t.Special.TryGetValue(s.Item, out var info) && info.Houses.Contains(room, StringComparer.OrdinalIgnoreCase))
                    .Select(s => new PlacedFurniture(room, s.Item, List(s.At))).ToList();
                return new Outcome(Placed(data, player, [.. Of(player).Placed, .. added]), $"{added.Count} special pieces placed in {room}", []);
            }
            case UseMotion:
            {
                if (!t.Motions.TryGetValue(first, out var motion)) return Outcome.Refuse($"unknown motion {first}");
                var used = Of(player).Motions ?? new Dictionary<string, int>();
                if (used.GetValueOrDefault(motion.Id) >= motion.Times) return new Outcome(player, $"motion {motion.Id}: nothing more to win", []);
                if (LikeabilitySystem.Gain(data, player, motion.Character, motion.Points) is not { } gain) return Outcome.Refuse($"motion {motion.Id}: no affinity with {motion.Character}");
                var after = With(gain.Player, Of(gain.Player) with { Motions = new Dictionary<string, int>(used, StringComparer.OrdinalIgnoreCase) { [motion.Id] = used.GetValueOrDefault(motion.Id) + 1 } });
                return new Outcome(after, $"motion {motion.Id}: {motion.Points} affinity with {motion.Character}", [.. gain.Messages, EventSystem.Property(MotionsUsed(after)), Reply(MotionReply, Wrapper.Name(motion.Id))]);
            }
            case CookReward: return Cooked(data, player, "", now, random);
            case CharacterCookReward: return Cooked(data, player, first, now, random);
            case >= CampSystem.Save and <= CampSystem.Recover: return CampSystem.Handle(data, player, type, values, own ? room : "");
            // Guilt, that a piece takes away (Mint never gives any), and what is only shown to friends in the house or not kept (F-257).
            case 11 or 12 or >= 24 and <= 29 or 34 or 37 or 38: return new Outcome(player, $"room message {type}", []);
            case 16 or 17: return Outcome.Refuse("vehicles on show in a house: Mint does not create that actor yet");
            case NpcGift or HideNpc: return new Outcome(player, $"room message {type}", []);
            case >= DockShip and <= RemoveShip: return Outcome.Refuse("cruise ships have no data in this version of the game");
            case BirthdayGift or PickUpGift: return Outcome.Refuse($"room message {type}: the game does not have the content of this gift");
            case var tank when AquariumSystem.Is(tank): return AquariumSystem.Handle(data, player, type, values, room, own, now, random);
            default: return Outcome.Refuse($"room message {type} ({string.Join(", ", values.Select(v => v.Type))})");
        }
    }

    /// <summary>A placed piece by name and place, as the client knows it.</summary>
    internal static PlacedFurniture? Find(PlayerProfile player, string room, string item, double[] at) => Of(player).Placed
        .Where(p => Same(p.Room, room) && Same(p.Item, item)).Select(p => (Piece: p, Far: Math.Abs(p.At[4] - at[0]) + Math.Abs(p.At[5] - at[1]) + Math.Abs(p.At[6] - at[2])))
        .Where(p => p.Far < 3).OrderBy(p => p.Far).Select(p => p.Piece).FirstOrDefault();

    static StateRpc Shelf(PlacedFurniture shelf) => Reply(QueryShelf, [.. (shelf.Shelf ?? new Dictionary<int, string>()).OrderBy(s => s.Key).SelectMany(s => new[] { Wrapper.Int32(s.Key), Wrapper.Name(s.Value) })]);

    internal static List<(int, string)> Listed(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return [.. doc.RootElement.GetProperty("HandmadeItems").EnumerateArray().Take(65).Select(i => (i.GetProperty("index").GetInt32(), i.GetProperty("itemID").GetString() is { } id && id != None ? id : ""))];
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { throw new InvalidDataException("list of figures not understood"); }
    }

    /// <summary>Figures of a shelf: each one takes its place and the one that was there comes back.</summary>
    static Outcome Figures(GameDataManager data, PlayerProfile player, string room, string item, double[] at, IReadOnlyList<(int Index, string Item)> wanted, IReadOnlyList<Wrapper>? echo)
    {
        if (Find(player, room, item, at) is not { } shelf || data.Homes.Furniture.GetValueOrDefault(shelf.Item)?.Kind != "EHandmadeShelf") return Outcome.Refuse($"no shelf {item} there");
        var figures = new Dictionary<int, string>(shelf.Shelf ?? new Dictionary<int, string>());
        var back = new List<string>();
        var use = new List<ItemCost>();
        foreach (var (index, figure) in wanted)
        {
            if (index is < 0 or > 63) return Outcome.Refuse($"place {index} of the shelf");
            if (figure.Length > 0 && data.Homes.Furniture.GetValueOrDefault(figure) is not { Figure: true }) return Outcome.Refuse($"{figure} is not a figure");
            if (Same(figures.GetValueOrDefault(index, ""), figure)) continue;
            if (figures.Remove(index, out var old)) back.Add(old);
            if (figure.Length == 0) continue;
            use.Add(new ItemCost(figure, 1));
            figures[index] = data.Homes.Furniture[figure].Id;
        }
        var returned = Return(data, player, back);
        if ((use.Count == 0 ? returned : RewardSystem.Spend(returned, ProgressionSystem.Merge(use))) is not { } paid) return new Outcome(player, "figure not in the bag", [Shelf(shelf)]);
        var after = Placed(data, paid, [.. Of(paid).Placed.Select(p => ReferenceEquals(p, shelf) ? shelf with { Shelf = figures } : p)]);
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, returned, FigureBackReason);
        ProgressionSystem.AddStacks(messages, returned, after, FigureReason);
        messages.Add(echo is null ? Shelf(shelf with { Shelf = figures }) : Reply(PutFigure, [.. echo]));
        return new Outcome(after, $"figures of {shelf.Item} changed", messages);
    }

    /// <summary>Puts a piece of the bag in the room, or moves one that is there.</summary>
    static Outcome Lay(GameDataManager data, PlayerProfile player, string room, string item, Place from, Place to)
    {
        var t = data.Homes;
        if (!t.Furniture.TryGetValue(item, out var info) || !info.Room) return Outcome.Refuse($"{item} cannot be placed");
        var all = Of(player).Placed;
        var moved = Find(player, room, item, [from.X, from.Y, from.Z]);
        var cost = new List<ItemCost>();
        if (moved is null)
        {
            if (all.Count >= MaxPlaced || t.MaxCount.TryGetValue(info.Id, out int most) && all.Count(p => Same(p.Item, info.Id)) >= most) return Outcome.Refuse($"no more {info.Id} can be placed");
            cost.Add(new ItemCost(info.Id, 1));
        }
        var piece = new PlacedFurniture(room, info.Id, List(to), moved?.Used ?? "", moved?.Shelf);
        if (all.Any(p => !ReferenceEquals(p, moved) && Key(p) == Key(piece))) return Outcome.Refuse($"{info.Id} is already there");
        if ((cost.Count == 0 ? player : RewardSystem.Spend(player, ProgressionSystem.Merge(cost))) is not { } paid) return Outcome.Refuse($"{info.Id} is not in the bag");
        var after = Placed(data, paid, moved is null ? [.. all, piece] : [.. all.Select(p => ReferenceEquals(p, moved) ? piece : p)]);
        var messages = new List<Outgoing>();
        if (moved is not null) after = AquariumSystem.Relocate(after, moved, piece.At, messages);
        ProgressionSystem.AddStacks(messages, player, after, PlaceReason);
        if (Of(after).Comfort != Of(player).Comfort || Of(after).Special.Count != Of(player).Special.Count) messages.Add(State(data, after));
        return new Outcome(after, $"{info.Id} {(moved is null ? "placed" : "moved")} in {room}", messages);
    }

    /// <summary>Another flower or picture in a piece that is already placed.</summary>
    static Outcome Lie(GameDataManager data, PlayerProfile player, string room, bool own, IReadOnlyList<Wrapper> values)
    {
        string item = Word(values, 0), used = Word(values, 2);
        if (!own || Find(player, room, item, Doubles(values, 1, 3)) is not { } piece) return Outcome.Refuse($"no {item} there");
        if (Same(piece.Used, used)) return Outcome.Refuse($"{used} is already there");
        var back = Return(data, player, [piece.Used]);
        if ((used.Length == 0 ? back : RewardSystem.Spend(back, [new(used, 1)])) is not { } paid) return Outcome.Refuse($"{used} is not in the bag");
        var after = Placed(data, paid, [.. Of(paid).Placed.Select(p => ReferenceEquals(p, piece) ? piece with { Used = used } : p)]);
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, PlaceReason);
        messages.Add(Reply(ChangeView, [.. values.Take(3)]));
        return new Outcome(after, $"{piece.Item} with {(used.Length > 0 ? used : "nothing")}", messages);
    }

    static Outcome Decorate(GameDataManager data, PlayerProfile player, string id)
    {
        if (!data.Homes.Plans.TryGetValue(id, out var plan) || !Owns(player, plan.Room)) return Outcome.Refuse($"plan {id} is not for an own house");
        if (HasPlan(data, player, plan)) return Outcome.Refuse($"plan {plan.Id} is already owned");
        PlayerProfile? paid = plan.Price > 0 ? RewardSystem.Spend(player, [new(plan.Currency, plan.Price)]) : player;
        if (paid is null) return new Outcome(player, $"plan {plan.Id}: not enough {plan.Currency}", [Notice("sys_goods_currency_not_enough")]);
        var gifts = ProgressionSystem.Merge(plan.Gifts.Select(g => new ItemCost(g, 1)));
        var noted = With(paid, Of(paid) with { Plans = [.. Of(paid).Plans, plan.Id] });
        var after = gifts.Count > 0 ? RewardSystem.Apply(data, noted, gifts) : noted;
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, paid, PlanReason);
        ProgressionSystem.AddStacks(messages, paid, after, GiftReason);
        if (gifts.Count > 0) messages.Add(ProgressionSystem.Popup(gifts));
        messages.Add(EventSystem.Property(PlansBought(after)));
        messages.Add(Reply(BuyPlan, Wrapper.Name(plan.Id)));
        return new Outcome(after, $"plan {plan.Id} bought", messages);
    }
    internal static StateRpc Notice(string key) => new(AppearanceSystem.MessageFn, w => w.Text(key).Default().Name("Common"));

    // ---- food of the characters -----------------------------------------------------------------------------------

    /// <summary>RoomDataAsset: any character gives food three times a day, and two of them something else besides.</summary>
    const int CooksPerDay = 3;
    const string CookDrop = "drop_Food";
    const int CookReason = 0xA2;
    static readonly IReadOnlyDictionary<string, (int Times, string Drop)> Cooks = new Dictionary<string, (int, string)>
        { ["1072"] = (3, "drop_SpecialGift_radio_room"), ["1090"] = (1, "drop_SpecialGift_elyms_room") };

    static PlayerHome CookDay(PlayerHome home, DateTimeOffset now) => ShopSystem.PeriodStart("Daily", now) is var day && home.CookDay != day ? home with { CookDay = day, Cooked = 0, CookedBy = null } : home;

    static Outcome Cooked(GameDataManager data, PlayerProfile player, string character, DateTimeOffset now, Random random)
    {
        var home = CookDay(Of(player), now);
        string drop = CookDrop;
        if (character.Length == 0)
        {
            if (home.Cooked >= CooksPerDay) return Outcome.Refuse("no more food today");
            home = home with { Cooked = home.Cooked + 1 };
        }
        else
        {
            if (!Cooks.TryGetValue(character, out var cook)) return Outcome.Refuse($"{character} does not cook");
            int count = home.CookedBy?.GetValueOrDefault(character) ?? 0;
            if (count >= cook.Times) return Outcome.Refuse($"{character} does not give more today");
            drop = cook.Drop;
            home = home with { CookedBy = new Dictionary<string, int>(home.CookedBy ?? new Dictionary<string, int>()) { [character] = count + 1 } };
        }
        if ((drop == CookDrop ? Dish(data, random) : RewardSystem.Resolve(data, drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) ?? Own(data, drop)) is not { Count: > 0 } content) return Outcome.Refuse($"unknown content {drop}");
        var gained = ProgressionSystem.Merge(content.Select(c => new ItemCost(c.ItemId, c.Amount)));
        var after = RewardSystem.Apply(data, With(player, home), gained);
        var messages = new List<Outgoing> { ProgressionSystem.Popup(gained) };
        ProgressionSystem.AddStacks(messages, player, after, CookReason);
        messages.Add(EventSystem.Property(CooksOfDay(after)));
        return new Outcome(after, $"food from {(character.Length > 0 ? character : "a character")}: {string.Join(", ", gained.Select(g => $"{g.ItemId} x{g.Amount}"))}", messages);
    }
    /// <summary>A drop without a group in the client that has a sequence of its own, with one thing in it.</summary>
    static IReadOnlyList<RewardSystem.Reward>? Own(GameDataManager data, string drop) =>
        data.DropSequences.Where(s => s.Key.StartsWith(drop.Replace("drop_", "droplist_"), StringComparison.OrdinalIgnoreCase)).SelectMany(s => s.Value).Take(1)
            .Select(r => new RewardSystem.Reward(r.ItemId, Math.Max(1, r.MinNum))).ToList() is { Count: > 0 } rows ? rows : null;
    /// <summary>The client does not have the list of <see cref="CookDrop"/>, only the drop of every dish: one of them (deduced).</summary>
    static IReadOnlyList<RewardSystem.Reward> Dish(GameDataManager data, Random random)
    {
        var dishes = data.DropSequences.Values.SelectMany(rows => rows).Select(r => r.ItemId)
            .Where(i => i.StartsWith("Food_", StringComparison.Ordinal) && data.Progression.Items.TryGetValue(i, out var info) && info.Type.EndsWith("COOK_FOOD", StringComparison.Ordinal))
            .Distinct().Order(StringComparer.Ordinal).ToList();
        return dishes.Count == 0 ? [] : [new(dishes[random.Next(dishes.Count)], 1)];
    }
    static (string, Action<BitWriter>)[] CooksOfDay(PlayerProfile player) =>
        [("DailyCookRewardCount", w => w.WriteInt32(Of(player).Cooked)), ("CharacterCookCounts", w => WriteCounts(w, Of(player).CookedBy))];
    static (string, Action<BitWriter>) MotionsUsed(PlayerProfile player) => ("UseMotionCountArray", w => WriteCounts(w, Of(player).Motions));
    static void WriteCounts(BitWriter w, IReadOnlyDictionary<string, int>? counts)
    {
        w.WriteUInt16((ushort)(counts?.Count ?? 0));
        foreach (var (id, count) in counts ?? new Dictionary<string, int>()) { RpcWriter.RawName(w, id); w.WriteInt32(count); }
    }

    // ---- special pieces -------------------------------------------------------------------------------------------

    static Outcome Activate(GameDataManager data, PlayerProfile player, string id, DateTimeOffset now)
    {
        if (!data.Homes.Special.TryGetValue(id, out var info) || Piece(player, id).Level > 0) return Outcome.Refuse($"{id} cannot be activated");
        if (Of(player).Houses.Count == 0) return Outcome.Refuse("no house");
        var paid = player;
        if (info.Activate == "CostItem") paid = RewardSystem.Spend(player, [.. info.Conditions.Select(c => new RewardSystem.Reward(c.ItemId, c.Amount))]);
        else if (!Met(player, info)) paid = null;
        if (paid is null) return Failed(player, ActivateSpecial, info.Id, $"{info.Id}: what it asks for is missing");
        var piece = Piece(paid, info.Id) with { Met = true, Level = 1, Used = 0, Progress = info.Type == Robot ? Piece(paid, info.Id).Progress : 0, Reset = ShopSystem.PeriodStart(LevelOf(info, 1)?.Weekly == true ? "Weekly" : "Daily", now), Since = now.ToUnixTimeSeconds() };
        var after = TycoonSystem.Add(With(paid, piece), "SpFurnitureActivate");
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, ActivateReason);
        messages.Add(EventSystem.Property(States(data, after)));
        messages.Add(Reply(ActivateSpecial, Wrapper.Name(info.Id), Wrapper.Bool(true)));
        messages.AddRange(Stocks(data, after, info, piece));
        return new Outcome(after, $"{info.Id} active", messages, Changes(data, info, 1));
    }

    static IEnumerable<Outgoing> Stocks(GameDataManager data, PlayerProfile player, SpecialFurniture info, SpecialPiece piece)
    {
        if (info.Type is not (Flower or Robot) || LevelOf(info, piece.Level) is not { } level) return [];
        return [Reply(info.Type == Flower ? CottonReply : OilReply, Wrapper.Int32(piece.Stock), Wrapper.Int32(level.MaxValue), Wrapper.Int64(piece.Since))];
    }
    /// <summary>Oil of the repair robot (F-332): what it has by now, and the account after using some, with what tells the client.</summary>
    internal static int Oil(GameDataManager data, PlayerProfile player, DateTimeOffset now) =>
        data.Homes.Of(Robot) is { } info && Active(data, player, Robot) is { } level ? Fill(Piece(player, info.Id), level, now).Stock : 0;
    internal static (PlayerProfile Player, IEnumerable<Outgoing> Messages) UseOil(GameDataManager data, PlayerProfile player, int amount, DateTimeOffset now)
    {
        if (data.Homes.Of(Robot) is not { } info || Active(data, player, Robot) is not { } level) return (player, []);
        var piece = Fill(Piece(player, info.Id), level, now);
        piece = piece with { Stock = Math.Max(0, piece.Stock - amount) };
        return (With(player, piece), Stocks(data, player, info, piece));
    }

    /// <summary>A piece with attributes changes those of the whole team.</summary>
    static string? Changes(GameDataManager data, SpecialFurniture info, int level) => LevelOf(info, level)?.Attribute is { Length: > 0 } id ? id : null;

    static Outcome Upgrade(GameDataManager data, PlayerProfile player, string id, DateTimeOffset now)
    {
        if (!data.Homes.Special.TryGetValue(id, out var info) || Piece(player, id) is not { Level: > 0 } piece) return Outcome.Refuse($"{id} is not active");
        if (piece.Level >= info.Levels.Max(l => l.Level) || LevelOf(info, piece.Level) is not { } level) return Outcome.Refuse($"{info.Id} is at its last level");
        if (info.House.Length > 0 && piece.Level >= info.FreeLevels && !Owns(player, info.House)) return Failed(player, UpgradeSpecial, info.Id, $"{info.Id}: needs house {info.House}");
        long counted = level.Cost.Where(c => c.Progress).Sum(c => (long)c.Count);
        // The helmet asks for the stars of a team, which are not spent.
        var teams = level.Cost.Where(c => c.Progress && data.Racing.Fleets.ContainsKey(c.Item)).ToList();
        if (teams.FirstOrDefault(c => RacingSystem.FleetStars(data, player, c.Item) < c.Count) is { Count: > 0 } missing) return Failed(player, UpgradeSpecial, info.Id, $"{info.Id}: needs {missing.Count} stars of {missing.Item}");
        counted -= teams.Sum(c => (long)c.Count);
        if (info.Type != Mailbox && info.Type != Flower && info.Type != Robot && info.Type != Bed && counted > 0) return Failed(player, UpgradeSpecial, info.Id, $"{info.Id}: what it asks for is not counted yet");
        var items = level.Cost.Where(c => !c.Progress && c.Count > 0).Select(c => new RewardSystem.Reward(c.Item, c.Count)).ToList();
        if (Progress(player, info) < counted || (items.Count == 0 ? player : RewardSystem.Spend(player, items)) is not { } paid) return Failed(player, UpgradeSpecial, info.Id, $"{info.Id}: what the next level asks for is missing");
        piece = Fill(piece, level, now) with { Level = piece.Level + 1, Progress = info.Type is Flower or Robot ? piece.Progress : piece.Progress - counted };
        var after = With(paid, piece);
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, PlaceReason);
        messages.Add(EventSystem.Property(States(data, after)));
        messages.Add(Reply(UpgradeSpecial, Wrapper.Name(info.Id), Wrapper.Bool(true)));
        messages.AddRange(Stocks(data, after, info, piece));
        return new Outcome(after, $"{info.Id} at level {piece.Level}", messages, Changes(data, info, piece.Level));
    }

    /// <summary>
    /// Drops that the tables of the client do not have, from the text of each level: the odds of a purple and an orange module
    /// (blue otherwise), and the gold of the box.
    /// </summary>
    static IReadOnlyList<RewardSystem.Reward>? Known(GameDataManager data, SpecialFurniture info, SpecialLevel level, Random random)
    {
        if (info.Type == "BrokenBox" && level.Shown.Count > 0) return [new("gold", level.Shown[0])];
        if (info.Type != "Cheekpouch" || level.Shown.Count == 0) return null;
        int pick = random.Next(100) - level.Shown[0];
        string quality = "ITEM_QUALITY_" + (pick < 0 ? "PURPLE" : pick < level.Shown.ElementAtOrDefault(1) ? "ORANGE" : "BLUE");
        var modules = data.Equipment.Modules.Values.Where(m => m.Quality == quality && !m.Core).Select(m => m.Id).Order(StringComparer.Ordinal).ToList();
        return modules.Count == 0 ? null : [new(modules[random.Next(modules.Count)], 1)];
    }

    /// <summary>What a piece gives every day or week, or the cotton it has stored.</summary>
    static Outcome Take(GameDataManager data, PlayerProfile player, string id, DateTimeOffset now, Random random)
    {
        if (!data.Homes.Special.TryGetValue(id, out var info) || Piece(player, id) is not { Level: > 0 } piece || LevelOf(info, piece.Level) is not { Drop.Length: > 0 } level) return Outcome.Refuse($"{id} gives nothing");
        long times = 1;
        if (info.Type == Flower)
        {
            piece = Fill(piece, level, now);
            if ((times = piece.Stock) <= 0) return Failed(player, TakeReward, info.Id, $"{info.Id} is empty");
            piece = piece with { Stock = 0, Since = now.ToUnixTimeSeconds() };
        }
        else
        {
            piece = Renew(piece, level, now);
            if (piece.Used >= level.Times) return Failed(player, TakeReward, info.Id, $"{info.Id} was already taken");
            piece = piece with { Used = piece.Used + 1 };
        }
        var gained = new List<ItemCost>();
        if (data.Progression.Items.ContainsKey(level.Drop)) gained.Add(new ItemCost(level.Drop, times));
        else
            for (long i = 0; i < times; i++)
            {
                if ((Known(data, info, level, random) ?? RewardSystem.Resolve(data, level.Drop, player.RoleLevel, AppraisalSystem.Current(data, player), random)) is not { Count: > 0 } content) return Outcome.Refuse($"{info.Id}: unknown content {level.Drop}");
                gained.AddRange(content.Select(c => new ItemCost(c.ItemId, c.Amount)));
            }
        var rewards = ProgressionSystem.Merge(gained);
        var after = RewardSystem.Apply(data, With(player, piece), rewards);
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, RewardReason);
        messages.Add(EventSystem.Property(States(data, after)));
        messages.Add(Reply(TakeReward, [Wrapper.Name(info.Id), Wrapper.Bool(true), .. rewards.SelectMany(r => new[] { Wrapper.Name(r.ItemId), Wrapper.Int64(r.Amount) })]));
        if (info.Type == Flower) messages.AddRange(Stocks(data, after, info, piece));
        else messages.Add(Reply(BenefitReply, Wrapper.Name(info.Id), Wrapper.Int32(piece.Used)));
        return new Outcome(after, $"{info.Id}: {string.Join(", ", rewards.Select(r => $"{r.ItemId} x{r.Amount}"))}", messages);
    }

    /// <summary>What the pieces that store something have when the player enters, and the pieces whose period ended.</summary>
    public static (PlayerProfile Player, IReadOnlyList<Outgoing> Messages) Refresh(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        var messages = new List<Outgoing>();
        if (CookDay(Of(player), now) is var today && today != Of(player)) player = With(player, today);
        player = AquariumSystem.Live(data, AquariumSystem.Complete(data, player), now, Random.Shared, []);
        if (Of(player).Tanks is { Count: > 0 }) messages.Add(Reply(AquariumSystem.ControllerReply, Wrapper.Float(Of(player).Controller)));
        foreach (var piece in Of(player).Special.Where(s => s.Level > 0).ToList())
        {
            if (!data.Homes.Special.TryGetValue(piece.Id, out var info) || LevelOf(info, piece.Level) is not { } level) continue;
            var filled = Renew(Fill(piece, level, now), level, now);
            if (filled != piece) player = With(player, filled);
            messages.AddRange(Stocks(data, player, info, filled));
        }
        return (player, messages);
    }
}
