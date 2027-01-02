using System.Text.Json;

namespace Mint.Database;

/// <summary>Teleport unlocked state stored by Mint for a player.</summary>
public sealed record PlayerTeleport(string PointId, int Unlocked = 1);

/// <summary>Persistent identity, spawn and progression data used by the gate.</summary>
public sealed record PlayerProfile(
    ulong EntityId,
    ulong ObjId,
    string Transform,
    string Blueprint,
    bool TutorialSkipped = false,
    List<PlayerTeleport>? Teleports = null,
    int RoleLevel = 60,
    long RoleExp = 0,
    List<PlayerCharacter>? Characters = null,
    List<string>? Formation = null,
    string? ActiveCharacterId = null,
    List<PlayerFormation>? Formations = null,
    int ActiveFormation = 0,
    bool Sandbox = false,
    List<PlayerItem>? Items = null,
    List<PlayerFork>? Forks = null,
    uint NextItemSerial = 1,
    List<PlayerPurchase>? Purchases = null,
    List<PlayerQuest>? Quests = null,
    List<string>? CompletedQuests = null,
    string? TrackedQuest = null,
    List<string>? Collected = null,
    Dictionary<string, long>? Obtained = null,
    List<PlayerAchievement>? Achievements = null,
    PlayerDaily? Daily = null,
    List<PlayerMail>? Mails = null,
    int? Sex = null,
    string? Name = null,
    List<string>? FinishedGuides = null,
    string? Avatar = null,
    Dictionary<string, WorldFlag>? WorldFlags = null,
    string? Map = null,
    PlayerGacha? Gacha = null,
    PlayerLikeability? Likeability = null,
    PlayerQuickBar? QuickBar = null,
    PlayerEvents? Events = null,
    List<PlayerModule>? Modules = null);

/// <summary>What the account already took of the rewards that are claimed by hand (F-231).</summary>
/// <param name="Levels">Account levels whose reward was taken. Null: every level so far, paid when it was reached. Level 1 only counts with <paramref name="FirstLevel"/>.</param>
/// <param name="FirstLevel">The reward of level 1 was really taken: older versions noted it as taken without paying it (E-62).</param>
/// <param name="Path">Bit of each slot of the hunter's path.</param>
/// <param name="SignDays">Days of the sign-in event, the last one started at <paramref name="SignDay"/>.</param>
/// <param name="Signed">Bit of each sign-in day taken.</param>
/// <param name="Submitted">Tasks without renewal already handed in (guide and city).</param>
/// <param name="Chapters">Guide chapters whose reward was taken.</param>
/// <param name="Guides">Tutorials that already came up, finished or not (F-270).</param>
/// <param name="Songs">Songs won with records (F-271).</param>
/// <param name="LikedSongs">Songs of the radio marked by the player (F-271).</param>
/// <param name="SexChanged">UTC ticks of the last change of protagonist.</param>
/// <param name="Visions">Anomalies, advanced anomalies, comments, rewards and souls (F-273).</param>
public sealed record PlayerEvents(IReadOnlyList<int>? Levels = null, int Path = 0, int SignDays = 0, long SignDay = 0, int Signed = 0,
    IReadOnlyList<string>? Forks = null, IReadOnlyList<string>? Submitted = null, IReadOnlyList<int>? Chapters = null, PlayerPass? Pass = null,
    string? DiceSkin = null, IReadOnlyList<WornDecoration>? Decorations = null,
    IReadOnlyList<VehicleTuning>? Vehicles = null, PlayerTycoon? Tycoon = null, IReadOnlyList<PlayerStamina>? Staminas = null, PlayerTaxi? Taxi = null, PlayerOrders? Orders = null, PlayerFishing? Fishing = null,
    PlayerModuleLottery? Modules = null, PlayerHome? Home = null, PlayerMapView? MapView = null, PlayerNetFishing? NetFishing = null, PlayerStore? Store = null, PlayerRacing? Racing = null, PlayerClones? Clones = null, PlayerAbyss? Abyss = null,
    IReadOnlyList<int>? Seen = null, PlayerTeach? Teach = null, IReadOnlyList<string>? Guides = null, IReadOnlyList<string>? Songs = null, IReadOnlyList<string>? LikedSongs = null,
    PlayerVisions? Visions = null, bool FirstLevel = false, IReadOnlyList<PlayerDoll>? Claw = null, PlayerAppraisal? Appraisal = null, PlayerPukaland? Pukaland = null,
    PlayerPhone? Phone = null, PlayerCard? Card = null, IReadOnlyDictionary<string, int>? Dyes = null,
    PlayerGarage? Garage = null, float? DayTime = null, long SexChanged = 0)
{
    public static readonly PlayerEvents Empty = new();
}

/// <summary>Appraiser level, "world level" in the game files (F-314).</summary>
/// <param name="TrialsFrom">Account level of the first ascension trial that this account has to pass; 0 for accounts that went past it before Mint had trials.</param>
/// <param name="Reduced">The player lowered it by one.</param>
/// <param name="ChangedTicks">UTC ticks of the last change made by hand.</param>
public sealed record PlayerAppraisal(int TrialsFrom = 0, bool Reduced = false, long ChangedTicks = 0);

/// <summary>The amusement park (F-315).</summary>
/// <param name="Records">Best result of each game, and the tickets it has given on the day <see cref="PukalandRecord.Day"/>.</param>
/// <param name="Punches">Progress of each stamp of the album.</param>
/// <param name="Opened">The page of its event was opened.</param>
public sealed record PlayerPukaland(IReadOnlyList<PukalandRecord> Records, IReadOnlyDictionary<string, int> Punches, bool Opened = false,
    IReadOnlyDictionary<string, int>? MazeProps = null)
{
    public static readonly PlayerPukaland Empty = new([], new Dictionary<string, int>());
}
/// <param name="Grade">1 S, 2 A, 3 B, 4 C; 0 none.</param>
public sealed record PukalandRecord(string Game, long Day = 0, int Tickets = 0, bool Cleared = false, int Best = 0, int Grade = 0);

/// <remarks>PlayerEvents.Dyes: dye of each outfit, by "character/outfit".</remarks>
/// <summary>Wallpaper of the phone and the case of each character (F-321).</summary>
public sealed record PlayerPhone(IReadOnlyDictionary<string, string> Shells, string? Theme = null)
{
    public static readonly PlayerPhone Empty = new(new Dictionary<string, string>());
}

