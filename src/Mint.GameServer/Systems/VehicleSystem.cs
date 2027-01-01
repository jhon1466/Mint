using System.Buffers.Binary;
using System.Text;
using K4os.Compression.LZ4;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Garage of the player (F-186). The key in the bag is not the vehicle: the client only knows the vehicles of
/// ClientInitAndReliableVehicleInfo, sent whole. Parts come from the game table (those marked as factory default).
/// </summary>
internal static class VehicleSystem
{
    public const int ListFn = 324;
    // Only for the boats, which are not in the table: 1000 is what an official car had.
    const float UnknownHealth = 1000f;

    internal sealed record Vehicle(string Id, string Source, string Number, IReadOnlyList<string> Modules,
        IReadOnlyList<(string Part, float Endurance)> Parts, string Peer, float Health, IReadOnlyList<string>? Bought = null,
        IReadOnlyList<string>? Passengers = null, bool OpenRoof = false,
        IReadOnlyList<VehicleTire>? Tires = null, string Plate = "", int Glass = 0, HungFish? Fish = null);
    /// <summary>Fish of the bag hung on a vehicle, with the size that the client gives it by its weight (RVA 0x8A481B0).</summary>
    internal sealed record HungFish(uint Serial, string Id, float Weight, float Scale);

    /// <summary>Vehicle ids of the keys that the account has.</summary>
    public static IReadOnlyList<string> Owned(GameDataManager data, PlayerProfile player) =>
        [.. (player.Items ?? []).Select(i => data.Progression.Vehicles.GetValueOrDefault(i.ItemId)?.VehicleId)
            .Where(id => id is { Length: > 0 }).Select(id => id!).Distinct(StringComparer.OrdinalIgnoreCase)];

    public static StateRpc List(GameDataManager data, PlayerProfile player)
    {
        // "BuyVehicle" and "-1" are what the official server writes for a vehicle that was given, not bought.
        var vehicles = Owned(data, player).Select(id => Tuned(data, player, id)).ToList();
        var garage = player.Events?.Garage ?? new PlayerGarage();
        string Mine(string id) => vehicles.FirstOrDefault(v => v.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.Id ?? "None";
        return new StateRpc(ListFn, w => Write(w, vehicles, Shown(data, player), Mine(garage.Car), Mine(garage.Bicycle)));
    }

    /// <summary>Saved when the player takes the vehicle off show; "None" is an account that never chose, which shows its first one.</summary>
    const string Hidden = "-";
    internal static string Shown(GameDataManager data, PlayerProfile player)
    {
        string chosen = player.Events?.Garage?.Shown ?? "None";
        var owned = Owned(data, player);
        return chosen == Hidden ? "None" : owned.FirstOrDefault(v => v.Equals(chosen, StringComparison.OrdinalIgnoreCase)) ?? owned.FirstOrDefault() ?? "None";
    }

    /// <summary>
    /// A vehicle in perfect condition. The client refuses to summon a car whose parts add up to 0 or whose health is 0,
    /// with the message that it is not on a road (RVA 0x91A7C20), so the parts always go.
    /// </summary>
    internal static Vehicle New(GameDataManager data, string id)
    {
        var (health, parts) = data.Progression.VehicleCondition.GetValueOrDefault(id, (UnknownHealth, []));
        return new Vehicle(id, "BuyVehicle", "-1", data.Progression.VehicleModules.GetValueOrDefault(id) ?? [], parts, "None", health);
    }

    /// <summary>
    /// Effect that each armed vehicle lends to its driver (F-272): the weapon of its blueprint, and its row in DT_VehicleCombat.
    /// None of the other 102 vehicle blueprints has a weapon.
    /// </summary>
    static readonly IReadOnlyDictionary<string, string> Weapons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Vehicle045"] = "Buff_CarWeapon_Tank_RPG",           // TankBattleItem_Bullet_Base
        ["Vehicle045_game"] = "Buff_CarWeapon_Tank_RPG_Game", // TankBattleItem_Bullet_Game
    };
    public static IEnumerable<string> WeaponEffects => Weapons.Values;
    public static string? WeaponOf(string vehicle) => Weapons.GetValueOrDefault(vehicle);

