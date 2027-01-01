using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>One cell of a board. <paramref name="First"/> marks the cell from which the piece is placed, <paramref name="New"/> the piece just placed.</summary>
/// <param name="State">-1 blocked, 0 empty, 1 taken.</param>
internal readonly record struct ModuleSlot(int State, string Id = "None", uint Serial = 0, bool First = false, int Row = 0, int Column = 0, int New = 0, uint Solt = ModuleSystem.Solt);
/// <summary>Board and cartridge of a character.</summary>
internal sealed record ModuleGrid(ModuleSlot[][] Rows, ModuleSlot Core);
/// <summary>A character item with the board that it had at that moment.</summary>
internal sealed record BoardedCharacter(PlayerCharacter Character, ModuleGrid Grid);

/// <summary>
/// Modules (F-245): boards, upgrades, lotteries and recast. Rules and prices were read in the game itself, which keeps
/// the code of the server; formats and order come from the captures of 26 and 27/12.
/// </summary>
internal static class ModuleSystem
{
    public const int GroupFn = 641, ClearFn = 642, CoreToOtherFn = 643, CoreReplaceFn = 644, EraseFn = 645, ToOtherFn = 646, EraseCoreFn = 647, InlayFn = 648,
        InlayCoreFn = 649, OneKeyFn = 650, DiscardFn = 651, LockFn = 652, CustomFn = 653, RandomFn = 654, AllLevelsFn = 655, MessageFn = 656, StrengthenFn = 657;
    const int StrengthenedFn = 287, DrawnFn = 288, AllLevelsReplyFn = 289, ReplyFn = 290, GroupReplyFn = 7;
    // ENotifyItemType
    const int BoardNotice = 25, OwnerNotice = 26, LevelNotice = 27, ExpNotice = 28, CoreNotice = 29, LockNotice = 30, RandomNotice = 40, DiscardNotice = 46, RecastNotice = 75;
    const int StrengthenReason = 2011, TicketReason = 2027, DrawnReason = 51, ReturnReason = 96, RecastReason = 2117;
    /// <summary>UniqueId.solt of the modules (1 characters, 2 Forks, 3 stacks).</summary>
    public const uint Solt = 4;
    const int CharacterSolt = 1, MaxList = 256;

    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    // ---- Values ----------------------------------------------------------------------------------------------------

    /// <summary>One of the random attributes opens every five levels.</summary>
    public static int OpenAttributes(ModuleInfo info, int level) => Math.Min(level / EquipmentTables.LevelsPerAttribute, info.RandomCount);

    /// <summary>
    /// Value of each random attribute for one cell of a blue piece. The game has no table for it: these fit the 24 values
    /// of the six official blue modules. The other qualities are deduced from the base attributes (F-245).
    /// </summary>
    static readonly (string Name, float Unit, bool Whole)[] RandomUnits =
    [
        ("AtkAdd", 4.8f, true), ("DefAdd", 4.8f, true), ("HPMaxAdd", 60, true), ("AtkUp", 0.0075f, false), ("HPMaxUp", 0.0075f, false), ("DefUp", 0.0105f, false),
        ("CritBase", 0.006f, false), ("CritDamageBase", 0.012f, false), ("DamageUpGeneralBase", 0.006f, false), ("MagBase", 3.6f, true), ("UnbalIntensityBase", 3.6f, true),
    ];
    const int CoreCells = 10;

    static ModuleAttribute Attribute((string Name, float Unit, bool Whole) kind, ModuleInfo info)
    {
        double value = (double)kind.Unit * (info.Core ? CoreCells : info.Cells.Count) * Quality(info) switch { 3 => 4 / 3.0, 4 => 5 / 3.0, _ => 1 };
        return new ModuleAttribute(kind.Name, (float)(kind.Whole ? Math.Round(value) : Math.Round(value, 6)));
    }

    /// <summary>EItemQuality of a module.</summary>
    static int Quality(ModuleInfo info) => info.Quality switch { "ITEM_QUALITY_ORANGE" => 4, "ITEM_QUALITY_PURPLE" => 3, "ITEM_QUALITY_BLUE" => 2, _ => 0 };

    public static PlayerModule Create(EquipmentTables t, string id, uint serial, long now, Random random)
    {
        var info = t.Modules[id];
        // The cartridges of the tutorial always have attack.
        IReadOnlyList<string> main = info.BasePool.EndsWith("_Atk", StringComparison.OrdinalIgnoreCase) ? ["AtkUp"] : t.CoreAttributes(info.Quality);
        return new PlayerModule(info.Id, serial, info.Core ? [main[random.Next(main.Count)]] : ["AtkAdd", "HPMaxAdd"],
            [.. Draw(info, info.RandomCount, [], random)], ObtainedUnixSeconds: now);
    }

    /// <summary>Attributes drawn without repeating any of <paramref name="kept"/>.</summary>
    /// <summary>Before 0.1.27 modules were kept as common items, without attributes, and no request of the board knew them (E-26).
    /// Each one becomes a real module; the first keeps its serial, which is unique in the account.</summary>
    public static PlayerProfile Repair(GameDataManager data, PlayerProfile player, Random random)
    {
        var t = data.Equipment;
        if (player.Items?.Any(i => t.Modules.ContainsKey(i.ItemId)) != true) return player;
        var modules = (player.Modules ?? []).ToList();
        uint next = player.NextItemSerial;
        foreach (var item in player.Items.Where(i => t.Modules.ContainsKey(i.ItemId)))
            for (long i = 0; i < item.Amount; i++)
                modules.Add(Create(t, item.ItemId, i == 0 && modules.All(m => m.Serial != item.Serial) ? item.Serial : next++, item.ObtainedUnixSeconds, random));
        return player with { Items = [.. player.Items.Where(i => !t.Modules.ContainsKey(i.ItemId))], Modules = modules, NextItemSerial = next };
    }