/// <summary>What the player chose for the profile besides the portrait; null is the default one (F-321).</summary>
/// <param name="Medals">One for each place of the card, "None" where there is none.</param>
public sealed record PlayerCard(string? Frame = null, string? Background = null, string? Title = null, IReadOnlyList<string>? Medals = null)
{
    public static readonly PlayerCard Empty = new();
}

/// <summary>A doll won in a claw machine (ClawMachineHistoryRecord).</summary>
public sealed record PlayerDoll(string ItemId, long Ticks);

/// <summary>A row of VisionDataRec: 1 locked, 2 waits for its day, 3 active, 4 completed.</summary>
public sealed record PlayerVision(string Id, int State, long Ticks);
/// <summary>A row of VisionCategoryDataRec: 1 without comment, 2 with a chosen comment.</summary>
public sealed record PlayerVisionCategory(string Id, int State, int Comment, long Ticks);
/// <summary>A row of VisionDifficultyAwardRec: 0 not reached, 1 can be taken, 2 taken.</summary>
public sealed record PlayerVisionAward(string Id, int State);
/// <summary>A row of AdvVisionDataRec: 1 locked, 2 can be tried, 3 not cleared, 4 cleared.</summary>
public sealed record PlayerAdvVision(string Id, int State, int First, long Best, string Text);
/// <summary>A soul left by a completed anomaly; it waits until the client asks for it.</summary>
public sealed record PlayerVisionSoul(string Id, bool Claimed, long Ticks);
/// <summary>Everything the anomaly system saves (F-273). Missing rows are worked out from the game tables.</summary>
public sealed record PlayerVisions(IReadOnlyList<PlayerVision> Rows, IReadOnlyList<PlayerVisionCategory> Categories,
    IReadOnlyList<PlayerVisionAward> Awards, IReadOnlyList<PlayerAdvVision> Advanced, IReadOnlyList<PlayerVisionSoul>? Souls = null);
