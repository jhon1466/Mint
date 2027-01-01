using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>An RPC of a component of the PlayerState.</summary>
internal sealed record PlayerComponentRpc(PlayerComponent Component, int Function, Action<RpcWriter> Args) : Outgoing;
internal sealed record PlayerComponent(string Name, ulong Guid, int FunctionCount)
{
    public static readonly PlayerComponent Vehicle = new("VehicleComponent", 902, 9);
    public static readonly PlayerComponent Inventory = new("InventoryComponent", CharacterSystem.InventoryComponentGuid, 12);
}

/// <summary>
/// Quick bar and the use of what is on it (F-225). The client sends the whole bar when the player changes it and draws only
/// what the server answers. Using the key of a vehicle does not create anything in the server: the client is told which one
/// to bring, by one of three messages that depend on the kind of vehicle (F-226).
/// </summary>
internal static class QuickBarSystem
{
    public const int BarFn = 404, AddListFn = 564, AddFn = 565, ChangeFn = 582, RevertFn = 784, SlotFn = 821, ShortcutUseFn = 850, UseFn = 894;
    const int SpawnNearFn = 4, SpawnBoatFn = 5, ModifyToClientFn = 6, ModifyToServerFn = 8;
    internal const int UsedFn = 9;
    // EVehicleModifySendMsgCToS and SToC
    const int SummonReply = 7;
    internal const int CooldownNotice = 15;
    internal const int UseReason = 2001;
    const int FirstSlot = 1, MaxSlots = 64;
    /// <summary>Slots filled by the official bar that was captured.</summary>
    const int KnownSlots = 4;
    public const int VehicleChannel = -2; // requests of the VehicleComponent, which has no channel of its own

    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The bar, without what the account no longer has.</summary>
    public static StateRpc Bar(PlayerProfile player)
    {
        var bar = player.QuickBar ?? PlayerQuickBar.Empty;
        var items = bar.Items.Where(i => Owns(player, i.ItemId)).ToList();
        return new StateRpc(BarFn, w =>
        {
            w.Int32(bar.Slot);
            w.Raw.WriteBit(items.Count > 0);
            if (items.Count == 0) return;
            w.Raw.WriteUInt16((ushort)items.Count);
            foreach (var item in items) { w.Raw.WriteInt32(item.Slot); RpcWriter.RawName(w.Raw, item.ItemId); }
        });
    }

    static bool Owns(PlayerProfile player, string itemId) => (player.Items ?? []).Any(i => i.Amount > 0 && Same(i.ItemId, itemId));