    static VehicleTuning Tuning(PlayerProfile player, string id) =>
        player.Events?.Vehicles?.FirstOrDefault(v => v.VehicleId.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? new VehicleTuning(id);

    internal static Vehicle Tuned(GameDataManager data, PlayerProfile player, string id)
    {
        var (vehicle, tuning) = (New(data, id), Tuning(player, id));
        return vehicle with
        {
            Modules = tuning.Fitted ?? vehicle.Modules, Bought = tuning.Bought, OpenRoof = tuning.OpenRoof,
            Parts = [.. vehicle.Parts.Select(p => (p.Part, Left(tuning, p)))], Health = tuning.Wear?.Health ?? vehicle.Health,
            Tires = tuning.Wear?.Tires, Glass = tuning.Wear?.Glass ?? 0, Plate = tuning.Plate ?? "", Number = tuning.Number ?? vehicle.Number,
            Fish = Hung(data, player, tuning.Fish),
            Peer = tuning.Peers is [var first, ..] ? first : "None", Passengers = tuning.Peers is { Count: > 1 } peers ? [.. peers.Skip(1)] : null,
        };
    }

    const int BoughtReply = 19, BoughtBoatReply = 26;

    /// <summary>
    /// Owner number of a vehicle that was paid for: 8 digits (RVA 0x7D30820). The official one counts the buyers of the server;
    /// every Mint account has a world of its own, so it is always the first. Gifts keep "-1".
    /// </summary>
    internal static PlayerProfile Bought(PlayerProfile player, string id) => Save(player, Tuning(player, id) with { Number = "00000001" });

    /// <summary>
    /// [vehicle, origin, owner number], after the garage list, for what was just bought: the dealer's scene and "Vehicle_success"
    /// open with it (RVA 0x7C49288 and 0x7C49C7C; sent by 0x7C5C5F0). Away from a dealer the client only notes the number (F-342).
    /// </summary>
    internal static IEnumerable<Outgoing> BoughtNotices(GameDataManager data, PlayerProfile before, PlayerProfile after) =>
        Owned(data, after).Except(Owned(data, before), StringComparer.OrdinalIgnoreCase).Select(id => Tuned(data, after, id)).Where(v => v.Number != "-1")
            .Select(v => Reply(data.Progression.Vehicles.Values.First(i => i.VehicleId.Equals(v.Id, StringComparison.OrdinalIgnoreCase)).KeyType.EndsWith("EKUT_Boat", StringComparison.Ordinal)
                ? BoughtBoatReply : BoughtReply, Wrapper.Name(v.Id), Wrapper.String(v.Source), Wrapper.String(v.Number)));

    // EVehicleModifySendMsgCToS and SToC, EVehicleModiftResult
    /// <summary>Driving, adding, renting, skin, times left, fish... and 16, which takes a vehicle out of an online game.</summary>
    static readonly int[] Empty = [3, 4, 8, 9, 12, 15, 16, 24];
    public const int TestDriveRequest = 25;
    const int ChooseRequest = 0, ChooseBoatRequest = 1, WorkshopRequest = 2, BoatOrderRequest = 6, OrderRequest = 5, WorkshopReply = 0, ResultReply = 3, Success = 2, Fail = 1;

    const int ShowRequest = 7, PeerRequest = 17, KeyRequest = 18, KeyStateRequest = 19, FastRepairRequest = 20, FishRequest = 26, RoofRequest = 27,
        ShowReply = 8, PeerReply = 17, KeyReply = 22, FishReply = 24, RoofReply = 25;

    static PlayerProfile Save(PlayerProfile p, VehicleTuning now) => p with
    {
        Events = (p.Events ?? PlayerEvents.Empty) with { Vehicles = [.. (p.Events?.Vehicles ?? []).Where(v => !v.VehicleId.Equals(now.VehicleId, StringComparison.OrdinalIgnoreCase)), now] },
    };

    /// <summary>
    /// Garage (F-331), as the game's own server function does it (RVA 0x7C63A40): vehicle on show [vehicle], companion [vehicle, character, seat],
    /// vehicles of the smart key [car, bicycle] and roof [vehicle, open].
    /// </summary>
    public static Outcome? Garage(GameDataManager data, PlayerProfile player, int type, IReadOnlyList<Wrapper> values)
    {
        // The smart key is not in the item table.
        // Nor do the ones in Empty: their cases in it are empty too (F-340).
        if (type is KeyStateRequest || Empty.Contains(type)) return new Outcome(player, $"vehicle state {type}", []);
        if (type == FishRequest) return Hang(data, player, values);
        if (type is not (ShowRequest or PeerRequest or KeyRequest or RoofRequest)) return null;
        string? Mine(int index) => Owned(data, player).FirstOrDefault(v => v.Equals(GachaSystem.Name(values, index), StringComparison.OrdinalIgnoreCase));
        var garage = player.Events?.Garage ?? new PlayerGarage();
        PlayerProfile Keep(PlayerGarage now) => player with { Events = (player.Events ?? PlayerEvents.Empty) with { Garage = now } };
        if (type == KeyRequest)
        {
            var now = garage with { Car = Mine(0) ?? "None", Bicycle = Mine(1) ?? "None" };
            return new Outcome(Keep(now), $"smart key: {now.Car}, {now.Bicycle}", [Reply(KeyReply, Wrapper.Name(now.Car), Wrapper.Name(now.Bicycle))]);
        }
        // "Disable" in the garage is the same request without a vehicle (0x7C65620 takes it as it comes).
        if (type == ShowRequest && GachaSystem.Name(values, 0).Equals("None", StringComparison.OrdinalIgnoreCase))
            return new Outcome(Keep(garage with { Shown = Hidden }), "no vehicle on show", [Reply(ShowReply, Wrapper.Name("None"))]);
        if (Mine(0) is not { } id) return Outcome.Refuse($"vehicle {GachaSystem.Name(values, 0)} is not owned");
        if (type == ShowRequest) return new Outcome(Keep(garage with { Shown = id }), $"{id} on show", [Reply(ShowReply, Wrapper.Name(id))]);
        var tuning = Tuning(player, id);
        if (type == RoofRequest)
        {
            bool open = values.Count > 1 && values[1].Data.Any(b => b != 0);
            return new Outcome(Save(player, tuning with { OpenRoof = open }), $"{id}: roof {(open ? "open" : "closed")}", [Reply(RoofReply, Wrapper.Name(id), Wrapper.Bool(open))]);
        }

        string character = GachaSystem.Name(values, 1);
        int seat = GachaSystem.Int(values, 2), seats = data.Progression.CompanionSeats.GetValueOrDefault(id, 1);
        var peers = (tuning.Peers ?? []).ToList();
        if (seat < 0 || seat >= seats) return Outcome.Refuse($"{id}: seat {seat} of {seats}");
        bool leaves = character.Equals("None", StringComparison.OrdinalIgnoreCase);
        if (!leaves)
        {
            if ((player.Characters ?? []).FirstOrDefault(c => c.CharacterId.Equals(character, StringComparison.OrdinalIgnoreCase)) is not { } owned)
                return Outcome.Refuse($"companion {character} is not owned");
            character = owned.CharacterId;
            if (peers.Contains(character, StringComparer.OrdinalIgnoreCase)) return Outcome.Refuse($"{character} already has a seat in {id}");
            var rule = data.Progression.Companions.LastOrDefault(c => c.Character.Equals(character, StringComparison.OrdinalIgnoreCase) && c.Vehicles.Contains(id));
            if (rule.Keepsake is { Length: > 0 } keepsake && player.Likeability?.Keepsakes?.Contains(keepsake, StringComparer.OrdinalIgnoreCase) != true)
                return Outcome.Refuse($"{character} in {id} needs {keepsake}");
        }
        while (peers.Count <= seat) peers.Add("None");
        peers[seat] = leaves ? "None" : character;
        // An emptied seat comes back as "not done" in that function; the client takes it out all the same (RVA 0x7C48EA4).
        return new Outcome(Save(player, tuning with { Peers = peers }), $"{id}: companion {peers[seat]} in seat {seat}",
            [Reply(PeerReply, Wrapper.Name(id), Wrapper.Name(peers[seat]), Wrapper.Int32(seat), Wrapper.Bool(!leaves))]);
    }

    /// <summary>
    /// Fish hung on a vehicle [vehicle, item], or taken off with an empty item (client RVA 0x9E43050 and 0x9E55EE0). The answer is
    /// [vehicle that had it, vehicle, item, done] (0x7C49701): a fish hangs on one vehicle only.
    /// </summary>
    static Outcome Hang(GameDataManager data, PlayerProfile player, IReadOnlyList<Wrapper> values)
    {
        if (values.Count < 2 || values[1] is not { Type: 38, Data.Length: 8 } item) return Outcome.Refuse("fish for a vehicle without its item");
        if (Owned(data, player).FirstOrDefault(v => v.Equals(GachaSystem.Name(values, 0), StringComparison.OrdinalIgnoreCase)) is not { } id)
            return Outcome.Refuse($"vehicle {GachaSystem.Name(values, 0)} is not owned");
        uint solt = BitConverter.ToUInt32(item.Data), serial = BitConverter.ToUInt32(item.Data, 4);
        Outgoing Told(string from, bool done) => Reply(FishReply, Wrapper.Name(from), Wrapper.Name(id), Wrapper.ItemId(solt, serial), Wrapper.Bool(done));
        if (serial == 0) return new Outcome(Save(player, Tuning(player, id) with { Fish = 0 }), $"{id}: fish taken off", [Told("None", true)]);
        if (solt != InventorySystem.StackSolt || Hung(data, player, serial) is not { } fish || !data.Progression.FishVehicles.Contains(id))
            return new Outcome(player, $"{id}: item {solt}-{serial} cannot be hung", [Told("None", false)]);
        string old = Owned(data, player).FirstOrDefault(v => v != id && Tuning(player, v).Fish == serial) ?? "None";
        if (old != "None") player = Save(player, Tuning(player, old) with { Fish = 0 });
        return new Outcome(Save(player, Tuning(player, id) with { Fish = serial }), $"{id}: {fish.Id} hung", [Told(old, true)]);
    }

    /// <summary>The fish while it is in the bag: one sold or put in an aquarium is not hung any more.</summary>
    static HungFish? Hung(GameDataManager data, PlayerProfile player, uint serial) =>
        serial != 0 && player.Items?.FirstOrDefault(i => i.Serial == serial && i.Amount > 0) is { } item && data.Progression.HookedFish.Contains(item.ItemId) && !AquariumSystem.Swims(item)
            ? new HungFish(serial, item.ItemId, item.Weight, (float)(data.Fishing.Fish.GetValueOrDefault(item.ItemId)?.Keeping?.Weight?.At(item.Weight) ?? 1)) : null;

    const int RepairRequest = 10, PartsRequest = 11, PlateRequest = 13, TiresRequest = 14, GlassRequest = 21, HealthRequest = 22, NumberRequest = 23,
        RepairReply = 12, FastRepairReply = 18, PartsReply = 13, NotEnough = 3, Repaired = 4;
    const string PlateRight = "vehicle_number";
    /// <summary>The client has its own limit, in an asset that cannot be read: this only stops what no plate can hold.</summary>
    const int PlateLimit = 32;

    static float Left(VehicleTuning tuning, (string Part, float Endurance) part) =>
        tuning.Wear?.Parts?.TryGetValue(part.Part, out float left) == true ? Math.Min(left, part.Endurance) : part.Endurance;

    /// <summary>What a repair costs (RVA 0x7C51A30 and 0x7C52AB0), cut to whole Fons after each part as the game does, already with the discounts.</summary>
    internal static (string Currency, long Price) RepairPrice(GameDataManager data, PlayerProfile player, string id)
    {
        if (!data.Progression.VehicleRepairs.TryGetValue(id, out var prices)) return ("Fons", 0);
        var (fresh, tuning) = (New(data, id), Tuning(player, id));
        long price = 0;
        foreach (var part in fresh.Parts)
            if (part.Endurance - Left(tuning, part) is not 0 and var lost) price = (long)(price + prices.Part(part.Part, lost));
        foreach (var _ in (tuning.Wear?.Tires ?? []).Where(t => !t.Whole)) price = (long)(price + prices.Tire);
        price = (long)(price + System.Numerics.BitOperations.PopCount((uint)(tuning.Wear?.Glass ?? 0)) * prices.Glass);
        if ((tuning.Wear?.Health ?? fresh.Health) <= 0.01f) price = (long)(price + prices.Explosion);
        foreach (var (ability, levels) in data.Progression.RepairDiscounts)
        {
            int level = (player.Characters ?? []).Select(c => c.AbilityLevel(ability)).DefaultIfEmpty().Max();
            foreach (var (_, discount) in levels.Where(l => l.Level <= level)) price -= (long)(Math.Clamp(discount, 0f, 1f) * price);
        }
        return (prices.Currency, price);
    }

    /// <summary>Endurance that the robot of the house would have to give back; 0 when it cannot (RVA 0x7C453F0).</summary>
    static int OilNeeded(GameDataManager data, PlayerProfile player, string id, DateTimeOffset now, out bool worn)
    {
        var (fresh, tuning) = (New(data, id), Tuning(player, id));
        float lost = fresh.Parts.Sum(p => p.Endurance) - (int)fresh.Parts.Sum(p => Left(tuning, p));
        worn = lost > 0;
        return worn && lost <= HomeSystem.Oil(data, player, now) ? (int)lost : 0;
    }

    /// <summary>Pays for a repair: with the oil of the robot when there is enough, otherwise with money. Null when neither is enough.</summary>
    static (PlayerProfile Player, IEnumerable<Outgoing> Messages)? Pay(GameDataManager data, PlayerProfile player, string id, DateTimeOffset now, out long price)
    {
        price = 0;
        if (OilNeeded(data, player, id, now, out _) is > 0 and var oil) return HomeSystem.UseOil(data, player, oil, now);
        (string currency, price) = RepairPrice(data, player, id);
        if (price <= 0) return (player, []);
        if (RewardSystem.Spend(player, [new RewardSystem.Reward(currency, price)]) is not { } paid) return null;
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, paid, 0);
        return (Spent(paid, price), messages);
    }
    static PlayerProfile Spent(PlayerProfile player, long fons) => TycoonSystem.Add(TycoonSystem.Add(player, "VehicleMaintainCost", fons), HomeSystem.VehicleMoney, fons);