/// <summary>Lessons to try a character (F-263).</summary>
/// <param name="Finished">Lessons finished at least once.</param>
/// <param name="Claimed">Index of the last reward of the guide that was taken.</param>
/// <param name="Inside">Lesson where the player is, or empty.</param>
/// <param name="Trial">Team lent by it now.</param>
/// <param name="Map">Map to go back to (null: the city), and the place in it.</param>
/// <param name="Page">Event whose page the next lists belong to.</param>
/// <param name="Tried">Characters tried while that event runs.</param>
/// <param name="Paid">Those whose reward was given.</param>
public sealed record PlayerTeach(IReadOnlyList<string> Finished, int Claimed = 0, string Inside = "", string Trial = "", string? Map = null, string? Place = null,
    int Page = 0, IReadOnlyList<string>? Tried = null, IReadOnlyList<string>? Paid = null)
{
    public static readonly PlayerTeach Empty = new([]);
}
/// <summary>A pin that the player put on the map.</summary>
public sealed record MapMark(string Id, string Icon, string Text, string Level, double X, double Y, double Z, string Area, int Floor, string FloorArea);
/// <summary>Pins and hidden icons of the map (F-249).</summary>
public sealed record PlayerMapView(IReadOnlyList<MapMark> Marks, IReadOnlyList<string> Hidden, IReadOnlyList<string> HiddenTypes)
{
    public static readonly PlayerMapView Empty = new([], [], []);
}
/// <param name="At">Rotation (x, y, z, w), place and scale.</param>
/// <param name="Used">Item shown with it, such as a flower in a pot.</param>
/// <param name="Shelf">Figures on it, by position.</param>
public sealed record PlacedFurniture(string Room, string Item, IReadOnlyList<double> At, string Used = "", IReadOnlyDictionary<int, string>? Shelf = null);
/// <summary>One of the special pieces (SF_xxxx).</summary>
/// <param name="Met">What it asks for before it can be activated is done.</param>
/// <param name="Level">0 while it is not active.</param>
/// <param name="Progress">What the next level counts.</param>
/// <param name="Used">Rewards taken since <paramref name="Reset"/>.</param>
/// <param name="Stock">Cotton or oil stored until <paramref name="Since"/>.</param>
public sealed record SpecialPiece(string Id, bool Met = false, int Level = 0, long Progress = 0, int Used = 0, long Reset = 0, int Stock = 0, long Since = 0);
public sealed record PlayerGuest(string Room, string Character, int Index);
/// <summary>Houses and furniture (F-247).</summary>
/// <param name="Rooms">Decoration plan of each house, when it is not the first one.</param>
/// <param name="Collected">Furniture entered in the collection.</param>
/// <param name="Comfort">The highest comfort of all rooms together so far.</param>
public sealed record PlayerHome(IReadOnlyList<string> Houses, IReadOnlyList<string> Plans, IReadOnlyDictionary<string, string> Rooms, IReadOnlyList<PlacedFurniture> Placed,
    IReadOnlyList<string> Collected, IReadOnlyList<int> Awards, IReadOnlyList<SpecialPiece> Special, IReadOnlyList<PlayerGuest> Guests, string Display = "None", int Comfort = 0,
    IReadOnlyList<PlayerTank>? Tanks = null, float Controller = 0, IReadOnlyDictionary<string, int>? Motions = null, long CookDay = 0, int Cooked = 0, IReadOnlyDictionary<string, int>? CookedBy = null, IReadOnlyList<CampPlan>? Camps = null, bool Decorator = false)
{
    public static readonly PlayerHome Empty = new([], [], new Dictionary<string, string>(), [], [], [], [], []);
}
/// <summary>A layout saved for a camp (F-257).</summary>
/// <param name="Index">From 1 to 3.</param>
/// <param name="Name">What the player calls it, or empty.</param>
/// <param name="Pieces">Null: nothing was saved, it only has a name.</param>
public sealed record CampPlan(string Room, int Index, string Name = "", IReadOnlyList<PlacedFurniture>? Pieces = null);
/// <summary>Aquarium of a room (F-248).</summary>
/// <param name="Time">Hour until which the life of the fish is counted, in Unix seconds.</param>
/// <param name="Fish">Serials of its fish.</param>
/// <param name="Feed">1: it takes food from the bag by itself.</param>
/// <param name="Control">1: it uses the controller.</param>
public sealed record PlayerTank(string Room, string Item, IReadOnlyList<double> At, long Time, float Temperature, float Ph, IReadOnlyList<uint> Fish, int Style = 0, int Feed = 0, int Control = 0);
/// <summary>Shapes chosen for the custom lottery of modules, by quality (F-245).</summary>
public sealed record PlayerModuleLottery(IReadOnlyList<int> Purple, IReadOnlyList<int> Orange);
/// <param name="Weight">The heaviest, in grams.</param>
public sealed record PlayerCatch(string Fish, float Weight, long Time);
public sealed record PlayerFishRise(string Id, int Sold);
/// <summary>Fishing (F-243).</summary>
public sealed record PlayerFishing(IReadOnlyList<PlayerCatch> Book, IReadOnlyList<PlayerFishRise> Rises, IReadOnlyList<string> Awards, int Level = 1, int Exp = 0, long Day = 0, string Recommended = "None")
{
    public static readonly PlayerFishing Empty = new([], [], []);
}
public sealed record PlayerFishLeft(string Fish, int Amount);
/// <summary>Net fishing event (F-250): its turn, the days whose fish were added, the levels whose gift was taken and the fish that are left.</summary>
public sealed record PlayerNetFishing(IReadOnlyList<int> Claimed, IReadOnlyList<PlayerFishLeft> Left, long Turn = -1, int Level = 1, int Exp = 0, int Days = 0)
{
    public static readonly PlayerNetFishing Empty = new([], []);
}
/// <summary>A store and who and what works in it; an empty text is a free place.</summary>
public sealed record StoreBrand(string Id, string First = "", string Second = "", string Item = "");
public sealed record StoreFitment(string Brand, string Fitment, string Item);
/// <param name="Until">.NET ticks.</param>
/// <param name="Attended">1: it goes away once its time is over.</param>
public sealed record StoreEvent(string Brand, string Id, long Until, int Attended = 0);
public sealed record StoreAmount(string Item, double Amount);
/// <summary>What was sold since the money was last taken.</summary>
public sealed record StoreLog(double Income, double Talent, IReadOnlyDictionary<string, double> Sold, IReadOnlyDictionary<string, double> Used)
{
    public static readonly StoreLog Empty = new(0, 0, new Dictionary<string, double>(), new Dictionary<string, double>());
}
/// <summary>Own stores (F-251). Times are .NET ticks.</summary>
/// <param name="Stock">Materials in the store.</param>
/// <param name="Levels">Dishes that were unlocked.</param>
/// <param name="Sales">Units sold by "dish#level".</param>
/// <param name="Part">Fraction of the next unit of each dish.</param>
/// <param name="Order">Materials prepared to be stored: what the bag has and what is missing.</param>
/// <param name="Challenges">Challenges done of each level of the store run by hand.</param>
/// <param name="Stars">Bits of the rewards taken of each section.</param>
/// <param name="Guide">Counters of the guide.</param>
/// <param name="Changed">Pieces and dishes that the guide lists, by kind.</param>
/// <param name="Awards">Bits of the tasks taken of each chapter of the guide; -1 are the chapters themselves.</param>
public sealed record PlayerStore(IReadOnlyList<StoreBrand> Brands, IReadOnlyDictionary<string, double> Stock, IReadOnlyDictionary<string, int> Levels, IReadOnlyDictionary<string, long> Sales,
    IReadOnlyList<StoreFitment> Fitments, IReadOnlyList<StoreEvent> Events, IReadOnlyDictionary<string, double> Part, StoreLog Log, IReadOnlyList<StoreAmount> Ready, IReadOnlyList<StoreAmount> Missing,
    IReadOnlyDictionary<int, IReadOnlyList<int>> Challenges, IReadOnlyList<string> Online, IReadOnlyDictionary<int, int> Stars, IReadOnlyDictionary<string, long> Guide,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Changed, IReadOnlyDictionary<int, int> Awards, int Exp = 0, string Vane = "", long Income = 0, double Decimals = 0, long Collected = 0, long Started = 0,
    long Last = 0, bool Restock = false)
{
    public static readonly PlayerStore Empty = new([], new Dictionary<string, double>(), new Dictionary<string, int>(), new Dictionary<string, long>(), [], [], new Dictionary<string, double>(), StoreLog.Empty, [], [],
        new Dictionary<int, IReadOnlyList<int>>(), [], new Dictionary<int, int>(), new Dictionary<string, long>(), new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<int, int>());
}
/// <summary>What was achieved against a rival.</summary>
/// <param name="Best">Best time in seconds, also of a race that was lost; 0 without one.</param>
/// <param name="Stars">Bit of each star.</param>
public sealed record RacerResult(string Racer, bool Beaten, float Best, int Stars);
/// <summary>Races (F-252).</summary>
/// <param name="Awards">Bits of the star rewards taken of each team.</param>
public sealed record PlayerRacing(IReadOnlyList<RacerResult> Results, IReadOnlyDictionary<string, int> Awards)
{
    public static readonly PlayerRacing Empty = new([], new Dictionary<string, int>());
}
/// <summary>Dungeons and weekly bosses (F-253).</summary>
/// <param name="Inside">Dungeon where the player is, or empty.</param>
/// <param name="Beaten">Dungeons won at least once.</param>
/// <param name="Week">Start of the week of <paramref name="Taken"/>.</param>
/// <param name="Taken">Rewards taken that week, by kind of dungeon.</param>
/// <param name="Back">Where the player was before entering the haunted house.</param>
public sealed record PlayerClones(string Inside, IReadOnlyList<string> Beaten, long Week, IReadOnlyDictionary<string, int> Taken, string? Back = null)
{
    public static readonly PlayerClones Empty = new("", [], 0, new Dictionary<string, int>());
}
/// <param name="Slot">Place in the team.</param>
public sealed record PlayerAbyssMember(int Slot, string Character);
/// <param name="Card">Support card, or None.</param>
/// <param name="Half">1 first, 2 second.</param>
public sealed record PlayerAbyssTeam(IReadOnlyList<PlayerAbyssMember> Members, string Card, int Half);
/// <param name="Team">Last teams that entered.</param>
/// <param name="Pass">Teams of the result that is kept.</param>
/// <param name="Stars">Bit of each condition fulfilled in that result.</param>
public sealed record PlayerAbyssLevel(int Id, IReadOnlyList<PlayerAbyssTeam> Team, IReadOnlyList<PlayerAbyssTeam> Pass, int Stars);
/// <param name="Turn">Turn of the calendar; a season that comes back starts again.</param>
/// <param name="Taken">Bit of each prize of stars taken.</param>
public sealed record PlayerAbyssSeason(string Id, long Turn, int Points, int Taken, IReadOnlyList<PlayerAbyssLevel> Levels, IReadOnlyList<string> Cards);
/// <summary>Abyss (F-254).</summary>
/// <param name="Won">Levels won at any time, as season/level.</param>
/// <param name="AwardTime">When the last task of the beginner's event was handed in.</param>
/// <param name="Inside">The player is in the arena.</param>
public sealed record PlayerAbyss(IReadOnlyList<PlayerAbyssSeason> Seasons, IReadOnlyList<string> Won, long AwardTime = 0, bool Inside = false)
{
    public static readonly PlayerAbyss Empty = new([], []);
}
/// <param name="Journey">0 short, 1 long.</param>
public sealed record PlayerOrderPoint(string Point, string Order, int Journey, bool Done, bool Special);
/// <summary>Deliveries of the day (F-241).</summary>
public sealed record PlayerOrders(IReadOnlyList<PlayerOrderPoint> Points, long Day = 0, int Finished = 0)
{
    public static readonly PlayerOrders Empty = new([]);
}
/// <summary>Trips and stars as a taxi driver (F-239).</summary>
public sealed record PlayerTaxi(int Finished, double Rating);
/// <summary>Stamina of the city or of the domains (F-238).</summary>
/// <param name="Last">Unix seconds of the last point, or the start of the week that filled it.</param>
/// <param name="Bought">Times bought with currency since <paramref name="Day"/>.</param>
public sealed record PlayerStamina(string Name, int Value, int Max = 0, int Consumed = 0, int Back = 0, long Last = 0, long BackLast = 0, int Bought = 0, long Day = 0);
/// <summary>City tycoon (F-237).</summary>
/// <param name="Total">Fons that count for the level: twice what was earned. Spending does not lower it.</param>
/// <param name="Rank">Fons earned in the ranking period.</param>
/// <param name="Counts">What the tasks count that nothing else keeps, by name.</param>
/// <param name="Type">Plan that earns: 0 tycoon, 1 Pukaland (F-341).</param>
/// <param name="Training">Level of the Pukaland training.</param>
/// <param name="Awards">Awards of the ranking reached, and whether they were claimed.</param>
public sealed record PlayerTycoon(int Level = 1, long Total = 0, long Rank = 0, IReadOnlyDictionary<string, long>? Counts = null,
    int Type = 0, int PukalandLevel = 1, long PukalandTotal = 0, int Training = 0, IReadOnlyDictionary<string, bool>? Awards = null);