    /// <param name="clock">Clock of the fight, in seconds: the client measures the wait of an item with it.</param>
    /// <param name="ready">Moment when each item can be used again.</param>
    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, double clock, IDictionary<string, double> ready, PukalandSystem.Game? playing = null,
        Func<PlayerItem, long, IReadOnlyList<Wrapper>, Outcome?>? onCharacter = null)
    {
        if (channel == VehicleChannel) return FromVehicle(data, player, function, args);
        if (channel != 4) return null;
        var bar = player.QuickBar ?? PlayerQuickBar.Empty;
        switch (function)
        {
            case ChangeFn:
            {
                var asked = args.QuickBar(MaxSlots);
                var kept = asked.Where(i => i.Slot is >= FirstSlot and <= MaxSlots && Owns(player, i.ItemId)).DistinctBy(i => i.Slot).OrderBy(i => i.Slot).ToList();
                return Save(player, bar with { Items = kept }, $"quick bar: {string.Join(", ", kept.Select(i => $"{i.Slot}={i.ItemId}"))}");
            }
            case SlotFn:
            {
                int slot = args.Int32();
                return slot is < 0 or > MaxSlots ? Outcome.Refuse($"quick bar slot {slot}") : Save(player, bar with { Slot = slot }, $"quick bar slot {slot}");
            }
            case AddFn: return Add(player, bar, [args.Name()]);
            case AddListFn: return Add(player, bar, args.Names(MaxSlots));
            case RevertFn: return new Outcome(player, "quick bar of the player", [Bar(player)]);
            case ShortcutUseFn or UseFn:
            {
                var (solt, serial) = args.ItemId();
                long amount = args.Int64();
                var parameters = GachaSystem.Values(args);
                if (solt != InventorySystem.StackSolt || player.Items?.FirstOrDefault(i => i.Serial == serial && i.Amount > 0) is not { } item)
                    return Outcome.Refuse($"item {solt}/{serial} is not in the bag");
                return data.Progression.Vehicles.TryGetValue(item.ItemId, out var key) && key.VehicleId.Length > 0
                    ? Call(player, item, key, amount, parameters, clock, ready)
                    : BoxSystem.Use(data, player, item, amount, parameters, Random.Shared) ?? MusicSystem.Use(data, player, item, amount, parameters)
                        ?? ItemUseSystem.Use(data, player, item, amount, parameters, DateTimeOffset.UtcNow, Random.Shared) ?? onCharacter?.Invoke(item, amount, parameters)
                        ?? CosmeticSystem.Use(data, player, item, amount, parameters)
                        ?? PukalandSystem.Use(player, item, amount, parameters, playing)
                        ?? (ItemUseSystem.Missing(data.Progression.Items.GetValueOrDefault(item.ItemId)?.Type ?? "", item.ItemId) is { } missing ? Outcome.Refuse($"{item.ItemId}: Mint does not have {missing}") : null)
                        ?? Outcome.Refuse($"use of {item.ItemId} x{amount} is not known ({string.Join(", ", parameters.Select(p => p.Type))})");
            }
            default: return null;
        }
    }

    static Outcome Save(PlayerProfile player, PlayerQuickBar bar, string what)
    {
        var updated = player with { QuickBar = bar };
        return new Outcome(updated, what, [Bar(updated)]);
    }

    /// <summary>Puts items on the bar: free slot, or the one in use when it is full.</summary>
    static Outcome Add(PlayerProfile player, PlayerQuickBar bar, IReadOnlyList<string> ids)
    {
        var items = bar.Items.ToList();
        foreach (string id in ids.Where(id => Owns(player, id) && !items.Any(i => Same(i.ItemId, id))))
        {
            int slot = Enumerable.Range(FirstSlot, KnownSlots).FirstOrDefault(s => items.All(i => i.Slot != s), Math.Max(FirstSlot, bar.Slot));
            items.RemoveAll(i => i.Slot == slot);
            items.Add(new QuickBarItem(slot, id));
        }
        return Save(player, bar with { Items = [.. items.OrderBy(i => i.Slot)] }, $"added to the quick bar: {string.Join(", ", ids)}");
    }

    static Outcome Call(PlayerProfile player, PlayerItem item, VehicleInfo key, long amount, IReadOnlyList<Wrapper> parameters, double clock, IDictionary<string, double> ready)
    {
        if (amount != 1) return Outcome.Refuse($"{item.ItemId} x{amount}");
        if (ready.TryGetValue(item.ItemId, out double at) && clock < at) return Outcome.Refuse($"{item.ItemId} can be used in {at - clock:0.0} s");
        double next = clock + key.Cooldown;
        ready[item.ItemId] = next;
        return new Outcome(player, $"vehicle {key.VehicleId} called",
        [
            Bring(key),
            new PlayerComponentRpc(PlayerComponent.Inventory, UsedFn, w => w.Name(item.ItemId).Int64(amount).Wrappers([.. parameters]).Bool(false).Int32(UseReason)),
            new ItemNotice(CooldownNotice, new CoolingItem(item, next), Wrapper.Double(next)),
        ]);
    }

    /// <summary>The same three ways, in the same order, as the game's own shared function (RVA 0x7C6ECC0).</summary>
    internal static PlayerComponentRpc Bring(VehicleInfo key) =>
        key.KeyType is "EKUT_PWC" or "EKUT_Boat" ? new(PlayerComponent.Vehicle, SpawnBoatFn, w => w.Name(key.VehicleId))
        : key.SpawnNear ? new(PlayerComponent.Vehicle, SpawnNearFn, w => w.Name(key.VehicleId))
        : new(PlayerComponent.Vehicle, ModifyToClientFn, w => w.Int32(SummonReply).Wrappers(Wrapper.Name(key.VehicleId), Wrapper.Bool(false)));

    /// <summary>ServerVehicleModifyRPC. The wear of the parts comes back as it went (37 of 37); tyres and health have no answer.</summary>
    static Outcome? FromVehicle(GameDataManager data, PlayerProfile player, int function, RpcReader args) =>
        VehicleRequest(VehicleChannel, function, args) is var (type, values) ? OfVehicle(data, player, type, values) : null;

    internal static (int Type, IReadOnlyList<Wrapper> Values)? VehicleRequest(int channel, int function, RpcReader args) =>
        channel == VehicleChannel && function == ModifyToServerFn ? (args.Int32(), GachaSystem.Values(args)) : null;

    internal static Outcome OfVehicle(GameDataManager data, PlayerProfile player, int type, IReadOnlyList<Wrapper> values)
    {
        var now = DateTimeOffset.UtcNow;
        return VehicleSystem.Workshop(data, player, type, values, now) ?? VehicleSystem.Garage(data, player, type, values) ?? VehicleSystem.Upkeep(data, player, type, values, now)
            ?? Outcome.Refuse($"vehicle request {type} ({string.Join(", ", values.Select(v => v.Type))}) is not known");
    }
}

/// <summary>A stack that has just been used, with the moment when it is ready again.</summary>
internal sealed record CoolingItem(PlayerItem Item, double ReadyAt);