    /// <summary>
    /// Damage, repair and number plate (F-332), as the game's own server function does it (RVA 0x7C63A40): the client reports the damage and the
    /// server keeps it, so that a vehicle is as it was left. The endurance of a part never goes up by itself.
    /// </summary>
    public static Outcome? Upkeep(GameDataManager data, PlayerProfile player, int type, IReadOnlyList<Wrapper> values, DateTimeOffset now)
    {
        if (type == NumberRequest) return new Outcome(player, "vehicle number asked", []); // reads the name and does nothing else
        if (type is not (RepairRequest or FastRepairRequest or PartsRequest or PlateRequest or TiresRequest or GlassRequest or HealthRequest)) return null;
        string asked = type == PlateRequest ? GachaSystem.Name(values, 1) : GachaSystem.Name(values, 0);
        if (Owned(data, player).FirstOrDefault(v => v.Equals(asked, StringComparison.OrdinalIgnoreCase)) is not { } id) return Outcome.Refuse($"vehicle {asked} is not owned");
        var tuning = Tuning(player, id);
        var wear = tuning.Wear ?? new VehicleWear();
        Outcome Worn(VehicleWear state, string what, params Outgoing[] messages) => new(Save(player, tuning with { Wear = state }), $"{id}: {what}", messages);
        var fresh = New(data, id);
        switch (type)
        {
            case PartsRequest:
            {
                var told = Parts(values, 1);
                var left = fresh.Parts.Select(p => (p.Part, Left: told.TryGetValue(p.Part, out float e) && float.IsFinite(e) ? Math.Clamp(e, 0, Left(tuning, p)) : Left(tuning, p), p.Endurance)).ToList();
                var parts = new Bytes().Int(left.Count);
                foreach (var p in left) parts.Text($"EImpactPart::{p.Part}").Float(p.Left);
                return Worn(wear with { Parts = left.Where(p => p.Left < p.Endurance).ToDictionary(p => p.Part, p => p.Left) }, "wear",
                    Reply(PartsReply, Wrapper.Name(asked), new Wrapper(36, parts.ToArray(), values[1].TypeName)));
            }
            case TiresRequest: return Worn(wear with { Tires = Tires(values, 1) }, "tires");
            case GlassRequest: return Worn(wear with { Glass = GachaSystem.Int(values, 1) }, "special glass");
            case HealthRequest:
            {
                float health = values.Count > 1 ? values[1].Data.Length switch { 4 => BitConverter.ToSingle(values[1].Data), 8 => (float)BitConverter.ToDouble(values[1].Data), _ => float.NaN } : float.NaN;
                if (!float.IsFinite(health)) return Outcome.Refuse($"{id}: health is not a number");
                health = Math.Clamp(health, 0, fresh.Health);
                return Worn(wear with { Health = health < fresh.Health ? health : null }, $"health {health:0}");
            }
            case PlateRequest:
            {
                string plate = values[0].Typed.Trim();
                if (!TycoonSystem.Rights(data, player).Contains(PlateRight, StringComparer.OrdinalIgnoreCase)) return Outcome.Refuse($"{id}: own plates are not unlocked");
                if (plate.Length is 0 or > PlateLimit || plate.Any(char.IsControl)) return Outcome.Refuse($"{id}: plate of {plate.Length} characters");
                var updated = Save(player, tuning with { Plate = plate });
                return new Outcome(updated, $"{id}: plate changed", [List(data, updated)]);
            }
            case FastRepairRequest:
            {
                // That case is empty in the client's copy of the server function. The button offers the robot first and then the same price
                // (0x7C56AD0), and waits for the vehicle and how it went (0x7C48F9F): only "repaired" takes its damage away.
                int used = OilNeeded(data, player, id, now, out _);
                if (Pay(data, player, id, now, out long cost) is not { } settled) return new Outcome(player, $"{id}: {cost} for the quick repair are missing", [Reply(FastRepairReply, Wrapper.Name(id), Wrapper.Enum(NotEnough))]);
                return new Outcome(Save(settled.Player, tuning with { Wear = null }), $"{id} quickly repaired for {(used > 0 ? $"{used} oil" : $"{cost} Fons")}",
                    [Reply(FastRepairReply, Wrapper.Name(id), Wrapper.Enum(Repaired)), .. settled.Messages]);
            }
            default:
            {
                bool robot = values.Count > 1 && values[1].Data.Any(b => b != 0);
                int oil = OilNeeded(data, player, id, now, out bool worn);
                if (robot && oil == 0) return new Outcome(player, $"{id}: {(worn ? "the robot has not enough oil" : "nothing for the robot to repair")}", []);
                if (Pay(data, player, id, now, out long price) is not { } paid) return new Outcome(player, $"{id}: {price} for the repair are missing", [Reply(ResultReply, Wrapper.Enum(NotEnough))]);
                return new Outcome(Save(paid.Player, tuning with { Wear = null }), $"{id} repaired for {(oil > 0 ? $"{oil} oil" : $"{price} Fons")}",
                    [Reply(RepairReply, Wrapper.Name(id), Wrapper.Enum(Repaired), Wrapper.Bool(robot), Wrapper.Int32(0)), .. paid.Messages]);
            }
        }
    }