    static IEnumerable<ModuleAttribute> Draw(ModuleInfo info, int count, IReadOnlyCollection<string> kept, Random random)
    {
        var pool = RandomUnits.Where(u => !kept.Contains(u.Name)).ToArray();
        random.Shuffle(pool);
        return pool.Take(count).Select(u => Attribute(u, info));
    }

    // ---- Boards ----------------------------------------------------------------------------------------------------

    public static IReadOnlyList<PlayerModule> Fitted(PlayerProfile? player, string characterId) =>
        player?.Modules?.Where(m => m.CharacterId == characterId).ToList() ?? [];

    /// <summary>Board of a character with these modules, or null if the game has none for it.</summary>
    public static ModuleGrid? Grid(EquipmentTables t, string characterId, IReadOnlyList<PlayerModule> modules, uint placed = 0)
    {
        if (t.Board(characterId) is not { } board) return null;
        var rows = board.Cells.Select((row, r) => row.Select((state, c) => new ModuleSlot(Math.Min(state, 0), Row: r, Column: c)).ToArray()).ToArray();
        var core = new ModuleSlot(0);
        foreach (var module in modules)
        {
            if (!t.Modules.TryGetValue(module.ItemId, out var info)) continue;
            if (info.Core) { core = new ModuleSlot(1, module.ItemId, module.Serial, New: module.Serial == placed ? 1 : 0); continue; }
            foreach (var (r, c) in info.Cells.Select(cell => (module.Row + cell.Row, module.Column + cell.Column)))
                if (r >= 0 && r < rows.Length && c >= 0 && c < rows[r].Length)
                {
                    bool first = r == module.Row && c == module.Column;
                    rows[r][c] = new ModuleSlot(1, module.ItemId, module.Serial, first, r, c, first && module.Serial == placed ? 1 : 0);
                }
        }
        return new ModuleGrid(rows, core);
    }

    /// <summary>FEquipmentSlotInfo inside a character item.</summary>
    static void WriteSlot(BitWriter w, ModuleSlot slot)
    {
        w.WriteInt32(slot.State);
        if (slot.Serial == 0) { w.WriteBit(true); w.WriteByte(0); } // NAME_None
        else RpcWriter.RawName(w, slot.Id);
        w.WriteUInt32(slot.Serial == 0 ? 0 : slot.Solt);
        w.WriteUInt32(slot.Serial);
        w.WriteBit(slot.First);
        w.WriteInt32(slot.Row);
        w.WriteInt32(slot.Column);
        w.WriteInt32(slot.New);
    }

    /// <summary>EquipmentSlots and EquipCoreSlots of a character item.</summary>
    public static void WriteGrid(BitWriter w, ModuleGrid? grid)
    {
        w.WriteUInt16((ushort)(grid?.Rows.Length ?? 0));
        foreach (var row in grid?.Rows ?? [])
        {
            w.WriteUInt16((ushort)row.Length);
            foreach (var slot in row) WriteSlot(w, slot);
        }
        w.WriteUInt16((ushort)(grid is null ? 0 : 1));
        if (grid is not null) WriteSlot(w, grid.Core);
    }

    /// <summary>FHTItemNetInfo of a module: header, one FEquipmentItemNetInfo and its attributes (8 official ones).</summary>
    /// <param name="solt">Only the checks against official items change it and the time.</param>
    public static void WriteItem(BitWriter w, PlayerModule module, uint characterSerial, uint solt = Solt, long? ticks = null)
    {
        RpcWriter.RawName(w, module.ItemId);
        w.WriteUInt32(solt);
        w.WriteUInt32(module.Serial);
        w.WriteUInt64(1);          // Amount
        w.WriteInt32(0);           // Durable
        w.WriteUInt64((ulong)(ticks ?? DateTimeOffset.FromUnixTimeSeconds(module.ObtainedUnixSeconds).UtcTicks));
        w.WriteUInt64(0);          // ExpireTime
        w.WriteUInt16(0);          // CharacterNetInfo
        w.WriteUInt16(0);          // ForkNetInfo
        w.WriteUInt16(1);          // EquipmentNetInfo
        w.WriteInt32(module.Level);
        w.WriteUInt32(characterSerial == 0 ? 0u : CharacterSolt);
        w.WriteUInt32(characterSerial);
        w.WriteInt32(module.Exp);
        w.WriteBit(module.Locked);
        w.WriteBit(module.Discarded);
        Attributes(module.Recast ?? []);
        w.WriteUInt16(0);          // FishNetInfo
        w.WriteUInt16((ushort)module.Base.Count);
        foreach (string name in module.Base) RpcWriter.RawName(w, name);
        Attributes(module.Random);
        w.WriteDouble(0);          // ShortcutUseTimer
        w.WriteUInt64(0);          // CanUseUtcTimeTicks
        w.WriteBit(false);         // bIsTemporary
        w.WriteInt32(0);           // IsEquiped
        w.WriteInt32(0);           // ExtraJsonData

        void Attributes(IReadOnlyList<ModuleAttribute> list)
        {
            w.WriteUInt16((ushort)list.Count);
            foreach (var a in list) { RpcWriter.RawName(w, a.Name); w.WriteUInt32(BitConverter.SingleToUInt32Bits(a.Value)); }
        }
    }

    // The values of notices 25 and 29 are written by the engine itself: 25 names every property, 29 only those of the item id.
    static byte[] String(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\0");
        return [.. BitConverter.GetBytes(bytes.Length), .. bytes];
    }
    static byte[] Property(string name, string type, byte[] value, byte flags = 0) =>
        [.. String(name), .. String(type), .. new byte[4], .. BitConverter.GetBytes(value.Length), flags, .. value];
    static byte[] IntProperty(string name, int value) => Property(name, "IntProperty", BitConverter.GetBytes(value));
    static byte[] NetId(ModuleSlot slot) =>
    [
        .. Property("solt", "UInt32Property", BitConverter.GetBytes(slot.Serial == 0 ? 0 : slot.Solt)),
        .. Property("serial", "UInt32Property", BitConverter.GetBytes(slot.Serial)), .. String("None"),
    ];