/// <summary>Workshop of one vehicle: parts fitted (null = factory), parts bought and parts chosen for an order not sent yet.</summary>
public sealed record VehicleTuning(string VehicleId, IReadOnlyList<string>? Fitted = null, IReadOnlyList<string>? Bought = null, IReadOnlyList<string>? Chosen = null,
    IReadOnlyList<string>? Peers = null, bool OpenRoof = false, VehicleWear? Wear = null, string? Plate = null, string? Number = null, uint Fish = 0);
/// <summary>Damage of a vehicle (F-332): endurance left in the parts that lost some, health left (null = whole), tires reported and broken special glass, one bit each.</summary>
public sealed record VehicleWear(IReadOnlyDictionary<string, float>? Parts = null, float? Health = null, IReadOnlyList<VehicleTire>? Tires = null, int Glass = 0);
public sealed record VehicleTire(int Wheel, bool Whole);
/// <summary>Vehicle on show and the two of the smart key (F-331).</summary>
public sealed record PlayerGarage(string Shown = "None", string Car = "None", string Bicycle = "None");
/// <summary>Decoration a character wears with one outfit.</summary>
public sealed record WornDecoration(string CharacterId, string Outfit, string Decoration, string? Emoji = null);
/// <summary>Combat pass of one season. <paramref name="Taken"/> are the levels whose free reward was taken.</summary>
public sealed record PlayerPass(string Season, int Level = 0, int Exp = 0, int WeekExp = 0, long Week = 0, IReadOnlyList<PassTaskState>? Tasks = null, IReadOnlyList<int>? Taken = null);
/// <param name="Period">Start of the day or week the progress belongs to; 0 without renewal.</param>
public sealed record PassTaskState(string Id, long Done, bool Submitted, long Period);

/// <summary>Quick bar: slot in use and what is on each one.</summary>
public sealed record PlayerQuickBar(int Slot, IReadOnlyList<QuickBarItem> Items)
{
    public static readonly PlayerQuickBar Empty = new(1, []);
}
public sealed record QuickBarItem(int Slot, string ItemId);

/// <summary>Affinity with the characters and phone chats.</summary>
/// <param name="GiftDay">Day of the gift counters.</param>
/// <param name="Day">Days of the game world seen so far, and its last known hour.</param>
/// <param name="Announced">Last sentence announced and not read yet.</param>
public sealed record PlayerLikeability(IReadOnlyList<LikeabilityRole>? Roles = null, IReadOnlyList<LikeabilityChat>? Chats = null,
    IReadOnlyList<LikeabilityPush>? Pending = null, IReadOnlyList<string>? Keepsakes = null, long GiftDay = 0, int Day = 0, int Hour = 0, string? Announced = null)
{
    public static readonly PlayerLikeability Empty = new();
}
/// <param name="Value">Points inside the level.</param>
/// <param name="Rewards">Bit of each level whose reward was taken.</param>
public sealed record LikeabilityRole(string RoleId, int Value, int Level, int Gifts = 0, int Rewards = 0);
/// <param name="Items">Sentences seen, the last one at the end.</param>
/// <param name="Flag">Mark in the phone, -1 without one.</param>
/// <param name="Closed">Finished: it leaves the list.</param>
public sealed record LikeabilityChat(string ChatId, IReadOnlyList<string> Items, bool Read = false, int Flag = -1, long Ticks = 0, bool Closed = false);
/// <summary>A sentence that waits: for a day of the game world, or for a real moment.</summary>
public sealed record LikeabilityPush(string ItemId, bool Notice, int Day = 0, long DueUnixSeconds = 0);

/// <summary>State of the lotteries. Boards of limited characters share one <see cref="GachaBoard"/> (pool), the permanent one has its own.</summary>
public sealed record PlayerGacha(
    IReadOnlyList<GachaBoard>? Boards = null,
    IReadOnlyList<GachaModule>? Modules = null,
    IReadOnlyList<GachaPull>? History = null,
    GachaForks? Forks = null)
{
    public static readonly PlayerGacha Empty = new();
}