    /// <summary>A list of structs in a parameter: they go one after the other without property tags, unlike those of the vehicle list.</summary>
    static (byte[] Raw, int Count) Structs(IReadOnlyList<Wrapper> values, int index)
    {
        if (index >= values.Count || values[index] is not { Type: 36, Data.Length: >= 4 } list) throw new InvalidDataException($"Parameter {index} is not a list.");
        int count = BitConverter.ToInt32(list.Data);
        return count is >= 0 and <= 64 ? (list.Data, count) : throw new InvalidDataException($"List of {count}.");
    }
    /// <summary>FVehicleBrokenData: part and endurance left.</summary>
    static Dictionary<string, float> Parts(IReadOnlyList<Wrapper> values, int index)
    {
        var (raw, count) = Structs(values, index);
        var parts = new Dictionary<string, float>();
        for (int at = 4; count > 0; count--)
        {
            int n = BitConverter.ToInt32(raw, at);
            if (n < 1 || n > raw.Length - at - 8) throw new InvalidDataException("Part out of the message.");
            parts[Encoding.UTF8.GetString(raw, at + 4, n - 1).Split("::")[^1]] = BitConverter.ToSingle(raw, at + 4 + n);
            at += n + 8;
        }
        return parts;
    }
    /// <summary>FVehicleTireData: wheel and whether it is whole. The size of each one tells how long the flag is.</summary>
    static List<VehicleTire> Tires(IReadOnlyList<Wrapper> values, int index)
    {
        var (raw, count) = Structs(values, index);
        if (count == 0) return [];
        int size = (raw.Length - 4) / count;
        if (size is not (5 or 8) || size * count != raw.Length - 4) throw new InvalidDataException($"{count} tires in {raw.Length} bytes.");
        return [.. Enumerable.Range(0, count).Select(i => new VehicleTire(BitConverter.ToInt32(raw, 4 + i * size), raw[8 + i * size] != 0))];
    }
    const byte TrueFlag = 0x10;
    static Bytes Endurance(Bytes list, string part, float left) =>
        list.Tag("VehiclePartType", new Bytes().Text($"EImpactPart::{part}"), "EnumProperty", 2, "EImpactPart", 1, "/Script/HTGame", 0, "ByteProperty", 0)
            .Tag("CurentEndurance", new Bytes().Float(left), "FloatProperty", 0).Text("None");