    internal static Wrapper BoardValue(ModuleGrid grid)
    {
        var bytes = new List<byte>(22_000);
        bytes.AddRange(BitConverter.GetBytes(grid.Rows.Length));
        foreach (var row in grid.Rows)
        {
            bytes.AddRange(BitConverter.GetBytes(row.Length));
            foreach (var slot in row)
            {
                byte[] id = NetId(slot);
                bytes.AddRange(IntProperty("State", slot.State));
                bytes.AddRange(Property("EquipmentID", "NameProperty", String(slot.Serial == 0 ? "None" : slot.Id)));
                bytes.AddRange(String("EquipNetID"));
                bytes.AddRange(String("StructProperty"));
                bytes.AddRange(BitConverter.GetBytes(1));
                bytes.AddRange(String("HTItemNetID"));
                bytes.AddRange(BitConverter.GetBytes(1));
                bytes.AddRange(String("/Script/HTGame"));
                bytes.AddRange(new byte[4]);
                bytes.AddRange(BitConverter.GetBytes(id.Length));
                bytes.Add(0);
                bytes.AddRange(id);
                bytes.AddRange(Property("bFirstStep", "BoolProperty", [], (byte)(slot.First ? 0x10 : 0)));
                bytes.AddRange(IntProperty("Row", slot.Row));
                bytes.AddRange(IntProperty("Column", slot.Column));
                bytes.AddRange(IntProperty("NEW", slot.New));
                bytes.AddRange(String("None"));
            }
        }
        return new Wrapper(36, [.. bytes], "FEquipmentStruct");
    }

    internal static Wrapper CoreValue(ModuleSlot slot) => new(36,
    [
        .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(slot.State), .. String(slot.Serial == 0 ? "None" : slot.Id), .. NetId(slot),
        (byte)(slot.First ? 1 : 0), .. BitConverter.GetBytes(slot.Row), .. BitConverter.GetBytes(slot.Column), .. BitConverter.GetBytes(slot.New),
    ], "FEquipmentSlotInfo");

    static Wrapper AttributesValue(IReadOnlyList<ModuleAttribute> list) => new(36,
        [.. BitConverter.GetBytes(list.Count), .. list.SelectMany(a => (byte[])[.. String(a.Name), .. BitConverter.GetBytes(a.Value)])], "FRandomModifyDataSaveStruct");

    /// <summary>A change of boards in progress: the modules of the account and what the client is told.</summary>
    sealed class Work(GameDataManager data, PlayerProfile player, Func<string, uint> serialOf)
    {
        public List<PlayerModule> Modules { get; } = [.. player.Modules ?? []];
        public List<Outgoing> Messages { get; } = [];
        EquipmentTables Tables => data.Equipment;

        public PlayerModule? Of(uint serial) => Modules.FirstOrDefault(m => m.Serial == serial);
        public ModuleInfo? Info(PlayerModule module) => Tables.Modules.GetValueOrDefault(module.ItemId);
        public IReadOnlyList<PlayerModule> On(string character) => [.. Modules.Where(m => m.CharacterId == character)];

        void Set(PlayerModule module) => Modules[Modules.FindIndex(m => m.Serial == module.Serial)] = module;

        /// <summary>Tells the client the board or the cartridge of a character, as it is now.</summary>
        public void Tell(string character, bool core, uint placed = 0)
        {
            if (Grid(Tables, character, On(character), placed) is not { } grid) return;
            var item = new BoardedCharacter(player.Characters!.First(c => c.CharacterId == character), grid);
            Messages.Add(core ? new ItemNotice(CoreNotice, item, CoreValue(grid.Core)) : new ItemNotice(BoardNotice, item, BoardValue(grid)));
        }

        /// <param name="tell">False when the caller tells the board once for several pieces.</param>
        public void Remove(PlayerModule module, bool tell = true)
        {
            string character = module.CharacterId!;
            var free = module with { CharacterId = null, Row = 0, Column = 0 };
            Set(free);
            Messages.Add(new ItemNotice(OwnerNotice, free, Wrapper.ItemId(0, 0)));
            if (tell) Tell(character, Info(module)!.Core);
        }

        public void Fit(PlayerModule module, string character, int row, int column)
        {
            var fitted = module with { CharacterId = character, Row = row, Column = column };
            Set(fitted);
            Tell(character, Info(module)!.Core, module.Serial);
            Messages.Add(new ItemNotice(OwnerNotice, fitted, Wrapper.ItemId(CharacterSolt, serialOf(character))));
        }

        /// <summary>Puts a piece on a board, and takes off what was in its cells. Null when done, or why not.</summary>
        public string? Inlay(uint serial, string character, int row, int column)
        {
            if (Of(serial) is not { } module || Info(module) is not { Core: false } info) return "unknown piece";
            if (Tables.Board(character) is not { } board) return $"{character} has no board";
            var cells = info.Cells.Select(c => (Row: row + c.Row, Column: column + c.Column)).ToHashSet();
            if (cells.Any(c => c.Row < 0 || c.Row >= board.Cells.Length || c.Column < 0 || c.Column >= board.Cells[c.Row].Length || board.Cells[c.Row][c.Column] < 0))
                return $"{module.ItemId} does not fit at {row},{column}";
            if (module.CharacterId is not null) Remove(module);
            foreach (var other in On(character).Where(m => Info(m) is { Core: false } i && i.Cells.Any(c => cells.Contains((m.Row + c.Row, m.Column + c.Column)))))
                Remove(other);
            Fit(Of(serial)!, character, row, column);
            return null;
        }

        /// <summary>Puts a cartridge, in exchange for the one there was.</summary>
        public string? InlayCore(uint serial, string character)
        {
            if (Of(serial) is not { } module || Info(module) is not { Core: true }) return "unknown cartridge";
            if (Tables.Board(character) is null) return $"{character} has no board";
            if (module.CharacterId == character) return "already fitted";
            if (module.CharacterId is not null) Remove(module);
            foreach (var old in On(character).Where(m => Info(m) is { Core: true })) Remove(old);
            Fit(Of(serial)!, character, 0, 0);
            return null;
        }