/// <param name="SinceS">Rolls since the last S character.</param>
/// <param name="Tens">Ten-roll purchases made.</param>
/// <param name="Chosen">The S character chosen once in the permanent board.</param>
public sealed record GachaBoard(string Pool, string Cell = "0", bool Super = false, int SinceS = 0, int Total = 0, int Tens = 0,
    string? Chosen = null, GachaChase? Chase = null);

/// <summary>A chase in progress: rolls already used.</summary>
public sealed record GachaChase(string ChaseId, string ModuleId, int Rolled = 0);

/// <param name="Rolls">Rolls made in this board, for its gifts.</param>
/// <param name="Paid">Rolls of the last gift given.</param>
public sealed record GachaModule(string ModuleId, int Rolls = 0, int Paid = 0, bool Seen = false);

/// <summary>A line of the history: a dice roll, or a Fork if <paramref name="Fork"/>.</summary>
public sealed record GachaPull(bool Fork, string ItemId, int Dice, int Cell, IReadOnlyList<string> Items, string Pool, string Module, long Ticks);

/// <summary>Forks taken since the last A, S and promoted S, and the board the player chose.</summary>
public sealed record GachaForks(int SinceA = 0, int SinceS = 0, int SinceUp = 0, int Total = 0, string? Selected = null);

/// <param name="ResetUnixSeconds">When the flag stops counting; 0 = never.</param>
public sealed record WorldFlag(long ResetUnixSeconds, string? Detail = null);

/// <summary>An achievement with progress. <paramref name="AchievedTicks"/> is 0 until it is reached.</summary>
public sealed record PlayerAchievement(string Id, long Progress, long AchievedTicks = 0, bool Claimed = false, bool Repeated = false);

/// <summary>Daily tasks of the day that started at <paramref name="Day"/>; <paramref name="Rewards"/> has one bit per activity tier paid.</summary>
public sealed record PlayerDaily(long Day, int Activation = 0, int Rewards = 0, Dictionary<string, int>? Progress = null, List<string>? Claimed = null);

/// <summary>A mail of the game tables received by the account.</summary>
public sealed record PlayerMail(string MailId, long SentUnixSeconds, bool Read = false, bool Received = false, bool Starred = false, bool Deleted = false);

/// <summary>Units bought of a limited shop good in the period that started at <paramref name="PeriodStartUnixSeconds"/>.</summary>
public sealed record PlayerPurchase(string GoodsId, long Amount, long PeriodStartUnixSeconds);

/// <summary>A quest in progress: amount done of each objective id.</summary>
public sealed record PlayerQuest(string QuestId, Dictionary<string, int> Progress, long AcceptedUnixSeconds = 0);

/// <summary>A stack of materials or currency, or one fish with its weight (F-243).</summary>
/// <param name="Equipped">1 for the rod and the bait in use.</param>
public sealed record PlayerItem(string ItemId, long Amount, uint Serial, long ObtainedUnixSeconds = 0, float Weight = 0, bool Locked = false, int Equipped = 0, FishLife? Life = null);

/// <summary>How a fish is: food from 0 to 1 and health. <paramref name="Tank"/> is the aquarium where it swims, at <paramref name="At"/> (rotation, place and scale).</summary>
public sealed record FishLife(float Food, float Health, float MostHealth, string Tank = "None", IReadOnlyList<double>? At = null);

/// <summary>One owned weapon (Fork) and the character that carries it, if any.</summary>
public sealed record PlayerFork(string ForkId, uint Serial, string? CharacterId = null, int Level = 1,
    int Breakthrough = 0, int Star = 1, int Exp = 0, long ObtainedUnixSeconds = 0, bool Locked = false);

/// <summary>One attribute of a module and its value.</summary>
public sealed record ModuleAttribute(string Name, float Value);

/// <summary>One owned module (drive or cartridge) and where it is fitted (F-244).</summary>
/// <param name="Row">First cell on the board of <paramref name="CharacterId"/>; a cartridge has no cell.</param>
public sealed record PlayerModule(string ItemId, uint Serial, List<string> Base, List<ModuleAttribute> Random, int Level = 0, int Exp = 0,
    string? CharacterId = null, int Row = 0, int Column = 0, bool Locked = false, bool Discarded = false,
    List<ModuleAttribute>? Recast = null, long ObtainedUnixSeconds = 0);

/// <summary>What a new account starts with. Without one, new players get everything (sandbox).</summary>
public sealed record StarterKit(string CharacterId, string ForkId);

/// <summary>One saved team. <see cref="PlayerProfile.Formation"/> always mirrors the active one.</summary>
public sealed record PlayerFormation(string Name, List<string> Characters, bool Persistent = true);

/// <summary>One owned character and its progression, persisted per player.</summary>
public sealed record PlayerCharacter(
    string CharacterId,
    int Level = 60,
    long Exp = 0,
    int BreakthroughLevel = 0,
    int AwakenLevel = 0,
    long ObtainedUnixSeconds = 0,
    int SkillLevel = 10,
    Dictionary<string, int>? Abilities = null,
    List<int>? BreakthroughRewards = null,
    string? Outfit = null,
    string? Glide = null,
    float Energy = 0,
    List<int>? AwakenEffects = null)
{
    public const int EffectCount = 6;

    /// <summary>
    /// The six awakening effects by slot (F-298): the one chosen for each awakening level first, then those left, in order.
    /// Accounts without a saved choice have Effect1 at level 1, Effect2 at level 2... A level whose effect was removed has 0 (E-121).
    /// </summary>
    public IReadOnlyList<int> EffectSlots()
    {
        var used = new HashSet<int>();
        var chosen = (AwakenEffects ?? []).Where(e => e == 0 || e is >= 1 and <= EffectCount && used.Add(e)).Take(Math.Clamp(AwakenLevel, 0, EffectCount)).ToList();
        return [.. chosen.Concat(Enumerable.Range(1, EffectCount).Except(chosen)).Take(EffectCount)];
    }

    /// <summary>Same character with another awakening level; the effects already chosen stay in their slots.</summary>
    public PlayerCharacter WithAwakening(int level, IEnumerable<int>? slots = null) =>
        this with { AwakenLevel = level, AwakenEffects = (slots ?? EffectSlots()).Take(level).ToList() is { Count: > 0 } kept ? kept : null };

    /// <summary>City and passive abilities are learned: they start at 0 (F-251).</summary>
    public static bool IsCityAbility(string abilityId) => abilityId.StartsWith("City_Ability", StringComparison.OrdinalIgnoreCase);
    public static bool IsPassiveAbility(string abilityId) => abilityId.Contains("_Passive_", StringComparison.OrdinalIgnoreCase);
    /// <summary>Level of one ability; those of combat never raised keep <see cref="SkillLevel"/>.</summary>
    public int AbilityLevel(string abilityId) => Abilities is not null && Abilities.TryGetValue(abilityId, out int level) ? level
        : IsCityAbility(abilityId) || IsPassiveAbility(abilityId) ? 0 : SkillLevel;
}

