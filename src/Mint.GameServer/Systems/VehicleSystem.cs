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
        IReadOnlyList<(string Part, float Endurance)> Parts, string Peer, float Health, IReadOnlyList<string>? Bought = null);

    /// <summary>Vehicle ids of the keys that the account has.</summary>
    public static IReadOnlyList<string> Owned(GameDataManager data, PlayerProfile player) =>
        [.. (player.Items ?? []).Select(i => data.Progression.Vehicles.GetValueOrDefault(i.ItemId)?.VehicleId)
            .Where(id => id is { Length: > 0 }).Select(id => id!).Distinct(StringComparer.OrdinalIgnoreCase)];

    public static StateRpc List(GameDataManager data, PlayerProfile player)
    {
        // "BuyVehicle" and "-1" are what the official server writes for a vehicle that was given, not bought.
        var vehicles = Owned(data, player).Select(id => Tuned(data, player, id)).ToList();
        return new StateRpc(ListFn, w => Write(w, vehicles, vehicles.Count > 0 ? vehicles[0].Id : "None"));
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
        return vehicle with { Modules = tuning.Fitted ?? vehicle.Modules, Bought = tuning.Bought };
    }

    // EVehicleModifySendMsgCToS and SToC, EVehicleModiftResult
    const int ChooseRequest = 0, WorkshopRequest = 2, OrderRequest = 5, WorkshopReply = 0, ResultReply = 3, Success = 2, Fail = 1;

    static PlayerComponentRpc Reply(int type, params Wrapper[] values) => new(PlayerComponent.Vehicle, 6, w => w.Int32(type).Wrappers(values));

    /// <summary>
    /// Workshop (client RVA 0x7C47620, 0x7C657A0, 0x7C440D0): the vehicle that goes in, each part chosen [vehicle, part, on] and the order [vehicle, ...].
    /// The price is that of fitting each new part, plus the part itself when the account does not have it (0x7C45FA0).
    /// </summary>
    public static Outcome? Workshop(GameDataManager data, PlayerProfile player, int type, IReadOnlyList<Wrapper> values)
    {
        if (type is not (ChooseRequest or WorkshopRequest or OrderRequest)) return null;
        string id = Owned(data, player).FirstOrDefault(v => v.Equals(GachaSystem.Name(values, 0), StringComparison.OrdinalIgnoreCase)) ?? "";
        if (id == "") return Outcome.Refuse($"vehicle {GachaSystem.Name(values, 0)} is not owned");
        var tuning = Tuning(player, id);
        PlayerProfile Save(PlayerProfile p, VehicleTuning now) => p with
        {
            Events = (p.Events ?? PlayerEvents.Empty) with { Vehicles = [.. (p.Events?.Vehicles ?? []).Where(v => !v.VehicleId.Equals(id, StringComparison.OrdinalIgnoreCase)), now] },
        };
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
        if (wanted.FirstOrDefault(p => p.Needs is null || p.Needs.Any(n => player.Items?.Any(i => i.Amount > 0 && i.ItemId.Equals(n, StringComparison.OrdinalIgnoreCase)) != true)) is { } locked)
            return new Outcome(player, $"{locked.Id} is locked", [Reply(ResultReply, Wrapper.Int32(Fail))]);
        var buy = wanted.Where(p => p.Price > 0 && tuning.Bought?.Contains(p.Id, StringComparer.OrdinalIgnoreCase) != true).ToList();
        var cost = wanted.Select(p => new RewardSystem.Reward(p.FitCurrency, p.FitPrice)).Concat(buy.Select(p => new RewardSystem.Reward(p.Currency, p.Price)))
            .Where(c => c.Amount > 0).GroupBy(c => c.ItemId, StringComparer.OrdinalIgnoreCase).Select(g => new RewardSystem.Reward(g.Key, g.Sum(c => c.Amount))).ToList();
        if (RewardSystem.Spend(player, cost) is not { } paid) return new Outcome(player, $"{id}: not enough for the order", [Reply(ResultReply, Wrapper.Int32(Fail))]);
        if (cost.FirstOrDefault(c => c.ItemId.Equals("fons", StringComparison.OrdinalIgnoreCase)) is { } money)
            paid = TycoonSystem.Add(TycoonSystem.Add(paid, "VehicleMaintainCost", money.Amount), HomeSystem.VehicleMoney, money.Amount);
        var types = wanted.Select(p => p.Type).ToHashSet();
        var updated = Save(paid, new VehicleTuning(id,
            [.. fitted.Where(m => !types.Contains(parts.GetValueOrDefault(m)?.Type ?? "")), .. wanted.Select(p => p.Id)],
            [.. tuning.Bought ?? [], .. buy.Select(p => p.Id)]));
        return new Outcome(updated, $"{id} modified: {string.Join(", ", wanted.Select(p => p.Id))}", [List(data, updated), Reply(ResultReply, Wrapper.Int32(Success))]);
    }

    static void Write(RpcWriter w, IReadOnlyList<Vehicle> vehicles, string shown)
    {
        byte[] raw = Serialize(vehicles, shown);
        var packed = new byte[LZ4Codec.MaximumOutputSize(raw.Length) + 4];
        int n = LZ4Codec.Encode(raw, packed, LZ4Level.L00_FAST);
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(n), raw.Length);
        w.Wrappers(Wrapper.Bool(true), new Wrapper(36, [.. BitConverter.GetBytes(n + 4), .. packed.AsSpan(0, n + 4)], "uint8"));
    }

    /// <summary>Parameters inside the compressed block: vehicles, a flag, the vehicle shown and two empty choices.</summary>
    internal static byte[] Serialize(IReadOnlyList<Vehicle> vehicles, string shown)
    {
        var list = new Bytes().Int(vehicles.Count);
        foreach (var v in vehicles)
        {
            list.Text(v.Id).Text(v.Source).Text(v.Number).Int(v.Modules.Count);
            foreach (string module in v.Modules) list.Text(module);
            list.Int(v.Parts.Count);
            foreach (var (part, endurance) in v.Parts)
                list.Tag("VehiclePartType", new Bytes().Text($"EImpactPart::{part}"), "EnumProperty", 2, "EImpactPart", 1, "/Script/HTGame", 0, "ByteProperty", 0)
                    .Tag("CurentEndurance", new Bytes().Float(endurance), "FloatProperty", 0).Text("None");
            list.Int(0).Int(v.Bought?.Count ?? 0);                // burst tires, extra modules owned
            foreach (string module in v.Bought ?? []) list.Text(module);
            list.Int(0).Text("None").Text(v.Peer).Int(0);         // plate, skin, companion, passengers
            list.Int(0).Float(v.Health).Byte(0).Int(1).Byte(0);   // special glass, health, single use, uses left, open roof
            list.Append(EmptyItemId()).Append(EmptyFish());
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
        foreach (string name in new[] { shown, "None", "None" }) Parameter(15, null, new Bytes().Text(name).ToArray());
        return all.ToArray();
    }

    static Bytes EmptyItemId() => new Bytes().Tag("solt", new Bytes().Int(0), "UInt32Property", 0).Tag("serial", new Bytes().Int(0), "UInt32Property", 0).Text("None");

    static Bytes EmptyFish()
    {
        var display = new Bytes().Tag("FishItemId", new Bytes().Text("None"), "NameProperty", 0);
        foreach (string name in new[] { "FishWeight", "FishScaleFactor", "FishLength" }) display.Tag(name, new Bytes().Float(0), "FloatProperty", 0);
        return new Bytes()
            .Tag("DefaultFishUniqueID", EmptyItemId(), "StructProperty", 1, "HTItemNetID", 1, "/Script/HTGame", 0)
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