        /// <summary>Takes everything off, like the official server before it fits a whole board.</summary>
        public void Clear(string character)
        {
            var fitted = On(character);
            foreach (var module in fitted) Remove(module, tell: false);
            if (fitted.Any(m => Info(m) is { Core: false })) Tell(character, core: false);
            if (fitted.Any(m => Info(m) is { Core: true })) Tell(character, core: true);
        }

        public Outcome Done(string what, string? character) => new(player with { Modules = Modules }, what, Messages, character);
    }

    // ---- Requests --------------------------------------------------------------------------------------------------

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int function, RpcReader args,
        Func<uint, uint, string?> characterOf, Func<string, uint> serialOf, long now, Random random)
    {
        if (function is < GroupFn or > StrengthenFn) return null;
        var t = data.Equipment;
        // Lent characters are not in the account and their boards do not change.
        string? Character() => args.ItemId() is var id && characterOf(id.Solt, id.Serial) is { } name && player.Characters?.Any(c => c.CharacterId == name) == true ? name : null;
        uint Module() => args.ItemId() is var id && id.Solt == Solt ? id.Serial : 0;
        PlayerModule? Of(uint serial) => player.Modules?.FirstOrDefault(m => m.Serial == serial);
        var work = new Work(data, player, serialOf);
        var unknown = Outcome.Refuse("unknown character or module");
        switch (function)
        {
            case ClearFn:
            {
                if (Character() is not { } who) return unknown;
                if (work.On(who).Count == 0) return Outcome.Refuse("the board is empty");
                work.Clear(who);
                return work.Done($"{who}: board cleared", who);
            }
            case InlayFn or ToOtherFn:
            {
                string? who = Character();
                uint module = Module();
                int row = args.Int32(), column = args.Int32();
                if (who is null || Of(module) is not { } piece) return unknown;
                return work.Inlay(module, who, row, column) is { } why ? Outcome.Refuse(why) : work.Done($"{who}: {piece.ItemId} at {row},{column}", who);
            }
            case InlayCoreFn or CoreReplaceFn or CoreToOtherFn:
            {
                string? who = Character();
                uint module = Module();
                if (who is null || Of(module) is not { } core) return unknown;
                return work.InlayCore(module, who) is { } why ? Outcome.Refuse(why) : work.Done($"{who}: cartridge {core.ItemId}", who);
            }
            case EraseFn or EraseCoreFn:
            {
                string? who = Character();
                if (who is null || Of(Module()) is not { } piece || piece.CharacterId != who || work.Info(piece)?.Core != (function == EraseCoreFn)) return unknown;
                work.Remove(piece);
                return work.Done($"{who}: {piece.ItemId} taken off", who);
            }
            case OneKeyFn:
            {
                string? who = Character();
                var places = new List<(uint Serial, int Row, int Column)>();
                if (args.Bool())
                    for (int count = Count(args); count > 0; count--)
                    {
                        Need(args, 128);
                        uint solt = args.Raw.ReadUInt32(), serial = args.Raw.ReadUInt32();
                        places.Add((solt == Solt ? serial : 0, args.Raw.ReadInt32(), args.Raw.ReadInt32()));
                    }
                uint core = Module();
                if (who is null || places.Count == 0 && core == 0) return unknown;
                work.Clear(who);
                foreach (var (serial, row, column) in places)
                    if (work.Inlay(serial, who, row, column) is { } why) return Outcome.Refuse(why);
                if (work.On(who).Count != places.Count) return Outcome.Refuse("pieces on top of each other");
                if (core != 0 && work.InlayCore(core, who) is { } no) return Outcome.Refuse(no);
                return work.Done($"{who}: whole board, {places.Count} pieces", who);
            }
            case LockFn or DiscardFn:
            {
                uint serial = Module();
                bool on = args.Bool();
                if (Of(serial) is not { } module) return unknown;
                var changed = function == LockFn ? module with { Locked = on } : module with { Discarded = on };
                return new Outcome(With(player, changed), $"{module.ItemId} {(function == LockFn ? "locked" : "discarded")}: {on}",
                    [new ItemNotice(function == LockFn ? LockNotice : DiscardNotice, changed, Wrapper.Bool(on))]);
            }
            case StrengthenFn:
            {
                uint serial = Module();
                return Of(serial) is { } module ? Strengthen(data, player, module, args.Materials(wide: false)) : unknown;
            }
            case AllLevelsFn: return StrengthenAll(data, player, args);
            case RandomFn or CustomFn:
            {
                int count = args.Int32(), quality = args.Enum(3);
                return Lottery(data, player, count, quality, function == CustomFn, now, random);
            }
            case GroupFn:
            {
                int quality = args.Enum(3);
                var shapes = new List<int>();
                if (args.Bool())
                    for (int left = Count(args); left > 0; left--) { Need(args, 7); shapes.Add((int)args.Raw.ReadBits(7)); }
                if (quality is not (3 or 4) || shapes.Count != EquipmentTables.LotteryShapes || shapes.Any(s => s is < 0 or >= 100)) return Outcome.Refuse("lottery shapes");
                var groups = Groups(player);
                var after = player with { Events = EventSystem.Of(player) with { Modules = quality == 3 ? groups with { Purple = shapes } : groups with { Orange = shapes } } };
                return new Outcome(after, $"lottery shapes of quality {quality}: {string.Join(",", shapes)}", [GroupMessage(after)]);
            }
            case MessageFn:
            {
                int type = args.Enum(2);
                return Recast(t, player, type, GachaSystem.Values(args), random);
            }
            default: return null;
        }
    }

    // ---- Orders of the GM tool -------------------------------------------------------------------------------------

    const int GiftReason = 86;

    /// <summary>A new module with the attributes that are wanted, as far as the game gives them to its kind.</summary>
    static PlayerModule CreateFor(EquipmentTables t, string id, uint serial, long now, Random random, IReadOnlyList<string> main, IReadOnlyList<string> wanted, int level)
    {
        var info = t.Modules[id];
        var module = Create(t, id, serial, now, random);
        var core = t.CoreAttributes(info.Quality);
        if (info.Core && main.Select(m => core.FirstOrDefault(c => Same(c, m))).FirstOrDefault(c => c is not null) is { } best) module = module with { Base = [best] };
        var pool = RandomUnits.ToArray();
        random.Shuffle(pool);
        int Rank(string name) => wanted.TakeWhile(w => !Same(w, name)).Count();
        return module with { Random = [.. pool.OrderBy(u => Rank(u.Name)).Take(info.RandomCount).Select(u => Attribute(u, info))], Level = Math.Min(level, info.MaxLevel) };
    }

    static List<Outgoing> LevelNotices(PlayerModule module) =>
        [new ItemNotice(LevelNotice, module, Wrapper.Int32(module.Level)), new ItemNotice(ExpNotice, module, Wrapper.Int32(module.Exp))];

    /// <summary>GM: the whole board that the game recommends. Free modules of the account go first; the missing ones are made.</summary>
    public static Outcome FitGuide(GameDataManager data, PlayerProfile player, CharacterGuide guide, Func<string, uint> serialOf, long now, Random random)
    {
        var t = data.Equipment;
        string who = guide.CharacterId;
        if (t.Board(who) is null) return Outcome.Refuse("ese personaje no tiene consola");
        if (guide.Pieces.Select(p => p.Id).Append(guide.Core).FirstOrDefault(id => !t.Modules.ContainsKey(id)) is { } unknown) return Outcome.Refuse($"el módulo {unknown} no existe");
        var modules = (player.Modules ?? []).ToList();
        uint next = player.NextItemSerial;
        var used = new HashSet<uint>();
        var raised = new List<PlayerModule>();
        uint Take(string id, int level)
        {
            var mine = modules.Where(m => Same(m.ItemId, id) && !m.Discarded && !used.Contains(m.Serial) && (m.CharacterId is null || m.CharacterId == who))
                .OrderByDescending(m => m.Level).ThenByDescending(m => m.CharacterId == who).FirstOrDefault();
            if (mine is null) modules.Add(mine = CreateFor(t, id, next++, now, random, guide.CoreMain, guide.Attributes, level));
            else if (mine.Level < Math.Min(level, t.Modules[id].MaxLevel))
            {
                var better = mine with { Level = Math.Min(level, t.Modules[id].MaxLevel), Exp = 0 };
                modules[modules.IndexOf(mine)] = better;
                raised.Add(mine = better);
            }
            used.Add(mine.Serial);
            return mine.Serial;
        }
        var places = guide.Pieces.Select(p => (Serial: Take(p.Id, guide.ModuleLevel), p.Row, p.Column)).ToList();
        uint core = Take(guide.Core, guide.CoreLevel);
        var ready = player with { Modules = modules, NextItemSerial = next };
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, ready, GiftReason);
        messages.AddRange(raised.SelectMany(LevelNotices));

        var work = new Work(data, ready, serialOf);
        work.Clear(who);
        foreach (var (serial, row, column) in places)
            if (work.Inlay(serial, who, row, column) is { } why) return Outcome.Refuse(why);
        if (work.InlayCore(core, who) is { } no) return Outcome.Refuse(no);
        if (work.On(who).Count != places.Count + 1) return Outcome.Refuse("la consola recomendada no encaja");
        messages.AddRange(work.Messages);
        return new Outcome(ready with { Modules = work.Modules }, $"{who}: consola recomendada", messages, who);
    }

    /// <summary>GM: puts one owned module on a character. Without a cell, on the first free place where it fits.</summary>
    public static Outcome Fit(GameDataManager data, PlayerProfile player, string who, uint serial, int? row, int? column, Func<string, uint> serialOf)
    {
        var t = data.Equipment;
        if (player.Characters?.Any(c => c.CharacterId == who) != true) return Outcome.Refuse("la cuenta no tiene ese personaje");
        if (t.Board(who) is not { } board) return Outcome.Refuse("ese personaje no tiene consola");
        if (player.Modules?.FirstOrDefault(m => m.Serial == serial) is not { } module || !t.Modules.TryGetValue(module.ItemId, out var info)) return Outcome.Refuse("la cuenta no tiene ese módulo");
        var work = new Work(data, player, serialOf);
        if (info.Core)
        {
            if (module.CharacterId == who) return Outcome.Refuse("ya lleva ese cartucho");
            return work.InlayCore(serial, who) is { } no ? Outcome.Refuse(no) : work.Done($"{who}: cartucho {module.ItemId}", who);
        }
        if (row is null || column is null)
        {
            if (module.CharacterId == who) return Outcome.Refuse("ya lleva ese módulo");
            var grid = Grid(t, who, Fitted(player, who))!.Rows;
            bool Free(int r, int c) => info.Cells.All(x => r + x.Row >= 0 && r + x.Row < grid.Length && c + x.Column >= 0 && c + x.Column < grid[r + x.Row].Length && grid[r + x.Row][c + x.Column].State == 0);
            var place = Enumerable.Range(0, board.Cells.Length).SelectMany(r => Enumerable.Range(0, board.Cells[r].Length).Select(c => (Row: r, Column: c))).Where(p => Free(p.Row, p.Column)).Take(1).ToList();
            if (place.Count == 0) return Outcome.Refuse("no hay un hueco libre para esa pieza: quita alguna antes");
            (row, column) = place[0];
        }
        return work.Inlay(serial, who, row.Value, column.Value) is { } why ? Outcome.Refuse(why) : work.Done($"{who}: módulo {module.ItemId}", who);
    }

    /// <summary>GM: takes a module or cartridge off whoever wears it.</summary>
    public static Outcome TakeOff(GameDataManager data, PlayerProfile player, uint serial, Func<string, uint> serialOf)
    {
        var work = new Work(data, player, serialOf);
        if (work.Of(serial) is not { CharacterId: { } who } module || work.Info(module) is null) return Outcome.Refuse("ese módulo no está puesto");
        work.Remove(module);
        return work.Done($"{who}: {module.ItemId} quitado", who);
    }

    /// <summary>GM: takes everything off a character.</summary>
    public static Outcome Empty(GameDataManager data, PlayerProfile player, string who, Func<string, uint> serialOf)
    {
        var work = new Work(data, player, serialOf);
        if (work.On(who).Count == 0) return Outcome.Refuse("la consola ya está vacía");
        work.Clear(who);
        return work.Done($"{who}: consola vacía", who);
    }

    /// <summary>GM: sets the level of a module.</summary>
    public static Outcome SetLevel(GameDataManager data, PlayerProfile player, uint serial, int level)
    {
        if (player.Modules?.FirstOrDefault(m => m.Serial == serial) is not { } module || !data.Equipment.Modules.TryGetValue(module.ItemId, out var info)) return Outcome.Refuse("la cuenta no tiene ese módulo");
        if (level < 0 || level > info.MaxLevel) return Outcome.Refuse($"el nivel debe estar entre 0 y {info.MaxLevel}");
        if (module.Level == level) return Outcome.Refuse($"ya está en el nivel {level}");
        var updated = module with { Level = level, Exp = 0 };
        return new Outcome(With(player, updated), $"{module.ItemId}: nivel {module.Level} -> {level}", LevelNotices(updated), module.CharacterId);
    }

    static void Need(RpcReader args, int bits) { if (args.Left < bits) throw new InvalidDataException("RPC arguments are too short."); }
    static int Count(RpcReader args)
    {
        Need(args, 16);
        int count = args.Raw.ReadUInt16();
        return count <= MaxList ? count : throw new InvalidDataException($"{count} elements.");
    }

    static PlayerProfile With(PlayerProfile player, PlayerModule module) =>
        player with { Modules = [.. player.Modules!.Select(m => m.Serial == module.Serial ? module : m)] };

    static PlayerModuleLottery Groups(PlayerProfile player) => player.Events?.Modules ?? new PlayerModuleLottery([.. new int[EquipmentTables.LotteryShapes]], [.. new int[EquipmentTables.LotteryShapes]]);

    /// <summary>Client_SetCharacterLotteryGroup.</summary>
    static PlayerComponentRpc GroupMessage(PlayerProfile player) => new(PlayerComponent.Inventory, GroupReplyFn, w =>
    {
        foreach (var group in new[] { Groups(player).Purple, Groups(player).Orange })
        {
            w.Raw.WriteBit(true);
            w.Raw.WriteUInt16((ushort)group.Count);
            foreach (int shape in group) w.Raw.WriteBits((uint)shape, 7);
        }
    });

    /// <summary>The shapes that the player chose before, when entering the world.</summary>
    public static IReadOnlyList<Outgoing> Login(PlayerProfile player) => player.Events?.Modules is null ? [] : [GroupMessage(player)];

    static void RawId(BitWriter w, uint serial) { w.WriteUInt32(Solt); w.WriteUInt32(serial); }

    // ---- Upgrades --------------------------------------------------------------------------------------------------

    static long CardExp(GameDataManager data, string id) => data.Progression.Items.TryGetValue(id, out var info) ? info.Exp : 0;

    /// <summary>Experience over the last level comes back as cards, the biggest first.</summary>
    static List<RewardSystem.Reward> Refund(GameDataManager data, long exp)
    {
        var cards = new List<RewardSystem.Reward>();
        foreach (string id in EquipmentTables.ExpCards.OrderByDescending(id => CardExp(data, id)))
            if (CardExp(data, id) is > 0 and var each && exp / each is > 0 and var amount) { cards.Add(new(id, amount)); exp -= amount * each; }
        return cards;
    }

    static Outcome Strengthen(GameDataManager data, PlayerProfile player, PlayerModule module, List<((uint Solt, uint Serial) Id, long Amount)> materials)
    {
        var t = data.Equipment;
        if (!t.Modules.TryGetValue(module.ItemId, out var info)) return Outcome.Refuse($"{module.ItemId} has no upgrade data");
        if (module.Discarded || module.Level >= info.MaxLevel || materials.Count == 0) return Outcome.Refuse($"{module.ItemId} cannot be upgraded");
        long gained = 0;
        var cost = new List<ItemCost>();
        var used = new HashSet<uint>();
        foreach (var (id, amount) in materials)
        {
            if (id.Solt == Solt)
            {
                if (amount != 1 || !used.Add(id.Serial) || player.Modules!.FirstOrDefault(m => m.Serial == id.Serial) is not { Locked: false, CharacterId: null } fed ||
                    fed.Serial == module.Serial || !t.Modules.TryGetValue(fed.ItemId, out var food)) return Outcome.Refuse("materials");
                gained += (long)((t.Experience(food, 0, fed.Level) + fed.Exp) * EquipmentTables.FedExperience) + food.Exp;
                cost.AddRange(food.ExpCost);
            }
            else
            {
                var card = id.Solt == InventorySystem.StackSolt ? player.Items?.FirstOrDefault(i => i.Serial == id.Serial) : null;
                if (card is null || amount is < 1 or > 100_000 || !EquipmentTables.ExpCards.Contains(card.ItemId, StringComparer.OrdinalIgnoreCase)) return Outcome.Refuse("materials");
                gained += CardExp(data, card.ItemId) * amount;
                AddCard(data, cost, card.ItemId, amount);
            }
        }
        if (RewardSystem.Spend(player, ProgressionSystem.Merge(cost)) is not { } paid) return Outcome.Short(player, ProgressionSystem.Merge(cost), "not enough gold or materials");
        paid = paid with { Modules = [.. paid.Modules!.Where(m => !used.Contains(m.Serial))] };

        int level = module.Level;
        long exp = module.Exp + gained;
        while (level < info.MaxLevel && t.NeedExp.TryGetValue($"{info.StrengthPack}_{level + 1}", out int need) && exp >= need) { exp -= need; level++; }
        var back = level >= info.MaxLevel ? Refund(data, exp) : [];
        if (level >= info.MaxLevel) exp = 0;
        var updated = module with { Level = level, Exp = (int)exp };
        var messages = new List<Outgoing>
        {
            new StateRpc(StrengthenedFn, w => w.ItemId(Solt, module.Serial).Int32(module.Level).Int32(level).Int32(module.Exp).Int32((int)exp).Awards(Awards(back))),
        };
        ProgressionSystem.AddStacks(messages, player, paid, StrengthenReason);
        messages.Add(new ItemNotice(LevelNotice, updated with { Exp = module.Exp }, Wrapper.Int32(level)));
        messages.Add(new ItemNotice(ExpNotice, updated, Wrapper.Int32((int)exp)));
        var after = Return(data, With(paid, updated), back, messages);
        return new Outcome(after, $"{module.ItemId} level {module.Level} -> {level}", messages, module.CharacterId);
    }

    static List<(string, long)> Awards(IReadOnlyList<RewardSystem.Reward> rewards) => [.. rewards.Select(r => (r.ItemId, r.Amount))];

    static void AddCard(GameDataManager data, List<ItemCost> cost, string card, long amount)
    {
        cost.Add(new ItemCost(card, amount));
        cost.AddRange(data.Progression.Items[card].ExpCost.Select(c => c with { Amount = c.Amount * amount }));
    }

    static PlayerProfile Return(GameDataManager data, PlayerProfile player, IReadOnlyList<RewardSystem.Reward> cards, List<Outgoing> messages)
    {
        if (cards.Count == 0) return player;
        var after = RewardSystem.Apply(data, player, cards);
        ProgressionSystem.AddStacks(messages, player, after, ReturnReason);
        return after;
    }

    /// <summary>Several modules to the level that the player asked for each one, all of them or none.</summary>
    static Outcome StrengthenAll(GameDataManager data, PlayerProfile player, RpcReader args)
    {
        var t = data.Equipment;
        var asked = new List<(uint Serial, int Level, int Old)>();
        if (args.Bool())
            for (int count = Count(args); count > 0; count--)
            {
                Need(args, 128);
                uint solt = args.Raw.ReadUInt32(), serial = args.Raw.ReadUInt32();
                asked.Add((solt == Solt ? serial : 0, args.Raw.ReadInt32(), args.Raw.ReadInt32()));
            }
        if (asked.Count == 0 || asked.DistinctBy(a => a.Serial).Count() != asked.Count) return Outcome.Refuse("modules to upgrade");
        long missing = 0;
        var updated = new List<PlayerModule>();
        foreach (var (serial, level, _) in asked)
        {
            if (player.Modules?.FirstOrDefault(m => m.Serial == serial) is not { } module || !t.Modules.TryGetValue(module.ItemId, out var info) ||
                level <= module.Level || level > info.MaxLevel) return Outcome.Refuse($"module {serial} to level {level}");
            missing += t.Experience(info, module.Level, level) - module.Exp;
            updated.Add(module with { Level = level, Exp = 0 });
        }
        long left = missing;
        var cost = new List<ItemCost>();
        foreach (string id in EquipmentTables.ExpCards)
        {
            if (left <= 0) break;
            if (CardExp(data, id) is not (> 0 and var each)) continue;
            long owned = player.Items?.FirstOrDefault(i => Same(i.ItemId, id))?.Amount ?? 0, amount = Math.Min(owned, (left + each - 1) / each);
            if (amount == 0) continue;
            AddCard(data, cost, id, amount);
            left -= amount * each;
        }
        if (left > 0) return Outcome.Refuse($"{left} experience missing");
        if (cost.Count > 0 && RewardSystem.Spend(player, ProgressionSystem.Merge(cost)) is null) return Outcome.Poor("not enough gold");
        var paid = cost.Count > 0 ? RewardSystem.Spend(player, ProgressionSystem.Merge(cost))! : player;
        var back = Refund(data, -left);
        var messages = new List<Outgoing>
        {
            new StateRpc(AllLevelsReplyFn, w =>
            {
                w.Raw.WriteBit(true);
                w.Raw.WriteUInt16((ushort)asked.Count);
                foreach (var (serial, level, old) in asked) { RawId(w.Raw, serial); w.Raw.WriteInt32(level); w.Raw.WriteInt32(old); }
                w.Awards(Awards(back));
            }),
        };
        ProgressionSystem.AddStacks(messages, player, paid, StrengthenReason);
        var after = paid;
        foreach (var module in updated)
        {
            messages.Add(new ItemNotice(LevelNotice, module, Wrapper.Int32(module.Level)));
            messages.Add(new ItemNotice(ExpNotice, module, Wrapper.Int32(0)));
            after = With(after, module);
        }
        after = Return(data, after, back, messages);
        return new Outcome(after, $"{updated.Count} modules upgraded", messages, updated.FirstOrDefault(m => m.CharacterId is not null)?.CharacterId);
    }

    // ---- Lotteries -------------------------------------------------------------------------------------------------

    /// <summary>Counter of the modules drawn.</summary>
    public const string Rolled = "ModuleLottery";
    static Outcome Lottery(GameDataManager data, PlayerProfile player, int count, int quality, bool custom, long now, Random random)
    {
        var t = data.Equipment;
        if (count is not (1 or 10) || quality < (custom ? 3 : 2) || EquipmentTables.Ticket(quality) is not { } ticket) return Outcome.Refuse($"lottery of {count}, quality {quality}");
        int need = quality switch { 3 => EquipmentTables.PurpleRoleLevel, 4 => EquipmentTables.OrangeRoleLevel, _ => 0 };
        if (player.RoleLevel < need) return Outcome.Refuse($"needs account level {need}");
        long price = ticket.Amount;
        IReadOnlyList<int> group = quality == 3 ? Groups(player).Purple : Groups(player).Orange;
        if (custom)
        {
            if (group.Count == 0 || group.Any(s => ShapeName(s) is null)) return Outcome.Refuse("the shapes are not chosen");
            price = group.GroupBy(s => s).Sum(g => ((g.Count() - 1) * EquipmentTables.CustomRepeated + EquipmentTables.CustomCost) * g.Count());
        }
        if (RewardSystem.Spend(player, [new(ticket.Ticket, price * count)]) is not { } paid) return Outcome.Poor($"not enough {ticket.Ticket}");

        paid = TycoonSystem.Add(paid, Rolled, count);
        var drawn = new List<PlayerModule>();
        uint serial = paid.NextItemSerial;
        for (int i = 0; i < count; i++)
        {
            string shape = custom ? ShapeName(group[random.Next(group.Count)])! : Pick(t.Lottery, random);
            if (t.Modules.Values.FirstOrDefault(m => !m.Core && Quality(m) == quality && m.Shape == shape) is not { } info) return Outcome.Refuse($"no module {shape} of quality {quality}");
            drawn.Add(Create(t, info.Id, serial++, now, random));
        }
        var after = paid with { Modules = [.. paid.Modules ?? [], .. drawn], NextItemSerial = serial };
        var messages = new List<Outgoing>
        {
            new StateRpc(DrawnFn, w =>
            {
                w.Int32(count);
                w.Raw.WriteBit(true);
                w.Raw.WriteUInt16((ushort)drawn.Count);
                foreach (var module in drawn) WriteItem(w.Raw, module, 0);
            }),
        };
        ProgressionSystem.AddStacks(messages, player, paid, TicketReason);
        ProgressionSystem.AddStacks(messages, paid, after, DrawnReason, toast: true);
        if (QuestSystem.Report(data, after, "EQUIPMENT_LOTTERY", count, random) is { Player: { } reported } step) { after = reported; messages.AddRange(step.Messages); }
        return new Outcome(after, $"module lottery x{count}: {string.Join(", ", drawn.Select(m => m.ItemId))}", messages);
    }

    static string Pick(IReadOnlyList<(string Shape, int Weight)> list, Random random)
    {
        int pick = random.Next(list.Sum(l => l.Weight));
        foreach (var (shape, weight) in list) if ((pick -= weight) < 0) return shape;
        return list[^1].Shape;
    }

    /// <summary>EEquipmentGeometryType.</summary>
    static readonly string[] ShapeNames = ["", "One1", "Hen2", "Shu2", "Hen3", "Shu3", "Hen4", "Shu4", "ZhiJiao1", "ZhiJiao2", "ZhiJiao3", "ZhiJiao4", "Z1", "Z2", "Z3", "Z4"];
    static string? ShapeName(int shape) => shape > 0 && shape < ShapeNames.Length ? "EquipmentGeometry_" + ShapeNames[shape] : null;

    // ---- Recast ----------------------------------------------------------------------------------------------------

    static Outcome Recast(EquipmentTables t, PlayerProfile player, int type, IReadOnlyList<Wrapper> values, Random random)
    {
        if (values.Count != 2 || values[0] is not { Type: 38, Data.Length: 8 } id || BitConverter.ToUInt32(id.Data) != Solt ||
            player.Modules?.FirstOrDefault(m => m.Serial == BitConverter.ToUInt32(id.Data, 4)) is not { } module || !t.Modules.TryGetValue(module.ItemId, out var info))
            return Outcome.Refuse("module to recast");
        if (type == 1)
        {
            if (module.Recast is not { } drawn) return Outcome.Refuse("there is nothing to accept");
            bool accept = values[1].Number != 0;
            var chosen = module with { Random = accept ? drawn : module.Random, Recast = null };
            var told = new List<Outgoing>();
            if (accept) told.Add(new ItemNotice(RandomNotice, chosen, AttributesValue(chosen.Random)));
            told.Add(new ItemNotice(RecastNotice, chosen, AttributesValue([])));
            told.Add(new StateRpc(ReplyFn, w => w.Default().Wrappers(Wrapper.ItemId(Solt, module.Serial), Wrapper.Bool(accept))));
            return new Outcome(With(player, chosen), $"{module.ItemId} recast {(accept ? "accepted" : "left")}", told, accept ? module.CharacterId : null);
        }
        if (module.Discarded || module.Recast is not null || module.Level < EquipmentTables.RecastLevel) return Outcome.Refuse($"{module.ItemId} cannot be recast");
        byte[] raw = values[1].Data;
        int count = raw.Length >= 4 ? BitConverter.ToInt32(raw) : 0;
        if (count < 0 || raw.Length != 4 + count * 4) return Outcome.Refuse("locked attributes");
        var kept = Enumerable.Range(0, count).Select(i => BitConverter.ToInt32(raw, 4 + i * 4)).ToList();
        int open = OpenAttributes(info, module.Level), free = open - count;
        if (kept.Any(k => k < 0 || k >= open) || kept.Distinct().Count() != count || free <= 0) return Outcome.Refuse("locked attributes");
        if (RewardSystem.Spend(player, [new(EquipmentTables.RecastItem, EquipmentTables.RecastCost(free))]) is not { } paid) return Outcome.Refuse($"not enough {EquipmentTables.RecastItem}");
        var result = module.Random.ToList();
        var fresh = Redraw();
        foreach (int slot in Enumerable.Range(0, open).Where(i => !kept.Contains(i))) result[slot] = fresh.Dequeue();
        var updated = module with { Recast = result };
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, paid, RecastReason);
        messages.Add(new ItemNotice(RecastNotice, updated, AttributesValue(result)));
        return new Outcome(With(paid, updated), $"{module.ItemId} recast, {count} kept", messages);

        // The attributes must change: the game does not give the same ones again.
        Queue<ModuleAttribute> Redraw()
        {
            var fixedOnes = module.Random.Where((_, i) => kept.Contains(i) || i >= open).Select(a => a.Name).ToHashSet();
            var before = module.Random.Where((_, i) => !kept.Contains(i) && i < open).Select(a => a.Name).ToHashSet();
            var pool = RandomUnits.Where(u => !fixedOnes.Contains(u.Name)).ToArray();
            random.Shuffle(pool);
            return new Queue<ModuleAttribute>(pool.OrderBy(u => before.Contains(u.Name)).Select(u => Attribute(u, info)));
        }
    }
}