/// <summary>
/// Small local JSON store for player identity. Writes are atomic and IDs are allocated once, then
/// reused for the same UID across server restarts.
/// </summary>
public sealed class PlayerDatabase
{
    private const int CurrentSchemaVersion = 3;
    public const int MaxFormationSize = 4;
    internal const ulong FirstEntityId = 100_000_000_000UL;
    private const ulong ObjIdMask = 0x0004_0000_0000_0000UL;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly object _sync = new();
    private readonly string _path;
    private readonly PlayerSqliteStore _store;
    private readonly string _defaultTransform;
    private readonly string _defaultBlueprint;
    private readonly bool _skipTutorialForNewPlayers;
    private readonly string _initialTeleportPoint;
    private readonly StarterKit? _starter;
    private StoreState _state;

    public PlayerDatabase(string defaultTransform, string defaultBlueprint, string? path = null,
        bool skipTutorialForNewPlayers = true, string initialTeleportPoint = "", StarterKit? starter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultTransform);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultBlueprint);
        _defaultTransform = defaultTransform;
        _defaultBlueprint = defaultBlueprint;
        _skipTutorialForNewPlayers = skipTutorialForNewPlayers;
        _initialTeleportPoint = initialTeleportPoint;
        _starter = starter;
        _path = ResolveDatabasePath(path, out string legacyPath);
        _store = new PlayerSqliteStore(_path);
        bool existed = File.Exists(_path);
        try
        {
            if (existed)
            {
                _state = ReadState();
            }
            else if (File.Exists(legacyPath))
            {
                _state = LoadLegacyJson(legacyPath);
                foreach (string uid in _state.Players.Keys.ToArray())
                    _state.Players[uid] = NormalizeFormation(_state.Players[uid]);
                _store.ImportAll(_state.Players, _state.NextEntityId);
                _state = ReadState();
            }
            else
            {
                _state = new StoreState();
                _store.EnsureSchema();
            }
        }
        catch
        {
            if (!existed) TryDeleteDatabase();
            throw;
        }
    }

    /// <summary>Idempotently unlocks a teleport for one player and durably persists the change.</summary>
    public PlayerProfile UnlockTeleport(string uid, string pointId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        ArgumentException.ThrowIfNullOrWhiteSpace(pointId);
        lock (_sync)
        {
            var player = GetOrCreatePlayer(uid);
            var teleports = (player.Teleports ?? []).ToList();
            var index = teleports.FindIndex(item => string.Equals(item.PointId, pointId, StringComparison.Ordinal));
            if (index >= 0 && teleports[index].Unlocked != 0)
                return player;
            if (index >= 0) teleports[index] = teleports[index] with { Unlocked = 1 };
            else teleports.Add(new PlayerTeleport(pointId));
            return Commit(uid, player, player with { Teleports = teleports });
        }
    }

    public string DatabasePath => _path;

    /// <summary>Accounts of this file, without creating any.</summary>
    public IReadOnlyList<KeyValuePair<string, PlayerProfile>> ListPlayers()
    {
        lock (_sync) return _state.Players.ToList();
    }

    public PlayerProfile? FindPlayer(string uid)
    {
        lock (_sync) return _state.Players.GetValueOrDefault(uid);
    }

    /// <summary>Removes an account after copying the whole file next to it. Returns the path of the copy.</summary>
    public string? DeletePlayer(string uid)
    {
        lock (_sync)
        {
            if (!_state.Players.TryGetValue(uid, out var player)) return null;
            string backup = $"{_path}.borrada-{DateTime.Now:yyyyMMdd-HHmmss-fff}.bak";
            try
            {
                _store.DeletePlayer(uid, backup);
                _state.Players.Remove(uid);
                return backup;
            }
            catch { _state.Players[uid] = player; throw; }
        }
    }

    /// <summary>
    /// Seeds the roster the first time (all <paramref name="defaultCharacterIds"/> at
    /// <paramref name="defaultLevel"/>, formation = first four) and repairs a formation that
    /// references characters the player no longer owns. Persists only when something changed.
    /// </summary>
    public PlayerProfile EnsureRoster(string uid, IReadOnlyList<string> defaultCharacterIds, int defaultLevel = 60,
        int defaultBreakthrough = 6, string? sandboxForkId = null)
    {
        ArgumentNullException.ThrowIfNull(defaultCharacterIds);
        lock (_sync)
        {
            var player = GetOrCreatePlayer(uid);
            var characters = (player.Characters ?? []).ToList();
            var changed = false;
            if (player.Sandbox && characters.Count == 0 && defaultCharacterIds.Count > 0)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                characters = defaultCharacterIds.Distinct(StringComparer.Ordinal)
                    .Select(id => new PlayerCharacter(id, defaultLevel, BreakthroughLevel: defaultBreakthrough, ObtainedUnixSeconds: now)).ToList();
                changed = true;
            }
            var owned = characters.Select(c => c.CharacterId).ToHashSet(StringComparer.Ordinal);
            var formation = (player.Formation ?? []).Where(owned.Contains).Distinct(StringComparer.Ordinal)
                .Take(MaxFormationSize).ToList();
            if (formation.Count == 0)
                formation = characters.Select(c => c.CharacterId).Take(MaxFormationSize).ToList();
            if (!formation.SequenceEqual(player.Formation ?? [])) changed = true;
            var active = player.ActiveCharacterId is { } a && formation.Contains(a) ? a : formation.FirstOrDefault();
            if (active != player.ActiveCharacterId) changed = true;
            // Teams were added after the single saved formation: start from it.
            var formations = player.Formations;
            int activeFormation = player.ActiveFormation;
            if (formations is not { Count: > 0 } || activeFormation < 0 || activeFormation >= formations.Count ||
                !formations[activeFormation].Characters.SequenceEqual(formation))
            {
                formations = formations is { Count: > 0 } ? [.. formations] : [new PlayerFormation("", formation)];
                activeFormation = Math.Clamp(activeFormation, 0, formations.Count - 1);
                formations[activeFormation] = formations[activeFormation] with { Characters = formation };
                changed = true;
            }
            var forks = (player.Forks ?? []).ToList();
            uint nextSerial = player.NextItemSerial;
            if (player.Sandbox && sandboxForkId is not null)
                foreach (var id in owned.Where(id => forks.All(f => f.CharacterId != id)).ToList())
                {
                    forks.Add(new PlayerFork(sandboxForkId, nextSerial++, id));
                    changed = true;
                }
            if (!changed) return player;
            return Commit(uid, player, player with
            {
                Forks = forks, NextItemSerial = nextSerial, Characters = characters, Formation = formation, ActiveCharacterId = active,
                Formations = formations, ActiveFormation = activeFormation
            });
        }
    }

    /// <summary>
    /// Replaces every team and the active index. Teams hold 0..4 owned, distinct characters; the active one
    /// cannot be empty. The controlled character is kept if it is still in the active team.
    /// </summary>
    public PlayerProfile SetFormations(string uid, IReadOnlyList<PlayerFormation> formations, int activeFormation)
    {
        ArgumentNullException.ThrowIfNull(formations);
        lock (_sync)
        {
            var player = GetOrCreatePlayer(uid);
            if (activeFormation < 0 || activeFormation >= formations.Count)
                throw new ArgumentException("The active formation does not exist.", nameof(activeFormation));
            var owned = (player.Characters ?? []).Select(c => c.CharacterId).ToHashSet(StringComparer.Ordinal);
            foreach (var formation in formations)
            {
                if (formation.Characters.Count > MaxFormationSize)
                    throw new ArgumentException($"A formation holds at most {MaxFormationSize} characters.", nameof(formations));
                if (formation.Characters.Distinct(StringComparer.Ordinal).Count() != formation.Characters.Count)
                    throw new ArgumentException("Formation has duplicated characters.", nameof(formations));
                if (formation.Characters.FirstOrDefault(id => !owned.Contains(id)) is { } missing)
                    throw new ArgumentException($"Character {missing} is not owned.", nameof(formations));
            }
            var party = formations[activeFormation].Characters.ToList();
            if (party.Count == 0)
                throw new ArgumentException("The active formation cannot be empty.", nameof(formations));
            var active = player.ActiveCharacterId is { } a && party.Contains(a) ? a : party[0];
            return Commit(uid, player, player with
            {
                Formations = formations.Select(f => f with { Characters = f.Characters.ToList() }).ToList(),
                ActiveFormation = activeFormation, Formation = party, ActiveCharacterId = active
            });
        }
    }

    /// <summary>Stores which formation member is currently controlled.</summary>
    public PlayerProfile SetActiveCharacter(string uid, string characterId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(characterId);
        lock (_sync)
        {
            var player = GetOrCreatePlayer(uid);
            if (!(player.Formation ?? []).Contains(characterId, StringComparer.Ordinal))
                throw new ArgumentException($"Character {characterId} is not in the formation.", nameof(characterId));
            if (player.ActiveCharacterId == characterId) return player;
            return Commit(uid, player, player with { ActiveCharacterId = characterId });
        }
    }

    /// <summary>Updates one owned character's progression (level, exp, breakthrough, awaken).</summary>
    public PlayerProfile UpdateCharacter(string uid, string characterId, Func<PlayerCharacter, PlayerCharacter> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_sync)
        {
            var player = GetOrCreatePlayer(uid);
            var characters = (player.Characters ?? []).ToList();
            var index = characters.FindIndex(c => c.CharacterId == characterId);
            if (index < 0) throw new ArgumentException($"Character {characterId} is not owned.", nameof(characterId));
            var updated = update(characters[index]) with { CharacterId = characterId };
            if (updated.Level <= 0) throw new ArgumentOutOfRangeException(nameof(update), "Level must be positive.");
            characters[index] = updated;
            return Commit(uid, player, player with { Characters = characters });
        }
    }

    /// <summary>Applies one change to a player and stores it, or keeps the previous state if it fails.</summary>
    /// <param name="canWait">Asked after the change. If true it is written within a second, together with the ones that follow.</param>
    public PlayerProfile Update(string uid, Func<PlayerProfile, PlayerProfile> change, Func<bool>? canWait = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_sync)
        {
            var player = GetOrCreatePlayer(uid);
            var updated = change(player);
            if (ReferenceEquals(updated, player)) return player;
            if (canWait?.Invoke() != true) return Commit(uid, player, updated);
            _state.Players[uid] = updated = NormalizeFormation(updated);
            if (_unsaved.Add(uid) && _unsaved.Count == 1) _ = Task.Delay(SaveDelay).ContinueWith(_ => SaveUnsaved(), TaskScheduler.Default);
            return updated;
        }
    }

    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1);
    private readonly HashSet<string> _unsaved = new(StringComparer.Ordinal);

    /// <summary>Writes the changes that were waiting.</summary>
    public void SaveUnsaved()
    {
        lock (_sync)
        {
            foreach (string uid in _unsaved.ToList())
            {
                try { if (_state.Players.TryGetValue(uid, out var player)) _store.SavePlayer(uid, player); }
                catch (Exception) // busy disk: another try in a second, or with the next change
                {
                    _ = Task.Delay(SaveDelay).ContinueWith(_ => SaveUnsaved(), TaskScheduler.Default);
                    return;
                }
                _unsaved.Remove(uid);
            }
        }
    }

    /// <summary>Saves only the place of the player: it changes all the time, so the rest of the account is not written again.</summary>
    public void SaveTransform(string uid, string transform)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transform);
        lock (_sync)
        {
            if (!_state.Players.TryGetValue(uid, out var player) || player.Transform == transform) return;
            _store.SaveTransform(uid, transform);
            _state.Players[uid] = player with { Transform = transform };
        }
    }

    /// <summary>The player goes to another map. Null is the city.</summary>
    public void SaveMap(string uid, string? map, string transform) => Update(uid, p => p with { Map = map, Transform = transform });

    private PlayerProfile Commit(string uid, PlayerProfile previous, PlayerProfile updated)
    {
        updated = NormalizeFormation(updated);
        _state.Players[uid] = updated;
        try { _store.SavePlayer(uid, updated); _unsaved.Remove(uid); return updated; }
        catch { _state.Players[uid] = previous; throw; }
    }

    /// <summary>
    /// True if the account has to choose its protagonist: it does not exist yet, or it was created before Mint asked.
    /// Sandbox accounts own both.
    /// </summary>
    public bool MustChooseRole(string uid)
    {
        lock (_sync) return _state.Players.TryGetValue(uid, out var player) ? player is { Sandbox: false, Sex: null } : _starter is not null;
    }

    /// <summary>Returns the existing player row or creates and durably stores a stable one.</summary>
    public PlayerProfile GetOrCreatePlayer(string uid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uid);
        if (uid.Length > 128)
            throw new ArgumentException("UID cannot exceed 128 characters.", nameof(uid));

        lock (_sync)
        {
            if (_state.Players.TryGetValue(uid, out var existing))
                return existing;

            var entityId = _state.NextEntityId;
            var nextEntityId = checked(entityId + 1);
            var teleports = _skipTutorialForNewPlayers && !string.IsNullOrWhiteSpace(_initialTeleportPoint)
                ? [new PlayerTeleport(_initialTeleportPoint)]
                : new List<PlayerTeleport>();
            var player = new PlayerProfile(entityId, entityId ^ ObjIdMask, _defaultTransform, _defaultBlueprint,
                _skipTutorialForNewPlayers, teleports, Sandbox: _starter is null);
            if (_starter is { } kit)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                player = player with
                {
                    RoleLevel = 1,
                    Characters = [new PlayerCharacter(kit.CharacterId, Level: 1, ObtainedUnixSeconds: now, SkillLevel: 1)],
                    Formation = [kit.CharacterId],
                    ActiveCharacterId = kit.CharacterId,
                    Formations = [new PlayerFormation("", [kit.CharacterId])],
                    Forks = [new PlayerFork(kit.ForkId, 1, kit.CharacterId, ObtainedUnixSeconds: now)],
                    NextItemSerial = 2,
                };
            }
            player = NormalizeFormation(player);
            _state.Players.Add(uid, player);
            _state.NextEntityId = nextEntityId;
            try
            {
                _store.InsertPlayer(uid, player, nextEntityId);
                return player;
            }
            catch
            {
                _state.Players.Remove(uid);
                _state.NextEntityId = entityId;
                throw;
            }
        }
    }

    private StoreState LoadLegacyJson(string legacyPath)
    {
        if (!File.Exists(legacyPath))
            return new StoreState();

        try
        {
            StoreState? read;
            using (var stream = File.OpenRead(legacyPath)) read = JsonSerializer.Deserialize<StoreState>(stream, JsonOptions);
            var state = read ?? throw new InvalidDataException("Player database is empty.");
            if (state.SchemaVersion is < 1 or > CurrentSchemaVersion)
                throw new InvalidDataException($"Unsupported player database schema version {state.SchemaVersion}.");
            if (state.NextEntityId < FirstEntityId || state.Players is null)
                throw new InvalidDataException("Player database has invalid identity data.");
            // Older Mint builds cannot read the new format: keep the original next to it, once.
            string backup = $"{legacyPath}.v{state.SchemaVersion}.bak";
            if (state.SchemaVersion < CurrentSchemaVersion && !File.Exists(backup)) File.Copy(legacyPath, backup);
            foreach (var uid in state.Players.Keys.ToArray())
            {
                var player = state.Players[uid];
                state.Players[uid] = player with
                {
                    TutorialSkipped = player.TutorialSkipped,
                    Teleports = player.Teleports ?? [],
                    RoleLevel = player.RoleLevel <= 0 ? 60 : player.RoleLevel,
                    Characters = player.Characters ?? [],
                    Formation = player.Formation ?? [],
                    Items = player.Items ?? [],
                    Forks = player.Forks ?? [],
                    NextItemSerial = Math.Max(1, player.NextItemSerial),
                    // Accounts from before v3 were given everything; they keep it.
                    Sandbox = player.Sandbox || state.SchemaVersion < 3
                };
            }
            // Older schemas: new progression fields get defaults above; the roster is seeded on next login.
            state.SchemaVersion = CurrentSchemaVersion;
            return state;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"Player database JSON is invalid: {legacyPath}", exception);
        }
    }

    private StoreState ReadState()
    {
        var (nextEntityId, players) = _store.LoadAll();
        var state = new StoreState { NextEntityId = nextEntityId };
        foreach (var (uid, player) in players) state.Players[uid] = NormalizeFormation(player);
        return state;
    }

    private static string ResolveDatabasePath(string? configuredPath, out string legacyPath)
    {
        string configured = Path.GetFullPath(configuredPath ?? GetDefaultPath());
        if (configured.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            legacyPath = configured;
            return Path.ChangeExtension(configured, ".db");
        }
        legacyPath = Path.ChangeExtension(configured, ".json");
        return configured;
    }

    private void TryDeleteDatabase()
    {
        foreach (string file in new[] { _path, _path + "-journal", _path + "-wal", _path + "-shm" })
        {
            try { if (File.Exists(file)) File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static PlayerProfile NormalizeFormation(PlayerProfile player)
    {
        var formations = player.Formations is { Count: > 0 }
            ? player.Formations.Select(f => f with { Characters = f.Characters ?? [] }).ToList()
            : player.Formation is { Count: > 0 } ? [new PlayerFormation("", player.Formation, true)] : [];
        int active = formations.Count > 0 ? Math.Clamp(player.ActiveFormation, 0, formations.Count - 1) : 0;
        var formation = formations.Count > 0 ? formations[active].Characters : [];
        return player with
        {
            Formations = formations, ActiveFormation = active, Formation = formation,
            Likeability = player.Likeability is { } phone
                ? phone with { Roles = phone.Roles ?? [], Chats = phone.Chats ?? [], Pending = phone.Pending ?? [], Keepsakes = phone.Keepsakes ?? [] } : null,
        };
    }

    private static string GetDefaultPath()
    {
        var configured = Environment.GetEnvironmentVariable("MINT_PLAYER_DB");
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = AppContext.BaseDirectory;
        return Path.Combine(localAppData, "MintServer", "data", "players.db");
    }

    private sealed class StoreState
    {
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public ulong NextEntityId { get; set; } = FirstEntityId;
        public Dictionary<string, PlayerProfile> Players { get; set; } = new(StringComparer.Ordinal);
    }
}
