using System.Text;
using System.Text.Json;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Offline check of outfits and vehicles against official messages: same bits for the same content.</summary>
internal static class AppearanceCheck
{
    public static bool Run(GameDataManager data, string capture, Action<string> log)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        using var json = JsonDocument.Parse(File.ReadAllText(capture));
        var official = json.RootElement;

        // Messages of the server.
        string Bits(StateRpc rpc)
        {
            var w = new BitWriter();
            rpc.Args(new RpcWriter(w));
            return $"{w.Position}:{Hex(w.ToRawBytes().AsSpan(0, (w.Position + 7) / 8))}";
        }
        var rows = official.GetProperty("equip").EnumerateArray().Select(r => (Function: r[0].GetInt32(), Bits: r[1].GetInt32(), Hex: r[2].GetString()!)).ToList();
        bool Seen(StateRpc rpc) => rows.Any(r => r.Function == rpc.Function && Bits(rpc) == $"{r.Bits}:{r.Hex[..((r.Bits + 7) / 8 * 2)]}");
        Expect(Seen(AppearanceSystem.Unlock("Fashion_Glide_all_3")), $"unlock {Bits(AppearanceSystem.Unlock("Fashion_Glide_all_3"))}");
        Expect(Seen(AppearanceSystem.Success), $"equipped {Bits(AppearanceSystem.Success)}");
        var unlocked = official.GetProperty("unlocked");
        string[] names = [.. unlocked[0].EnumerateArray().Select(n => n.GetString()!)];
        var property = new BitWriter();
        AppearanceSystem.WriteProperty(property, "UnlockAppearanceIds", names);
        Expect(ListValue(property) == unlocked[1].GetString(), "unlocked list");
        var header = new BitWriter();
        AppearanceSystem.WriteProperties(header, (ulong)official.GetProperty("header")[0].GetInt64(), []);
        int common = header.Position - 32; // all but the number of properties
        Expect(Same(header.ToRawBytes(), Convert.FromHexString(official.GetProperty("props")[1].GetString()!), common), "property list header");

        // The garage: read with the official values and written again.
        byte[] garage = Convert.FromHexString(official.GetProperty("garage").GetString()!);
        var (vehicles, shown) = ReadGarage(garage);
        Expect(vehicles.Count == 3 && VehicleSystem.Serialize(vehicles, shown).AsSpan().SequenceEqual(garage), $"garage with {vehicles.Count} vehicles is not the official one");
        foreach (var v in vehicles)
            Expect(data.Progression.VehicleModules.GetValueOrDefault(v.Id)?.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(v.Modules) == true, $"factory parts of {v.Id}");
        // Condition: same parts and order as the official ones, none above the maximum of the table.
        foreach (var v in vehicles)
        {
            var fresh = VehicleSystem.New(data, v.Id);
            Expect(fresh.Parts.Select(p => p.Part).SequenceEqual(v.Parts.Select(p => p.Part)), $"parts of {v.Id}");
            Expect(v.Health <= fresh.Health && v.Parts.Zip(fresh.Parts).All(p => p.First.Endurance <= p.Second.Endurance), $"condition of {v.Id} above the table: {v.Health}/{fresh.Health}");
        }
        // What the game asks before summoning (RVA 0x91A7C20), for every key and on what is really sent.
        foreach (var key in data.Progression.Vehicles.Values.Where(k => k.VehicleId.Length > 0 && k.KeyType is not ("EKUT_PWC" or "EKUT_Boat")))
        {
            var (sent, _) = ReadGarage(VehicleSystem.Serialize([VehicleSystem.New(data, key.VehicleId)], key.VehicleId));
            Expect(sent[0].Parts.Sum(p => p.Endurance) > 0 && sent[0].Health > 0, $"{key.VehicleId} cannot be summoned");
        }

        // Requests of the client, applied to an account that owns those outfits.
        string glideItem = data.Progression.Items.First(i => i.Value.AppearanceId?.Equals("Fashion_Glide_all_3", StringComparison.OrdinalIgnoreCase) == true).Key;
        string outfitItem = data.Progression.Items.First(i => i.Value.AppearanceId?.Equals("Fashion_1036_3", StringComparison.OrdinalIgnoreCase) == true).Key;
        var player = new PlayerProfile(1, 1, "0,0,0|0,0,0|1,1,1", "/Game/X.X_C")
        {
            Characters = [new PlayerCharacter("1036", 1), new PlayerCharacter("1019", 1)],
            Items = [new PlayerItem(glideItem, 1, 1), new PlayerItem(outfitItem, 1, 2)],
        };
        var bare = player with { Items = [] };
        (int Bits, byte[] Raw) Request(string character, string appearance)
        {
            var w = new BitWriter();
            w.WriteBit(true);
            w.WriteBits(1, 4); // equip
            new RpcWriter(w).Wrappers(Wrapper.Name(character), Wrapper.Name(appearance), Wrapper.Bool(false));
            return (w.Position, w.ToRawBytes());
        }
        Outcome Ask(PlayerProfile p, (int Bits, byte[] Raw) request) =>
            AppearanceSystem.Handle(data, p, 4, AppearanceSystem.RequestFn, new RpcReader(new BitReader(request.Raw), request.Bits))!;
        foreach (var (character, appearance, owned) in new[] { ("1036", "Fashion_1036_0", true), ("1036", "Fashion_1036_1", false), ("1019", "Fashion_Glide_all_3", true) })
        {
            var row = rows.FirstOrDefault(r => r.Function == AppearanceSystem.RequestFn && Request(character, appearance) is var (bits, raw) &&
                bits == r.Bits && Same(raw, Convert.FromHexString(r.Hex), bits));
            Expect(row.Hex is not null, $"no official request is equal to {character} {appearance}");
            // No item of the game gives Fashion_1036_1, so this account does not have it.
            if (row.Hex is not null) Expect(Ask(player, (row.Bits, Convert.FromHexString(row.Hex))).Player is not null == owned, $"official request {character} {appearance}");
        }
        var dressed = Ask(player, Request("1036", "Fashion_1036_3"));
        Expect(dressed.Player?.Characters![0].Outfit == "Fashion_1036_3" && dressed.Messages.OfType<PawnLook>().Single().Appearance == "Fashion_1036_3", "outfit not worn");
        Expect(dressed.Player is { } p1 && Ask(p1, Request("1036", "Fashion_1036_0")).Player?.Characters![0].Outfit is null, "outfit not taken off");
        Expect(Ask(bare, Request("1036", "Fashion_1036_3")).Player is null, "outfit worn without owning it");
        Expect(Ask(player, Request("1019", "Fashion_1036_3")).Player is null, "outfit of another character worn");
        Expect(Ask(player, Request("1019", "Fashion_Glide_all_3")).Player?.Characters![1].Glide is not null, "glider not used");

        // The default glider is the one of the game table, nobody gets another one as a gift, and the pawn does not name it (F-314).
        Expect(!AppearanceSystem.Unlocked(data, bare).Any() && names.Contains("Fashion_Glide_1075"), "a glider is unlocked without owning it");
        Expect(Ask(bare, Request("1019", "Fashion_Glide_1075")).Player is null, "glider worn without owning it");
        var gliding = Ask(player, Request("1019", "Fashion_Glide_all_3")).Player!;
        var basic = Ask(gliding, Request("1019", "Glide_all_Default"));
        Expect(basic.Player is { } p2 && p2.Characters![1].Glide is null && basic.Messages.OfType<PawnLook>().Single().Appearance == "Glide_all_Default", "back to the default glider");
        Expect(WorldServer.GlideOf(null).Length == 0 && WorldServer.GlideOf("Fashion_Glide_all_3") is [(AppearanceSystem.GlideHandle, _)], "glider of the pawn");
        Expect(AppearanceSystem.DefaultGlide("1019") == "Glide_all_Default" && AppearanceSystem.DefaultGlide("1070") == "Fashion_Glide_1070", "default gliders"); // the two rows with IsDefault

        // What a character wears is stored.
        string folder = Directory.CreateTempSubdirectory("mint-look-").FullName, file = Path.Combine(folder, "players.db");
        try
        {
            PlayerDatabase Open() => new("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", file, skipTutorialForNewPlayers: false, starter: RewardSystem.DefaultStarter);
            var db = Open();
            db.GetOrCreatePlayer("a");
            db.Update("a", x => x with { Characters = x.Characters!.Select(c => c with { Outfit = "Fashion_1051_7", Glide = "Fashion_Glide_all_3" }).ToList() });
            Expect(Open().FindPlayer("a")!.Characters!.All(c => c is { Outfit: "Fashion_1051_7", Glide: "Fashion_Glide_all_3" }), "outfit lost after reopening");
        }
        finally { Directory.Delete(folder, recursive: true); }