    static PlayerComponentRpc Reply(int type, params Wrapper[] values) => new(PlayerComponent.Vehicle, 6, w => w.Int32(type).Wrappers(values));

    /// <summary>
    /// Workshop (client RVA 0x7C47620, 0x7C657A0, 0x7C440D0): the vehicle that goes in, each part chosen [vehicle, part, on] and the order [vehicle, ...].
    /// The price is that of fitting each new part, plus the part itself when the account does not have it (0x7C45FA0).
    /// </summary>
    public static Outcome? Workshop(GameDataManager data, PlayerProfile player, int type, IReadOnlyList<Wrapper> values, DateTimeOffset now)
    {
        // A boat asks with numbers of its own and gets the same answers (0x7C471C0, 0x7C43580).
        type = type switch { ChooseBoatRequest => ChooseRequest, BoatOrderRequest => OrderRequest, _ => type };
        if (type is not (ChooseRequest or WorkshopRequest or OrderRequest)) return null;
        string id = Owned(data, player).FirstOrDefault(v => v.Equals(GachaSystem.Name(values, 0), StringComparison.OrdinalIgnoreCase)) ?? "";
        if (id == "") return Outcome.Refuse($"vehicle {GachaSystem.Name(values, 0)} is not owned");
        var tuning = Tuning(player, id);
        if (type == WorkshopRequest) return new Outcome(Save(player, tuning with { Chosen = null }), $"{id} in the workshop", [Reply(WorkshopReply, Wrapper.Name(id))]);
        var parts = data.Progression.VehicleParts;
        if (type == ChooseRequest)
        {
            if (!parts.TryGetValue(GachaSystem.Name(values, 1), out var part) || !part.VehicleId.Equals(id, StringComparison.OrdinalIgnoreCase))
                return Outcome.Refuse($"{GachaSystem.Name(values, 1)} is not a part of {id}");
            bool on = values.Count < 3 || values[2].Data.Any(b => b != 0);
            var chosen = (tuning.Chosen ?? []).Where(c => parts.GetValueOrDefault(c)?.Type != part.Type);
            return new Outcome(Save(player, tuning with { Chosen = [.. chosen, .. on ? new[] { part.Id } : []] }), $"{id}: {part.Id} {(on ? "chosen" : "left")}", []);
        }

        var fitted = Tuned(data, player, id).Modules;
        var wanted = (tuning.Chosen ?? []).Select(c => parts[c]).Where(p => !fitted.Contains(p.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        if (wanted.FirstOrDefault(p => p.Needs is null || p.Furniture is { } furniture && HomeSystem.Piece(player, furniture.Id).Level < furniture.Level || p.Needs.Any(n => player.Items?.Any(i => i.Amount > 0 && i.ItemId.Equals(n, StringComparison.OrdinalIgnoreCase)) != true)) is { } locked)
            return new Outcome(player, $"{locked.Id} is locked", [Reply(ResultReply, Wrapper.Enum(Fail))]);
        var buy = wanted.Where(p => p.Price > 0 && tuning.Bought?.Contains(p.Id, StringComparer.OrdinalIgnoreCase) != true).ToList();
        var cost = wanted.Select(p => new RewardSystem.Reward(p.FitCurrency, p.FitPrice)).Concat(buy.Select(p => new RewardSystem.Reward(p.Currency, p.Price)))
            .Where(c => c.Amount > 0).GroupBy(c => c.ItemId, StringComparer.OrdinalIgnoreCase).Select(g => new RewardSystem.Reward(g.Key, g.Sum(c => c.Amount))).ToList();
        // The workshop gives the vehicle back repaired, and charges it with the order (0x7C45FFC, 0x7C4485C).
        if (Pay(data, player, id, now, out long repair) is not { } mended || RewardSystem.Spend(mended.Player, cost) is not { } paid)
            return new Outcome(player, $"{id}: not enough for the order", [Reply(ResultReply, Wrapper.Enum(Fail))]);
        if (cost.FirstOrDefault(c => c.ItemId.Equals("fons", StringComparison.OrdinalIgnoreCase)) is { } money)
            paid = Spent(paid, money.Amount);
        var types = wanted.Select(p => p.Type).ToHashSet();
        var updated = Save(paid, tuning with
        {
            Fitted = [.. fitted.Where(m => !types.Contains(parts.GetValueOrDefault(m)?.Type ?? "")), .. wanted.Select(p => p.Id)],
            Bought = [.. tuning.Bought ?? [], .. buy.Select(p => p.Id)], Chosen = null, Wear = null,
        });
        return new Outcome(updated, $"{id} modified: {string.Join(", ", wanted.Select(p => p.Id))}{(repair > 0 ? $", repaired for {repair}" : "")}",
            [List(data, updated), Reply(ResultReply, Wrapper.Enum(Success)), .. mended.Messages]);
    }

    static void Write(RpcWriter w, IReadOnlyList<Vehicle> vehicles, string shown, string car, string bicycle)
    {
        byte[] raw = Serialize(vehicles, shown, car, bicycle);
        var packed = new byte[LZ4Codec.MaximumOutputSize(raw.Length) + 4];
        int n = LZ4Codec.Encode(raw, packed, LZ4Level.L00_FAST);
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(n), raw.Length);
        w.Wrappers(Wrapper.Bool(true), new Wrapper(36, [.. BitConverter.GetBytes(n + 4), .. packed.AsSpan(0, n + 4)], "uint8"));
    }

    /// <summary>Parameters inside the compressed block: vehicles, a flag, the vehicle shown and the car and bicycle of the smart key.</summary>
    internal static byte[] Serialize(IReadOnlyList<Vehicle> vehicles, string shown, string car = "None", string bicycle = "None")
    {
        var list = new Bytes().Int(vehicles.Count);
        foreach (var v in vehicles)
        {
            list.Text(v.Id).Text(v.Source).Text(v.Number).Int(v.Modules.Count);
            foreach (string module in v.Modules) list.Text(module);
            list.Int(v.Parts.Count);
            foreach (var (part, endurance) in v.Parts)
                Endurance(list, part, endurance);
            list.Int(v.Tires?.Count ?? 0);
            foreach (var tire in v.Tires ?? [])
                list.Tag("WheelIndex", new Bytes().Int(tire.Wheel), "IntProperty", 0).Text("bStutus").Text("BoolProperty").Int(0).Int(0).Byte(tire.Whole ? TrueFlag : (byte)0).Text("None");
            list.Int(v.Bought?.Count ?? 0);                       // extra modules owned
            foreach (string module in v.Bought ?? []) list.Text(module);
            list.String(v.Plate).Text("None").Text(v.Peer).Int(v.Passengers?.Count ?? 0); // plate, skin, companion, passengers
            foreach (string passenger in v.Passengers ?? []) list.Text(passenger);
            list.Int(v.Glass).Float(v.Health).Byte(0).Int(1).Byte((byte)(v.OpenRoof ? 1 : 0));   // special glass, health, single use, uses left, open roof
            list.Append(ItemId(v.Fish)).Append(FishData(v.Fish));
        }
        var all = new Bytes().Int(5);
        void Parameter(byte type, string? typeName, byte[] value)
        {
            all.Byte(type);
            if (typeName is not null) all.Text(typeName);
            all.Int(value.Length).Raw(value);
        }
        Parameter(36, "FWholeVehicleData", list.ToArray());
        Parameter(1, null, BitConverter.GetBytes(1));
        foreach (string name in new[] { shown, car, bicycle }) Parameter(15, null, new Bytes().Text(name).ToArray());
        return all.ToArray();
    }

    static Bytes ItemId(HungFish? fish) => new Bytes().Tag("solt", new Bytes().Int(fish is null ? 0 : (int)InventorySystem.StackSolt), "UInt32Property", 0)
        .Tag("serial", new Bytes().Int((int)(fish?.Serial ?? 0)), "UInt32Property", 0).Text("None");

    static Bytes FishData(HungFish? fish)
    {
        var display = new Bytes().Tag("FishItemId", new Bytes().Text(fish?.Id ?? "None"), "NameProperty", 0);
        foreach (var (name, value) in new[] { ("FishWeight", fish?.Weight ?? 0), ("FishScaleFactor", fish?.Scale ?? 0), ("FishLength", 0f) }) display.Tag(name, new Bytes().Float(value), "FloatProperty", 0);
        return new Bytes()
            .Tag("DefaultFishUniqueID", ItemId(fish), "StructProperty", 1, "HTItemNetID", 1, "/Script/HTGame", 0)
            .Tag("FishDisplayData", display.Text("None"), "StructProperty", 1, "FishDisplayData", 1, "/Script/HTGame", 0)
            .Text("None");
    }

    /// <summary>Byte archive of the engine, with its tagged properties.</summary>
    internal sealed class Bytes
    {
        readonly List<byte> _data = [];
        public Bytes Raw(byte[] value) { _data.AddRange(value); return this; }
        public Bytes Append(Bytes other) => Raw(other.ToArray());
        public Bytes Byte(byte value) { _data.Add(value); return this; }
        public Bytes Int(int value) => Raw(BitConverter.GetBytes(value));
        public Bytes Float(float value) => Raw(BitConverter.GetBytes(value));
        public Bytes Text(string value) { byte[] text = Encoding.UTF8.GetBytes(value + "\0"); return Int(text.Length).Raw(text); }
        /// <summary>A string, not a name: empty is just a 0, and what is not plain text goes in UTF-16 with the length negative.</summary>
        public Bytes String(string value) => value.Length == 0 ? Int(0) : Ascii.IsValid(value) ? Text(value)
            : Int(-(value.Length + 1)).Raw(Encoding.Unicode.GetBytes(value + "\0"));
        /// <param name="type">Type names, each followed by its number of parameters.</param>
        public Bytes Tag(string name, Bytes value, params object[] type)
        {
            Text(name);
            foreach (object part in type) _ = part is int count ? Int(count) : Text((string)part);
            byte[] data = value.ToArray();
            return Int(data.Length).Byte(0).Raw(data);
        }
        public byte[] ToArray() => [.. _data];
    }
}