        // A message that needs several packets comes out whole.
        var block = ActorRpcPacket.Block(501, CharacterSystem.PlayerStateFunctionCount, w => AppearanceSystem.WriteProperties(w, 4,
            [("UnlockAppearanceIds", Enumerable.Range(0, 200).Select(i => $"Fashion_9999_{i}").ToList())]));
        var joined = new BitWriter();
        byte[] basis = new byte[20];
        int parts = ActorRpcPacket.Parts(block);
        for (int i = 0; i < parts; i++)
        {
            var piece = StatePiece(ActorRpcPacket.CreatePart(basis, i, 0, 0, 4, 1022 + i, block, i, 0, 50));
            Expect(piece is not null && piece.Value.First == (i == 0) && piece.Value.Last == (i == parts - 1), $"piece {i}");
            if (piece is { } p) joined.WriteBitsFrom(p.Bits.ToRawBytes(), p.Bits.Position);
        }
        Expect(parts > 1 && joined.Position == block.Position && Same(joined.ToRawBytes(), block.ToRawBytes(), block.Position), $"message of {parts} pieces");

        QuickBar(data, official.GetProperty("quick"), Expect);

        foreach (string failure in failures) log($"  {failure}");
        log($"{(failures.Count == 0 ? "PASS" : "FAIL")} outfits and vehicles against official messages: unlock, list, equip, storage, garage, quick bar, calling a vehicle and split messages");
        return failures.Count == 0;
    }

    /// <summary>Quick bar and vehicles (F-225, F-226), with the official messages and the requests of the player's log of 28/12.</summary>
    static void QuickBar(GameDataManager data, JsonElement official, Action<bool, string> expect)
    {
        (int Bits, byte[] Raw) Row(string name) => (official.GetProperty(name)[0].GetInt32(), Convert.FromHexString(official.GetProperty(name)[1].GetString()!));
        (int Bits, byte[] Raw) Written(Action<RpcWriter> args) { var w = new BitWriter(); args(new RpcWriter(w)); return (w.Position, w.ToRawBytes()); }
        void Equal(string name, Action<RpcWriter> args)
        {
            var (bits, raw) = Written(args);
            var wanted = Row(name);
            expect(bits == wanted.Bits && Same(raw, wanted.Raw, bits), $"{name}: {bits} bits {Hex(raw.AsSpan(0, (bits + 7) / 8))}, official {wanted.Bits} {Hex(wanted.Raw)}");
        }
        bool Holds(byte[] raw, int bits, byte[] part, int partBits)
        {
            bool Bit(byte[] b, int i) => (b[i / 8] >> (i % 8) & 1) != 0;
            return Enumerable.Range(0, bits - partBits + 1).Any(at => Enumerable.Range(0, partBits).All(i => Bit(raw, at + i) == Bit(part, i)));
        }
        double clock = 100;
        var ready = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        Outcome? Ask(PlayerProfile p, int function, string hex, int bits, int channel = 4) =>
            QuickBarSystem.Handle(data, p, channel, function, new RpcReader(new BitReader([.. Convert.FromHexString(hex), .. new byte[8]]), bits), clock, ready);
        Outcome? Send(PlayerProfile p, int function, Action<RpcWriter> args, int channel = 4) { var (bits, raw) = Written(args); return Ask(p, function, Convert.ToHexString(raw), bits, channel); }
        var player = new PlayerProfile(1, 1, "", "", Items: [new("vehicle015", 1, 30), new("vehicle010", 1, 31), new("MovablePlayer", 1, 32), new("Vehicle007", 1, 33)]);
        string Kept(PlayerProfile? p) => p?.QuickBar is { } b ? $"{b.Slot}:{string.Join(",", b.Items.Select(i => $"{i.Slot}{i.ItemId}"))}" : "none";

        // The bar.
        Equal("bar", QuickBarSystem.Bar(player with { QuickBar = new(4, [new(1, "MovablePlayer"), new(2, "Vehicle015"), new(3, "Vehicle007"), new(4, "vehicle010")]) }).Args);
        var empty = Written(QuickBarSystem.Bar(player).Args);
        expect(empty.Bits == 34 && Hex(empty.Raw.AsSpan(0, 5)) == "0300000000", $"empty bar {empty.Bits}");
        var set = Ask(player, QuickBarSystem.ChangeFn, "0300020000002C0000005895A1A58DB195C1C4D40000000000", 202);
        expect(Kept(set?.Player) == "1:1Vehicle015" && set!.Messages is [StateRpc { Function: QuickBarSystem.BarFn }], $"vehicle on the bar: {set?.Description}");
        player = set?.Player ?? player;
        var slot = Ask(player, QuickBarSystem.SlotFn, "03000000", 33);
        expect(Kept(slot?.Player) == "1:1Vehicle015", $"slot: {slot?.Description}");
        expect(Kept(Send(player, QuickBarSystem.ChangeFn, w => { w.Raw.WriteBit(true); w.Raw.WriteUInt16(2); w.Raw.WriteInt32(1); w.Raw.WriteBit(true); w.Raw.WriteBits(0, 8); w.Raw.WriteInt32(2); RpcWriter.RawName(w.Raw, "vehicle999"); })?.Player) == "1:", "empty slot and an item that is not owned");
        expect(Kept(Send(player, QuickBarSystem.AddFn, w => w.Name("vehicle010"))?.Player) == "1:1Vehicle015,2vehicle010", "added to a free slot");
        expect(QuickBarSystem.Bar(player with { Items = [] }) is var lost && Written(lost.Args).Bits == 34, "bar without the item");

        // Calling one: the official request and its three answers.
        var bike = player with { Items = [new("vehicle010", 1, BitConverter.ToUInt32(Shift(Row("use").Raw, 33, 32)))] };
        var solt = BitConverter.ToUInt32(Shift(Row("use").Raw, 1, 32));
        if (solt != InventorySystem.StackSolt) expect(Ask(bike, QuickBarSystem.ShortcutUseFn, Hex(Row("use").Raw), 275)?.Player is null, "item of another kind");
        Action<RpcWriter> Use(uint serial, string who) => w => w.ItemId(InventorySystem.StackSolt, serial).Int64(1).Wrappers(Wrapper.Name(who));
        var called = Send(bike, QuickBarSystem.ShortcutUseFn, Use(bike.Items![0].Serial, "1019"));
        expect(called?.Messages is [PlayerComponentRpc, PlayerComponentRpc, ItemNotice], $"call: {called?.Description}");
        if (called?.Messages is [PlayerComponentRpc bring, PlayerComponentRpc used, ItemNotice wait])
        {
            expect(bring is { Function: 4, Component.Name: "VehicleComponent" } && used is { Function: 9, Component.Name: "InventoryComponent" }, "functions of the call");
            Equal("spawn", bring.Args);
            Equal("used", used.Args);
            expect(wait.Type == 15 && wait.Item is CoolingItem { ReadyAt: 105 }, "wait of the key");
            var notice = Row("notice");
            var parameter = Written(w => w.Wrappers(Wrapper.Double(42193.15625)));
            expect(Holds(notice.Raw, notice.Bits, parameter.Raw, parameter.Bits), "parameter of the wait");
            var stack = new BitWriter();
            InventorySystem.WriteStackItemNetInfo(stack, bike.Items[0], 42193.15625);
            const int tail = 64 + 6 * 16 + 64 + 64 + 1 + 32 + 32;
            expect(Holds(notice.Raw, notice.Bits, Shift(stack.ToRawBytes(), stack.Position - tail, tail), tail), "item with its wait");
        }
        expect(Send(bike, QuickBarSystem.ShortcutUseFn, Use(bike.Items[0].Serial, "1019"))?.Player is null, "used twice in five seconds");
        clock = 105;
        expect(Send(bike, QuickBarSystem.ShortcutUseFn, Use(bike.Items[0].Serial, "1019"))?.Player is not null, "ready after five seconds");
        // From the bag, as the player did (serial 30).
        expect(Ask(player, QuickBarSystem.UseFn, "070000003C00000006000000000000000C0000007848000000280000008881A9890118", 275)?.Description == "vehicle vehicle015 called", "used from the bag");
        expect(Send(player, QuickBarSystem.UseFn, Use(32, "1051"))?.Player is null, "an item that is not a vehicle");

        // Kept when the account is opened again.
        string path = Path.Combine(Path.GetTempPath(), $"mint-quickbar-{Guid.NewGuid():N}.db");
        try
        {
            new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path).GetOrCreatePlayer("u");
            var db = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path);
            db.Update("u", p => p with { QuickBar = new(2, [new(1, "vehicle015"), new(3, "vehicle010")]) });
            expect(Kept(new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path).FindPlayer("u")) == "2:1vehicle015,3vehicle010", "quick bar after opening the account again");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); File.Delete(path); }

        // Every vehicle has a way to come.
        foreach (var key in data.Progression.Vehicles.Values.Where(v => v.VehicleId.Length > 0))
        {
            int wanted = key.KeyType is "EKUT_PWC" or "EKUT_Boat" ? 5 : key.SpawnNear ? 4 : 6;
            expect(key is { KeyType.Length: > 0, Cooldown: 5 } && QuickBarSystem.Bring(key).Function == wanted, $"{key.ItemId}: {key.KeyType}, {key.Cooldown} s");
        }
        Bought(data, player, expect);
        Photo(data, expect);
        Upkeep(data, player, expect);
        // The wear of its parts comes back equal.
        var wear = Row("wear");
        var worn = Ask(player, 8, Hex(wear.Raw), wear.Bits, QuickBarSystem.VehicleChannel);
        expect(worn?.Messages is [PlayerComponentRpc { Function: 6 }], "wear of a vehicle");
        if (worn?.Messages is [PlayerComponentRpc echo]) Equal("wearReply", echo.Args);
    }

    /// <summary>What is bought must reach the place where the client looks for it (E-22): decorations, dice and vehicle paint.</summary>
    static void Bought(GameDataManager data, PlayerProfile player, Action<bool, string> expect)
    {
        var t = data.Progression;
        expect(t.Decorations.Count > 0 && t.DiceSkins.Count > 1 && t.VehicleParts.Count > 1000 && t.VehiclePaints.Count > 40, "tables of decorations, dice or parts are empty");
        PlayerProfile With(PlayerProfile p, string id, long amount) => p with { Items = [.. (p.Items ?? []).Where(i => i.ItemId != id), new PlayerItem(id, amount, 900_000u + (uint)(p.Items?.Count ?? 0))] };
        var before = player with { Items = [], Events = null };

        var pendant = With(before, "Pendant_1", 1);
        var told = AppearanceSystem.AfterChange(data, before, new Outcome(pendant, "", []));
        expect(told.Messages.OfType<StateRpc>().Any(m => m.Function == AppearanceSystem.PropertiesFn), "the client is not told about a new decoration");
        expect(AppearanceSystem.Decorations(data, pendant).SequenceEqual(["Pendant_1"]), "decorations of the account");

        // Equip and unequip a decoration on the default outfit: notifies Decoration (3) and replicates FashionDyeData.DecorationIDs (handle 98) to the pawn.
        Outcome? EquipDec(PlayerProfile p, string ch, string outfit, string dec, bool on)
        {
            var bw = new BitWriter();
            bw.WriteBit(true);
            bw.WriteBits(6, 4); // DecorationRequest
            new RpcWriter(bw).Wrappers(Wrapper.Name(ch), Wrapper.Name(outfit), Wrapper.Name(dec), Wrapper.Bool(on));
            return AppearanceSystem.Handle(data, p, 4, AppearanceSystem.RequestFn, new RpcReader(new BitReader(bw.ToRawBytes()), bw.Position));
        }
        var withChar = pendant with { Characters = [new PlayerCharacter("1036", 1)] };
        var decOn = EquipDec(withChar, "1036", "Fashion_1036_0", "Pendant_1", true);
        expect(decOn?.Player is not null && decOn.Messages.OfType<PawnDecorations>().SingleOrDefault()?.Decorations.SequenceEqual(["Pendant_1"]) == true, $"decoration not replicated to pawn on equip ({decOn?.Description})");
        var decorationNotices = decOn?.Messages.OfType<ItemNotice>().ToList() ?? [];
        expect(decorationNotices.Count == 2 && decorationNotices[0].Type == 72 && decorationNotices[1].Type == 64,
            "decoration notice must send 72 (DecorationEquipData) then 64 (Decoration UI refresh)");
        expect(decorationNotices.Count == 2 && decorationNotices[0].Parameters is [var outfit0, var dec0, var on0] &&
            outfit0.Word == "Fashion_1036_0" && dec0.Word == "Pendant_1" && on0.Number != 0 &&
            decorationNotices[1].Parameters is [var outfit1, var dye1] && outfit1.Word == "Fashion_1036_0" && dye1.Number == -1,
            "decoration 72 parameters [outfit, decoration, on] and 64 refresh [outfit, -1]");
        expect(decorationNotices.All(n => n.Type is not (7 or 42)), "decoration must not use sync (7) nor appearance equip (42)");
        if (decOn?.Player is { } withDec)
        {
            Outcome? EmojiDec(PlayerProfile p, string ch, string outfit, string dec, string emoji)
            {
                var bw = new BitWriter();
                bw.WriteBit(true);
                bw.WriteBits(7, 4); // EmojiRequest
                new RpcWriter(bw).Wrappers(Wrapper.Name(ch), Wrapper.Name(outfit), Wrapper.Name(dec), Wrapper.Name(emoji));
                return AppearanceSystem.Handle(data, p, 4, AppearanceSystem.RequestFn, new RpcReader(new BitReader(bw.ToRawBytes()), bw.Position));
            }
            var emoji = EmojiDec(withDec, "1036", "Fashion_1036_0", "Pendant_1", "Emoji_Star");
            expect(emoji?.Player is not null && emoji.Messages.OfType<ItemNotice>().Select(n => n.Type).SequenceEqual([76, 64]), "decoration emoji must send 76 (emoji data) then 64 (UI refresh)");
            var decOff = EquipDec(withDec, "1036", "Fashion_1036_0", "Pendant_1", false);
            expect(decOff?.Player is not null && decOff.Messages.OfType<PawnDecorations>().SingleOrDefault()?.Decorations.Count == 0, $"decoration not cleared from pawn on unequip ({decOff?.Description})");
            var offNotices = decOff?.Messages.OfType<ItemNotice>().ToList() ?? [];
            expect(offNotices.Count == 2 && offNotices[0].Type == 72 && offNotices[0].Parameters is [_, _, var off] && off.Number == 0 && offNotices[1].Type == 64,
                "decoration unequip must send 72 off then 64 refresh");
        }

        var dice = With(before, "LotteryDiceSkin03", 1);
        expect(GachaSystem.OwnedSkins(data, dice).SequenceEqual(["LotteryDiceSkin", "LotteryDiceSkin03"]), "dice of the account");
        expect(AppearanceSystem.AfterChange(data, before, new Outcome(dice, "", [])).Messages.Count > 0, "the client is not told about new dice");

        // A paint: locked without its item, fitted with it, charged once, and other parts stay.
        var key = t.Vehicles.Values.First(v => v.VehicleId.Equals("Vehicle008", StringComparison.OrdinalIgnoreCase));
        var part = t.VehicleParts["V008_Decal_08"];
        expect(part.Needs is ["Fashion_vehicle_1010_V008"], "what unlocks the paint");
        var owner = With(With(before, key.ItemId, 1), part.FitCurrency, 1_000_000);
        Outcome? Shop(PlayerProfile p, int type, params Wrapper[] v) => VehicleSystem.Workshop(data, p, type, v, DateTimeOffset.UtcNow);
        var name = Wrapper.Name(key.VehicleId);
        var chosen = Shop(owner, 0, name, Wrapper.Name(part.Id), Wrapper.Bool(true))!.Player!;
        expect(VehicleSystem.Tuned(data, Shop(chosen, 5, name)!.Player!, key.VehicleId).Modules.Contains(part.Id) == false, "a locked paint was fitted");
        var fitted = Shop(With(chosen, "Fashion_vehicle_1010_V008", 1), 5, name)!;
        var garage = VehicleSystem.Tuned(data, fitted.Player!, key.VehicleId).Modules;
        expect(garage.Contains(part.Id) && garage.Count(m => t.VehicleParts[m].Type == part.Type) == 1, "the paint was not fitted");
        expect(fitted.Player!.Items!.First(i => i.ItemId == part.FitCurrency).Amount == 1_000_000 - part.FitPrice, "price of fitting the paint");
        expect(fitted.Messages is [StateRpc { Function: VehicleSystem.ListFn }, PlayerComponentRpc { Function: 6 }], "answer of the workshop");
        expect(Shop(before, 0, name, Wrapper.Name(part.Id), Wrapper.Bool(true))!.Player is null, "a vehicle of nobody was modified");

        // Garage (F-331): companions, by the permission of each bond; all that is chosen stays and travels in the list.
        Outcome Ask(PlayerProfile p, int type, params Wrapper[] v) => VehicleSystem.Garage(data, p, type, v)!;
        owner = owner with { Characters = [.. (owner.Characters ?? []).Where(c => c.CharacterId is not ("1019" or "1075")), .. new[] { "1019", "1075" }.Select(id => new PlayerCharacter(id))] };
        PlayerProfile Bond(PlayerProfile p, params string[] ids) => p with { Likeability = (p.Likeability ?? new PlayerLikeability()) with { Keepsakes = ids } };
        var rider = t.Companions.First(c => c.Vehicles.Contains(key.VehicleId) && owner.Characters!.Any(o => o.CharacterId == c.Character));
        Wrapper[] Seat(string who, int seat) => [name, Wrapper.Name(who), Wrapper.Int32(seat)];
        expect(t.Companions.Count > 30 && t.CompanionSeats["Vehicle054"] == 5 && t.CompanionSeats[key.VehicleId] == 1, "companion tables");
        expect(Ask(Bond(owner), 17, Seat(rider.Character, 0)).Player is null, "a companion without the bond");
        var friends = Bond(fitted.Player! with { Characters = owner.Characters }, rider.Keepsake);
        var seated = Ask(friends, 17, Seat(rider.Character, 0));
        expect(seated is { Player: not null, Messages: [PlayerComponentRpc { Function: 6 }] }, $"companion refused: {seated.Description}");
        expect(Ask(seated.Player!, 17, Seat(rider.Character, 0)).Player is null && Ask(friends, 17, Seat(rider.Character, 1)).Player is null, "same companion twice, or a seat that is not there");
        expect(Ask(friends, 17, Seat("9999", 0)).Player is null, "a companion that is not owned");
        var full = Ask(Ask(seated.Player!, 27, name, Wrapper.Bool(true)).Player!, 7, name).Player!;
        full = System.Text.Json.JsonSerializer.Deserialize<PlayerEvents>(System.Text.Json.JsonSerializer.Serialize(full.Events)) is { } kept ? full with { Events = kept } : full;
        var (ridden, _) = ReadGarage(VehicleSystem.Serialize([VehicleSystem.Tuned(data, full, key.VehicleId)], key.VehicleId));
        expect(ridden[0].Peer == rider.Character && ridden[0].OpenRoof && ridden[0].Modules.Contains(part.Id) && full.Events!.Garage!.Shown == key.VehicleId, "the garage is not kept");
        var repainted = Shop(With(Shop(full, 0, name, Wrapper.Name(part.Id), Wrapper.Bool(true))!.Player!, part.FitCurrency, 1_000_000), 5, name)!.Player!;
        expect(VehicleSystem.Tuned(data, repainted, key.VehicleId).Peer == rider.Character, "the workshop took the companion out");
        expect(VehicleSystem.Tuned(data, Ask(full, 17, Seat("None", 0)).Player!, key.VehicleId).Peer == "None", "the companion does not leave");
        var busKey = t.Vehicles.Values.First(v => v.VehicleId.Equals("Vehicle054", StringComparison.OrdinalIgnoreCase));
        var pair = t.Companions.Where(c => c.Vehicles.Contains("Vehicle054") && owner.Characters!.Any(o => o.CharacterId == c.Character)).Take(2).ToList();
        var bus = Bond(With(owner, busKey.ItemId, 1), [.. pair.Select(c => c.Keepsake)]);
        for (int i = 0; i < pair.Count; i++) bus = Ask(bus, 17, Wrapper.Name(busKey.VehicleId), Wrapper.Name(pair[i].Character), Wrapper.Int32(i * 2)).Player!;
        expect(pair.Count == 2 && ReadGarage(VehicleSystem.Serialize([VehicleSystem.Tuned(data, bus, busKey.VehicleId)], "None")).Item1[0] is { } van
            && van.Peer == pair[0].Character && van.Passengers!.SequenceEqual(["None", pair[1].Character]), "two companions in the van");
        expect(Ask(full, 18, name, Wrapper.Name("None")).Player!.Events!.Garage!.Car == key.VehicleId, "car of the smart key");

        // "Disable" (F-340): nothing on show, also after entering again; an account that never chose shows its first vehicle.
        var hidden = Ask(full, 7, Wrapper.Name("None"));
        expect(hidden is { Player: not null, Messages: [PlayerComponentRpc { Function: 6 }] }, $"the vehicle on show cannot be disabled: {hidden.Description}");
        var again = full with { Events = System.Text.Json.JsonSerializer.Deserialize<PlayerEvents>(System.Text.Json.JsonSerializer.Serialize(hidden.Player!.Events)) };
        expect(VehicleSystem.Shown(data, again) == "None" && VehicleSystem.Shown(data, Ask(again, 7, name).Player!) == key.VehicleId
            && VehicleSystem.Shown(data, owner) == VehicleSystem.Owned(data, owner)[0], "vehicle on show after disabling it");
        foreach (int type in new[] { 3, 4, 8, 9, 12, 15, 16, 24 }) expect(Ask(full, type, name).Player is not null, $"request {type} does nothing in the game, and was refused");

        // Every part of every vehicle with a key goes through the workshop: chosen, ordered, fitted alone in its place and kept. Boats ask with 1 and 6.
        int tried = 0;
        foreach (var of in t.VehicleParts.Values.Where(x => !x.Factory).GroupBy(x => x.VehicleId, StringComparer.OrdinalIgnoreCase))
        {
            if (t.Vehicles.Values.FirstOrDefault(v => v.VehicleId.Equals(of.Key, StringComparison.OrdinalIgnoreCase)) is not { } ride) continue;
            bool boat = ride.KeyType is "EKUT_PWC" or "EKUT_Boat";
            var start = With(before, ride.ItemId, 1);
            foreach (var piece in of)
            {
                if (piece.Needs is null) { expect(false, $"condition of {piece.Id} is not known"); continue; }
                var with = piece.Needs.Aggregate(start, (who, need) => With(who, need, 1));
                if (piece.Furniture is { } furniture)
                {
                    expect(data.Homes.Special[furniture.Id].Levels.Any(l => l.Level == furniture.Level), $"{furniture.Id} has no level {furniture.Level}");
                    PlayerProfile Level(int level) => with with { Events = (with.Events ?? PlayerEvents.Empty) with { Home = HomeSystem.Of(with) with { Special = [new SpecialPiece(furniture.Id, true, level)] } } };
                    var early = Shop(Level(furniture.Level - 1), 0, Wrapper.Name(ride.VehicleId), Wrapper.Name(piece.Id), Wrapper.Bool(true))!.Player!;
                    expect(!VehicleSystem.Tuned(data, Shop(early, 5, Wrapper.Name(ride.VehicleId))!.Player!, ride.VehicleId).Modules.Contains(piece.Id), $"{piece.Id} before its furniture is ready");
                    with = Level(furniture.Level);
                }
                foreach (string coin in new[] { piece.Currency, piece.FitCurrency }.Distinct(StringComparer.OrdinalIgnoreCase)) with = With(with, coin, 50_000_000);
                var picked = Shop(with, boat ? 1 : 0, Wrapper.Name(ride.VehicleId), Wrapper.Name(piece.Id), Wrapper.Bool(true));
                var done = picked?.Player is { } chooser ? Shop(chooser, boat ? 6 : 5, Wrapper.Name(ride.VehicleId)) : null;
                var now = done?.Player is { } modified ? VehicleSystem.Tuned(data, modified, ride.VehicleId).Modules : [];
                expect(now.Contains(piece.Id) && now.Count(m => t.VehicleParts[m].Type == piece.Type) == 1, $"{piece.Id} cannot be fitted: {picked?.Description}; {done?.Description}");
                tried++;
            }
        }
        expect(tried > 500 && t.VehicleModules["Vehicle044"].Count == 3, $"only {tried} parts tried");

        // Dealers: every car on sale is charged, arrives in the garage and can be called.
        foreach (var good in t.Goods.Values.Where(g => g.ShopId.StartsWith("Shop_035_", StringComparison.Ordinal)))
        {
            var rich = With(before with { Items = [.. (before.Items ?? []).Where(i => i.ItemId != good.ItemId && i.ItemId != good.CurrencyId)] }, good.CurrencyId, 20_000_000);
            var bits = new BitWriter(); new RpcWriter(bits).Name(good.ShopId).Name(good.Id).Int64(1).Bool(true); bits.WriteBits(0, 64);
            var bought = ShopSystem.Handle(data, rich, ShopSystem.BuyFn, new RpcReader(new BitReader(bits.ToRawBytes()), bits.Position), DateTimeOffset.UtcNow, new Random(1));
            expect(bought?.Player is { } buyer && VehicleSystem.Owned(data, buyer).Contains(t.Vehicles[good.ItemId].VehicleId, StringComparer.OrdinalIgnoreCase)
                && buyer.Items!.First(i => i.ItemId == good.CurrencyId).Amount < 20_000_000, $"{good.Id} ({good.ItemId}) cannot be bought: {bought?.Description}");
            if (bought?.Player is null) continue;
            // The screen of the purchase: what the user missed on 01/01 (E-109).
            string id = t.Vehicles[good.ItemId].VehicleId;
            var announced = Told(rich, bought);
            expect(announced is { Type: 19, After: true } && announced.Value.Values.All(v => v.Data[^1] == 0) && announced.Value.Values.Select(v => v.Word).SequenceEqual([id, "BuyVehicle", "00000001"], StringComparer.OrdinalIgnoreCase), $"{id}: the purchase is not announced");
            expect(VehicleSystem.Tuned(data, System.Text.Json.JsonSerializer.Deserialize<PlayerEvents>(System.Text.Json.JsonSerializer.Serialize(bought.Player.Events)) is { } stored ? bought.Player with { Events = stored } : bought.Player, id).Number == "00000001", $"{id}: owner number not kept");
            expect(Told(rich, new Outcome(RewardSystem.Apply(data, rich, [new RewardSystem.Reward(good.ItemId, 1)]), "", [])) is null, $"{id}: a gift announced as bought");
        }
        foreach (var boat in t.Goods.Values.Where(g => t.Vehicles.GetValueOrDefault(g.ItemId)?.KeyType.EndsWith("EKUT_Boat", StringComparison.Ordinal) == true))
        {
            var none = before with { Items = [.. (before.Items ?? []).Where(i => i.ItemId != boat.ItemId)] };
            var sailed = VehicleSystem.Bought(RewardSystem.Apply(data, none, [new RewardSystem.Reward(boat.ItemId, 1)]), t.Vehicles[boat.ItemId].VehicleId);
            expect(Told(none, new Outcome(sailed, "", [])) is { Type: 26, After: true }, $"{boat.ItemId}: a boat has its own notice");
        }

        (int Type, List<Wrapper> Values, bool After)? Told(PlayerProfile old, Outcome outcome)
        {
            var sent = AppearanceSystem.AfterChange(data, old, outcome).Messages;
            int list = sent.ToList().FindIndex(m => m is StateRpc { Function: VehicleSystem.ListFn });
            int at = sent.ToList().FindIndex(m => m is PlayerComponentRpc { Function: 6 } rpc && rpc.Component == PlayerComponent.Vehicle);
            if (at < 0) return null;
            var bits = new BitWriter(); ((PlayerComponentRpc)sent[at]).Args(new RpcWriter(bits)); int size = bits.Position; bits.WriteBits(0, 64);
            // int32 and array, each after its "present" bit: type, count, and for each value its type byte, size and bytes.
            var read = new BitReader(bits.ToRawBytes());
            read.ReadBits(1); int type = read.ReadInt32(); read.ReadBits(1);
            var values = new List<Wrapper>();
            for (int n = read.ReadInt32(); n > 0; n--) { byte kind = read.ReadByte(); int length = read.ReadInt32(); values.Add(new Wrapper(kind, read.ReadBytes(length))); }
            return (type, values, at > list && list >= 0);
        }
        expect(System.Text.Json.JsonSerializer.Deserialize<PlayerEvents>(System.Text.Json.JsonSerializer.Serialize(fitted.Player.Events))!.Vehicles![0].Fitted!.Contains(part.Id), "the workshop is not kept");
    }

    /// <summary>Damage, repair and plate of the vehicles (F-332): what is broken stays broken until it is paid for.</summary>
    static void Upkeep(GameDataManager data, PlayerProfile before, Action<bool, string> expect)
    {
        var t = data.Progression;
        var now = DateTimeOffset.UtcNow;
        const string Car = "Vehicle021";
        var key = t.Vehicles.Values.First(v => v.VehicleId.Equals(Car, StringComparison.OrdinalIgnoreCase));
        var name = Wrapper.Name(key.VehicleId);
        PlayerProfile With(PlayerProfile p, string item, long amount) => p with { Items = [.. (p.Items ?? []).Where(i => i.ItemId != item), new(item, amount, (uint)(400 + (p.Items?.Count ?? 0)))] };
        Outcome Ask(PlayerProfile p, int type, params Wrapper[] v)
        {
            var bits = new BitWriter(); new RpcWriter(bits).Int32(type).Wrappers(v); int length = bits.Position; bits.WriteBits(0, 64);
            return QuickBarSystem.Handle(data, p, QuickBarSystem.VehicleChannel, 8, new RpcReader(new BitReader(bits.ToRawBytes()), length), 0, new Dictionary<string, double>())!;
        }
        PlayerProfile Reopened(PlayerProfile p) => p with { Events = System.Text.Json.JsonSerializer.Deserialize<PlayerEvents>(System.Text.Json.JsonSerializer.Serialize(p.Events)) };
        VehicleSystem.Vehicle Sent(PlayerProfile p) => ReadGarage(VehicleSystem.Serialize([VehicleSystem.Tuned(data, p, Car)], Car)).Item1[0];
        Wrapper Parts(params (string Part, float Left)[] parts)
        {
            var list = new VehicleSystem.Bytes().Int(parts.Length);
            foreach (var (part, left) in parts) list.Text($"EImpactPart::{part}").Float(left);
            return new Wrapper(36, list.ToArray(), "FVehicleBrokenData");
        }
        Wrapper Tires(params bool[] whole)
        {
            var list = new VehicleSystem.Bytes().Int(whole.Length);
            for (int i = 0; i < whole.Length; i++) list.Int(i).Byte(whole[i] ? (byte)1 : (byte)0);
            return new Wrapper(36, list.ToArray(), "FVehicleTireData");
        }

        // Every vehicle with a key has its prices: a curve for each part that can break.
        foreach (var v in t.Vehicles.Values.Where(v => v.VehicleId.Length > 0 && t.VehicleCondition.ContainsKey(v.VehicleId)))
            expect(t.VehicleRepairs.TryGetValue(v.VehicleId, out var p) && p.Currency == "Fons" && p.Parts.Count > 0, $"{v.VehicleId}: no repair prices");
        var prices = t.VehicleRepairs[Car];
        expect(prices.Part("EP_Front", 0.5f) == 10 && prices.Part("EP_Front", 100) == 20 && prices.Part("EP_Front", 150) == 50 && prices.Part("EP_Front", 9999) == 10280 && prices.Part("x", 5) == 0, "curve of the front");

        var clean = With(With(before, key.ItemId, 1), "fons", 1_000_000) with { Characters = [new PlayerCharacter("1019")], Events = null };
        var fresh = VehicleSystem.New(data, Car);
        float front = fresh.Parts.First(p => p.Part == "EP_Front").Endurance;
        expect(VehicleSystem.RepairPrice(data, clean, Car).Price == 0, "a whole car costs something");
        var hit = Ask(clean, 11, name, Parts(("EP_Front", front - 150)));
        expect(hit is { Player: not null, Messages: [PlayerComponentRpc { Function: 6 }] }, $"damage refused: {hit.Description}");
        var hurt = Ask(Ask(Ask(hit.Player!, 14, name, Tires(true, false, false, true)).Player!, 21, name, Wrapper.Int32(5)).Player!, 22, name, Wrapper.Float(123)).Player!;
        hurt = Reopened(hurt);
        var sent = Sent(hurt);
        expect(sent.Parts.First(p => p.Part == "EP_Front").Endurance == front - 150 && sent.Parts.Sum(p => p.Endurance) == fresh.Parts.Sum(p => p.Endurance) - 150 && sent.Health == 123 && sent.Glass == 5
            && sent.Tires!.Select(w => (w.Wheel, w.Whole)).SequenceEqual([(0, true), (1, false), (2, false), (3, true)]), "the damage is not kept");
        expect(VehicleSystem.Tuned(data, Ask(hurt, 11, name, Parts(("EP_Front", front))).Player!, Car).Parts.First(p => p.Part == "EP_Front").Endurance == front - 150, "a part got better without paying");
        expect(Ask(clean with { Items = [] }, 11, name, Parts(("EP_Front", 1))).Player is null, "damage of a car that is not owned");

        // Front 50, two tires of 1200 and two panes of 1850.
        long price = 50 + 2 * 1200 + 2 * 1850;
        expect(VehicleSystem.RepairPrice(data, hurt, Car) == ("Fons", price), $"price of the repair: {VehicleSystem.RepairPrice(data, hurt, Car)}");
        long Money(PlayerProfile p) => p.Items!.First(i => i.ItemId == "fons").Amount;
        var mended = Ask(hurt, 10, name, Wrapper.Bool(false));
        expect(mended.Player is { } whole && Money(whole) == 1_000_000 - price && VehicleSystem.RepairPrice(data, whole, Car).Price == 0 && Sent(whole).Health == fresh.Health && Sent(whole).Tires!.Count == 0
            && Sent(whole).Glass == 0 && Sent(whole).Parts.SequenceEqual(fresh.Parts) && TycoonSystem.Count(whole, "VehicleMaintainCost") == price && mended.Messages[0] is PlayerComponentRpc { Function: 6 } && mended.Messages.OfType<ItemNotice>().Any(m => m.Item is PlayerItem told && told.Amount == Money(whole)), $"repair: {mended.Description}");
        var poor = Ask(With(hurt, "fons", price - 1), 10, name, Wrapper.Bool(false));
        expect(Money(poor.Player!) == price - 1 && Sent(poor.Player!).Health == 123 && poor.Messages.Count == 1, $"repaired without money: {poor.Description}");

        // Blown up: the extra is charged, and after the repair it can be called again.
        var wreck = Ask(Ask(clean, 11, name, Parts([.. fresh.Parts.Select(p => (p.Part, 0f))])).Player!, 22, name, Wrapper.Float(0)).Player!;
        long parts = (long)fresh.Parts.Where(p => p.Endurance > 0).Sum(p => prices.Part(p.Part, p.Endurance));
        expect(Math.Abs(VehicleSystem.RepairPrice(data, wreck, Car).Price - parts - 19800) <= 14, "price of a wreck");
        var back = Ask(wreck, 10, name, Wrapper.Bool(false)).Player!;
        expect(Sent(wreck).Health == 0 && Sent(back).Health == fresh.Health && Sent(back).Parts.Sum(p => p.Endurance) > 0, "a wreck cannot be recovered");

        // Discount: each level takes its tenth of what is left; the other levels do not touch the price.
        PlayerProfile Skilled(int level) => hurt with { Characters = [new PlayerCharacter("1019") with { Abilities = new() { ["City_Ability_Jiuyuan_01"] = level } }] };
        long once = price - price / 10;
        expect(VehicleSystem.RepairPrice(data, Skilled(1), Car).Price == price && VehicleSystem.RepairPrice(data, Skilled(3), Car).Price == once
            && VehicleSystem.RepairPrice(data, Skilled(5), Car).Price == once - once / 10, $"discount of the city ability: {string.Join(", ", new[] { 1, 3, 5 }.Select(l => VehicleSystem.RepairPrice(data, Skilled(l), Car).Price))} of {price}");

        // Robot of the house: with enough oil nothing is charged; asked only for the robot, money is never used.
        var robot = data.Homes.Of("RepairRobot")!;
        PlayerProfile Helped(int oil) => hurt with { Events = hurt.Events! with { Home = PlayerHome.Empty with { Special = [new SpecialPiece(robot.Id) with { Level = 1, Stock = oil, Since = now.ToUnixTimeSeconds() }] } } };
        var oiled = Ask(Helped(200), 10, name, Wrapper.Bool(false));
        expect(Money(oiled.Player!) == 1_000_000 && Sent(oiled.Player!).Health == fresh.Health && HomeSystem.Oil(data, oiled.Player!, now) == 50 && oiled.Messages.Count == 2, $"repair of the robot: {oiled.Description}");
        expect(Money(Ask(Helped(149), 10, name, Wrapper.Bool(false)).Player!) == 1_000_000 - price, "little oil and no charge");
        expect(Ask(Helped(149), 10, name, Wrapper.Bool(true)) is { Messages.Count: 0 } dry && Money(dry.Player!) == 1_000_000 && Sent(dry.Player!).Health == 123, "the robot repaired without oil");

        // Quick repair of the garage button (F-347): same price and same robot as the other one, answered with the vehicle and how it went.
        (int Type, string Name, byte Result) Quick(Outcome o)
        {
            if (o.Messages.OfType<PlayerComponentRpc>().FirstOrDefault(m => m.Function == 6) is not { } rpc) return default;
            var bits = new BitWriter(); rpc.Args(new RpcWriter(bits)); int length = bits.Position; bits.WriteBits(0, 64);
            var args = new RpcReader(new BitReader(bits.ToRawBytes()), length);
            int type = args.Int32(); var v = GachaSystem.Values(args);
            return (type, GachaSystem.Name(v, 0).Equals(Car, StringComparison.OrdinalIgnoreCase) ? Car : GachaSystem.Name(v, 0), v[1].Data[0]);
        }
        var quick = Ask(hurt, 20, name);
        expect(quick.Player is { } fixedUp && Money(fixedUp) == 1_000_000 - price && Sent(Reopened(fixedUp)).Health == fresh.Health && Sent(fixedUp).Glass == 0 && Sent(fixedUp).Parts.SequenceEqual(fresh.Parts)
            && TycoonSystem.Count(fixedUp, "VehicleMaintainCost") == price && Quick(quick) == (18, Car, 4), $"quick repair: {quick.Description} {Quick(quick)}");
        // E-120: the client must know the new balance, in both repairs, even if the system forgot to say it.
        bool Tells(Outcome o) => o.Messages.OfType<ItemNotice>().LastOrDefault(m => m.Item is PlayerItem { ItemId: "Fons" } or PlayerItem { ItemId: "fons" })?.Item is PlayerItem told && told.Amount == Money(o.Player!);
        expect(Tells(quick), "the quick repair does not tell the new balance");
        var silent = quick with { Messages = [] };
        expect(Tells(ProgressionSystem.Complete(hurt, silent)) && ReferenceEquals(ProgressionSystem.Complete(hurt, quick), quick), "a charge that nobody told is not completed");
        var unpaid = Ask(With(hurt, "fons", price - 1), 20, name);
        expect(Money(unpaid.Player!) == price - 1 && Sent(unpaid.Player!).Health == 123 && Quick(unpaid) == (18, Car, 3), $"quick repair without money: {unpaid.Description} {Quick(unpaid)}");
        var quickOil = Ask(Helped(200), 20, name);
        expect(Money(quickOil.Player!) == 1_000_000 && Sent(quickOil.Player!).Health == fresh.Health && HomeSystem.Oil(data, quickOil.Player!, now) == 50 && Quick(quickOil) == (18, Car, 4), $"quick repair of the robot: {quickOil.Description}");
        var idle = Ask(clean, 20, name);
        expect(Money(idle.Player!) == 1_000_000 && Quick(idle) == (18, Car, 4), $"quick repair of a whole car: {idle.Description}");
        expect(Ask(clean with { Items = [] }, 20, name).Player is null, "quick repair of a car that is not owned");

        // A fish hung on the vehicle (F-347): kept, sent when entering, moved to another one, taken off, and gone when it is sold.
        const string Fish = "FreshwaterFish5001", Other = "Vehicle020";
        var second = t.Vehicles.Values.First(v => v.VehicleId.Equals(Other, StringComparison.OrdinalIgnoreCase));
        var angler = With(clean, second.ItemId, 1);
        angler = angler with { Items = [.. angler.Items!, new PlayerItem(Fish, 1, 7001) { Weight = 3000 }, new PlayerItem("fons_x", 1, 7002)] };
        (string From, string To, byte[] Id, bool Done) Hung(Outcome o)
        {
            if (o.Messages.OfType<PlayerComponentRpc>().FirstOrDefault(m => m.Function == 6) is not { } rpc) return ("", "", [], false);
            var bits = new BitWriter(); rpc.Args(new RpcWriter(bits)); int length = bits.Position; bits.WriteBits(0, 64);
            var args = new RpcReader(new BitReader(bits.ToRawBytes()), length);
            if (args.Int32() != 24) return ("", "", [], false);
            var v = GachaSystem.Values(args);
            return (GachaSystem.Name(v, 0), GachaSystem.Name(v, 1), v[2].Data, v[3].Data.Any(b => b != 0));
        }
        bool Shows(PlayerProfile p, string car) => Encoding.Latin1.GetString(VehicleSystem.Serialize([VehicleSystem.Tuned(data, p, car)], car)).Contains(Fish);
        var fishId = Wrapper.ItemId(InventorySystem.StackSolt, 7001);
        var hang = Ask(angler, 26, name, fishId);
        expect(Hung(hang) is { From: "None", Done: true } h1 && h1.To.Equals(Car, StringComparison.OrdinalIgnoreCase) && h1.Id.SequenceEqual(fishId.Data) && Shows(Reopened(hang.Player!), Car), $"hang a fish: {hang.Description}");
        if (hang.Player is { } hooked && hang.Messages.Count > 0)
        {
            expect(Shows(Ask(hooked, 10, name, Wrapper.Bool(false)).Player!, Car), "the repair took the fish off");
            var moved = Ask(hooked, 26, Wrapper.Name(second.VehicleId), fishId);
            expect(Hung(moved) is { Done: true } h2 && h2.From.Equals(Car, StringComparison.OrdinalIgnoreCase) && !Shows(moved.Player!, Car) && Shows(moved.Player!, Other), $"move the fish: {moved.Description}");
            var off = Ask(hooked, 26, name, Wrapper.ItemId(0, 0));
            expect(Hung(off) is { Done: true } h3 && h3.Id.All(b => b == 0) && !Shows(off.Player!, Car), $"take the fish off: {off.Description}");
            expect(!Shows(hooked with { Items = [.. hooked.Items!.Where(i => i.Serial != 7001)] }, Car), "a fish that was sold is still hung");
        }
        expect(!Hung(Ask(angler, 26, name, Wrapper.ItemId(InventorySystem.StackSolt, 7002))).Done && !Hung(Ask(angler, 26, name, Wrapper.ItemId(InventorySystem.StackSolt, 9999))).Done, "something that is not a fish was hung");

        // An order of the workshop also repairs, and charges it.
        var order = Ask(hurt, 5, name);
        expect(Money(order.Player!) == 1_000_000 - price && Sent(order.Player!).Health == fresh.Health, $"order with a damaged car: {order.Description}");

        // Plate: with its right only, kept, and not lost with a repair.
        Wrapper Typed(string text) => new(16, new VehicleSystem.Bytes().String(text).ToArray());
        int needed = data.Tycoon.Levels.Values.First(l => l.Rights.Contains("vehicle_number", StringComparer.OrdinalIgnoreCase)).Level;
        PlayerProfile Tycoon(PlayerProfile p, int level) => p with { Events = p.Events! with { Tycoon = (p.Events.Tycoon ?? new PlayerTycoon()) with { Level = level } } };
        expect(needed == 20 && Ask(Tycoon(hurt, 19), 13, Typed("MINT 01"), name).Player is null, "a plate without its right");
        foreach (string text in new[] { "MINT 01", "ÑANDÚ 薄荷" })
        {
            var plated = Ask(Tycoon(hurt, 20), 13, Typed(text), name);
            expect(plated is { Player: { } p, Messages: [StateRpc { Function: VehicleSystem.ListFn }] } && Sent(Reopened(p)).Plate == text && Sent(Ask(p, 10, name, Wrapper.Bool(false)).Player!).Plate == text, $"plate {text}: {plated.Description}");
        }
        expect(Ask(Tycoon(hurt, 20), 13, Typed(""), name).Player is null && Ask(Tycoon(hurt, 20), 13, Typed(new string('A', 33)), name).Player is null, "an empty or endless plate");
    }

    /// <summary>Selfie state properties and photo quests (F-292): the client receives the five handles and SELFIE_CAPTURED advances.</summary>
    static void Photo(GameDataManager data, Action<bool, string> expect)
    {
        var p = new PlayerProfile(1, 1, "0,0,0|0,0,0|1,1,1", "/Game/X.X_C")
        {
            Quests = [new PlayerQuest("W100101", new Dictionary<string, int>())],
        };
        var state = PhotoSystem.State.Empty;
        Outcome Ask(int function, Action<RpcWriter> write)
        {
            var bw = new BitWriter();
            write(new RpcWriter(bw));
            var step = PhotoSystem.Handle(data, p, 4, function, new RpcReader(new BitReader(bw.ToRawBytes()), bw.Position), state)!.Value;
            state = step.State;
            if (step.Outcome.Player is not null) p = step.Outcome.Player;
            return step.Outcome;
        }
        T Field<T>(Outcome outcome, uint handle, Func<BitReader, T> read)
        {
            var field = outcome.Messages.OfType<StateField>().Single();
            expect(field.Handle == handle, $"selfie property handle {field.Handle} != {handle}");
            var bw = new BitWriter();
            field.Write(bw);
            return read(new BitReader(bw.ToRawBytes()));
        }
        expect(data.World.Quests.ContainsKey("W100101"), "photo quest W100101 is not loaded");
        expect(Field(Ask(PhotoSystem.HoldFn, w => w.Bool(true)), PhotoSystem.HoldHandle, r => r.ReadBit()), "selfie stick property (100)");
        expect(Field(Ask(PhotoSystem.AnimFn, w => w.Int32(3)), PhotoSystem.AnimHandle, r => r.ReadInt32()) == 3, "selfie animation property (101)");
        expect(Field(Ask(PhotoSystem.FaceFn, w => w.Int32(2)), PhotoSystem.FaceHandle, r => r.ReadInt32()) == 2, "selfie face property (102)");
        expect(Math.Abs(Field(Ask(PhotoSystem.PitchFn, w => { w.Raw.WriteBit(true); w.Raw.WriteUInt32(BitConverter.SingleToUInt32Bits(12.5f)); }),
            PhotoSystem.PitchHandle, r => BitConverter.UInt32BitsToSingle(r.ReadUInt32())) - 12.5f) < 0.001f, "selfie pitch property (98)");
        expect(Math.Abs(Field(Ask(PhotoSystem.YawFn, w => { w.Raw.WriteBit(true); w.Raw.WriteUInt32(BitConverter.SingleToUInt32Bits(-30.25f)); }),
            PhotoSystem.YawHandle, r => BitConverter.UInt32BitsToSingle(r.ReadUInt32())) + 30.25f) < 0.001f, "selfie yaw property (99)");
        Ask(PhotoSystem.CaptureFn, w => w.Name("W100101"));
        expect(QuestSystem.IsDone(p, "W100101") || p.Quests?.FirstOrDefault(q => q.QuestId == "W100101")?.Progress.Values.Any(v => v > 0) == true,
            "photo capture did not advance SELFIE_CAPTURED quest W100101");
        Ask(PhotoSystem.SimpleQuestPhotoFn, _ => { });
        expect(state.QuestPhotos == 1, "simple-quest photo was not recorded");
        expect(PhotoSystem.Handle(data, p, 4, 9999, new RpcReader(new BitReader([]), 0), state) is null, "unknown photo request");

        // A photo at a sightseeing spot (ServerFinishViewPoint, 668) adds 16 exploration points and sends the tip.
        int before = ExplorationProgress.Areas(p, data).First(a => a.Area == "003").Value;
        var view = ExplorationSystem.FinishViewPoint(data, p, "WP_00306");
        expect(view.Player is not null && view.Player.Collected!.Contains(ExplorationSystem.ViewMark + "WP_00306"), "viewpoint was not recorded");
        var tip = view.Messages.OfType<StateRpc>().SingleOrDefault(m => m.Function == 376);
        var tw = new BitWriter();
        tip?.Args(new RpcWriter(tw));
        var tr = new RpcReader(new BitReader(tw.ToRawBytes()), tw.Position);
        expect(tip is not null && tr.Name() == "003" && tr.Name() == "WP_00306", "viewpoint explore tip (376)");
        int after = ExplorationProgress.Areas(view.Player!, data).First(a => a.Area == "003").Value;
        expect(after == before + 16, $"viewpoint did not add 16 exploration points ({before} -> {after})");
        expect(ExplorationProgress.Counts(view.Player!, data).Any(c => c.Key == "003WP_00306" && c.Count == 1), "viewpoint count");
        expect(ExplorationSystem.FinishViewPoint(data, view.Player!, "WP_00306").Player is null, "same viewpoint counted twice");
        expect(ExplorationSystem.FinishViewPoint(data, p, "WP_NOPE").Player is null, "unknown viewpoint accepted");
        HandOverCheck.Run(data, p, expect);
        // Rewards of the areas (ServerGetRewards, 683): one press pays every step reached, once (E-112).
        expect(data.World.ExploreRewards.Count == 7 && data.World.ExploreRewards.Values.All(r => r.Count == 5), "35 exploration rewards");
        foreach (var (area, steps) in data.World.ExploreRewards)
            foreach (var step in steps) expect(RewardSystem.Resolve(data, step.Drop, 30, 1, new Random(1)) is { Count: > 0 }, $"exploration reward {step.Drop}");
        var spots = p with { Collected = [.. data.World.ViewAreas.Where(v => v.Value == "009" && data.World.ExploreValues.ContainsKey(v.Key)).Select(v => ExplorationSystem.ViewMark + v.Key)] };
        int reached = ExplorationProgress.Areas(spots, data).First(a => a.Area == "009").Value;
        var explorer = spots with { Collected = [.. spots.Collected!, .. data.World.ViewAreas.Where(v => v.Value == "003").Select(v => ExplorationSystem.ViewMark + v.Key)] };
        foreach (var chest in data.World.ByActor.Values.Where(c => c.AreaId == "009").Take(60)) explorer = explorer with { Collected = [.. explorer.Collected!, chest.Id] };
        int points = ExplorationProgress.Areas(explorer, data).First(a => a.Area == "009").Value;
        expect(points >= 200 && points > reached, $"area 009 with {points} points");
        var paid = ExplorationSystem.AreaRewards(data, explorer, "009", new Random(1));
        int due = data.World.ExploreRewards["009"].Where(s => s.Points <= points).Max(s => s.Points);
        expect(paid.Player is not null && ExplorationSystem.RewardsTaken(paid.Player, "009") == due && ExplorationProgress.Areas(paid.Player, data).First(a => a.Area == "009").Value == points, $"rewards up to {due}: {paid.Description}");
        expect(ExplorationSystem.AreaRewards(data, paid.Player!, "009", new Random(1)).Player is null && ExplorationSystem.AreaRewards(data, p, "009", new Random(1)).Player is null, "an area paid twice, or without points");

        // Official FAwakenEffectData wrapper (capture N1 5.37): int32 count, then bool + int32 length + text per effect.
        var awaken = Wrapper.AwakenEffects(InventorySystem.AwakenEffectData(6));
        expect(awaken.Type == 36 && awaken.TypeName == "FAwakenEffectData" && awaken.Data.Length == 82 &&
            Convert.ToHexString(awaken.Data) == "06000000010800000045666665637431000108000000456666656374320001080000004566666563743300010800000045666665637434000108000000456666656374350001080000004566666563743600",
            "official FAwakenEffectData wrapper");
        expect(InventorySystem.AwakenEffectData(0).Count == 6 && InventorySystem.AwakenEffectData(0).All(e => !e.Unlocked), "six locked awakening effect slots at level 0");
    }

    static byte[] Shift(byte[] raw, int from, int bits)
    {
        var w = new BitWriter();
        for (int i = from; i < from + bits; i++) w.WriteBit((raw[i / 8] >> (i % 8) & 1) != 0);
        return w.ToRawBytes();
    }

    static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    static bool Same(byte[] a, byte[] b, int bits)
    {
        for (int i = 0; i < bits; i++) if ((a[i / 8] >> (i % 8) & 1) != (b[i / 8] >> (i % 8) & 1)) return false;
        return true;
    }

    static string ListValue(BitWriter property)
    {
        var r = new BitReader(property.ToRawBytes());
        r.ReadBit();
        r.ReadBytes(r.ReadInt32());
        r.ReadInt32();
        return Hex(r.ReadBytes(r.ReadInt32()));
    }

    static (List<VehicleSystem.Vehicle>, string) ReadGarage(byte[] raw)
    {
        int at = 0;
        int Int() { at += 4; return BitConverter.ToInt32(raw, at - 4); }
        float Float() { at += 4; return BitConverter.ToSingle(raw, at - 4); }
        string Text() { int n = Int(); at += n; return n == 0 ? "" : Encoding.UTF8.GetString(raw, at - n, n - 1); }
        List<string> Texts() { var list = new List<string>(); for (int n = Int(); n > 0; n--) list.Add(Text()); return list; }
        string String() { int n = Int(); if (n >= 0) { at += n; return n == 0 ? "" : Encoding.UTF8.GetString(raw, at - n, n - 1); } at -= n * 2; return Encoding.Unicode.GetString(raw, at + n * 2, (-n - 1) * 2); }
        var wheel = new VehicleTire(0, false);
        void Type() { Text(); for (int n = Int(); n > 0; n--) Type(); }
        // Tagged properties up to "None"; returns the first enum and the first float.
        (string Part, float Endurance) Tags()
        {
            string part = ""; float endurance = 0;
            for (string name = Text(); name != "None"; name = Text())
            {
                Type();
                int size = Int(); byte flags = raw[at]; int start = ++at;
                if (name == "WheelIndex") wheel = wheel with { Wheel = Int() };
                if (name == "bStutus") wheel = wheel with { Whole = flags == 0x10 };
                if (name == "VehiclePartType") part = Text()["EImpactPart::".Length..];
                if (name == "CurentEndurance") endurance = Float();
                at = start + size;
            }
            return (part, endurance);
        }
        var vehicles = new List<VehicleSystem.Vehicle>();
        Int(); at++; Text(); Int();
        for (int n = Int(); n > 0; n--)
        {
            string id = Text(), source = Text(), number = Text();
            var modules = Texts();
            var parts = new List<(string, float)>();
            for (int k = Int(); k > 0; k--) parts.Add(Tags());
            var tires = new List<VehicleTire>();
            for (int k = Int(); k > 0; k--) { Tags(); tires.Add(wheel); }
            Texts();
            string plate = String(); Text();
            string peer = Text();
            var passengers = Texts();
            int glass = Int();
            float health = Float();
            at += 5;
            bool roof = raw[at++] != 0;
            Tags(); Tags();
            vehicles.Add(new(id, source, number, modules, parts, peer, health, null, passengers, roof, tires, plate, glass));
        }
        at += 9 + 5;
        return (vehicles, Text());
    }

    /// <summary>The bunch of the PlayerState channel in a server packet, whole or one piece of it.</summary>
    internal static (bool First, bool Last, BitWriter Bits)? StatePiece(byte[] packet)
    {
        var r = new BitReader(packet);
        try
        {
            r.ReadBits(6);
            for (int words = (int)(r.ReadUInt32() & 0xF) + 1; words > 0; words--) r.ReadUInt32();
            if (r.ReadBit()) { SerializeInt(r, 1024); if (r.ReadBit()) r.ReadByte(); }
            if (r.ReadBit() || r.ReadBit() || !r.ReadBit() || r.ReadPackedUInt32() != 4 || r.ReadBit() || r.ReadBit()) return null;
            bool partial = r.ReadBit();
            r.ReadBits(10);
            bool first = !partial || r.ReadBit(), exportsEnd = partial && r.ReadBit(), last = !partial || r.ReadBit();
            if (!r.ReadBit() || r.ReadPackedUInt32() != 102 || exportsEnd) return null;
            var bits = new BitWriter();
            for (int n = SerializeInt(r, 8192); n > 0; n--) bits.WriteBit(r.ReadBit());
            return (first, last, bits);
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>Function called by a whole bunch of the PlayerState; null if it carries something else.</summary>
    internal static int? Function(BitWriter bunch)
    {
        var r = new BitReader(bunch.ToRawBytes());
        if (r.ReadBit() || !r.ReadBit()) return null;
        r.ReadPackedUInt32();
        return SerializeInt(r, CharacterSystem.PlayerStateFunctionCount);
    }

    static int SerializeInt(BitReader r, int max)
    {
        int value = 0;
        for (int mask = 1; value + mask < max; mask <<= 1) if (r.ReadBit()) value |= mask;
        return value;
    }
}
