using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Oracle stones, chests, teleports and enemy loot (F-159). Pure, like <see cref="ProgressionSystem"/>.
/// Rewards come from the game tables; the messages and their order from the 27/12 capture.
/// </summary>
internal static class ExplorationSystem
{
    const int PlayerControllerChannel = 3, PlayerStateChannel = 4;
    public const int ActivateTeleportFn = 161, SetCurrentTeleportFn = 172, UnlockChestFn = 183, InteractFn = 203, AddDropItemFn = 562, ChestOpenedFn = 105, ChestUnlockedFn = 106;
    public const int FinishViewPointFn = 668;
    internal const int ConfirmInteractFn = 128, InteractFinishedFn = 135, CommonToClientFn = 257, RemoveStoneIconFn = 400;
    const int RoleExpFn = 352, ExploreTipFn = 376, StoneTakenType = 83;
    internal const int UnlockFogFn = 476;
    const int MonsterDropReason = 13, ChestReason = 16, OracleStoneReason = 54;
    /// <summary>drop_MapTransfer is not in the client tables: the official server gave 50 account experience and no items.</summary>
    const int MapTransferExp = 50;
    /// <summary>drop_WertheimerTower is not in the client tables either: 100 in the official server (F-303).</summary>
    const int TowerExp = 100;

    /// <summary>Mark in <see cref="PlayerProfile.Collected"/> of a chest whose guards were beaten and that is still closed.</summary>
    internal const string UnlockedMark = "unlocked/";
    /// <summary>Mark in <see cref="PlayerProfile.Collected"/> of a sightseeing spot already photographed.</summary>
    internal const string ViewMark = "viewpoint/";

    public static bool IsUnlocked(PlayerProfile player, Collectible chest) =>
        (player.Collected ?? []).Contains(UnlockedMark + chest.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The client never unlocks a chest by itself: that code only runs on the server, once every guard is dead (F-288).
    /// The record goes first and the notice after it, because the client reads the record when the notice arrives.
    /// </summary>
    public static Outcome? Unlock(PlayerProfile player, Collectible chest) =>
        !chest.NeedUnlock || IsUnlocked(player, chest) || (player.Collected ?? []).Contains(chest.Id, StringComparer.OrdinalIgnoreCase) ? null
            : new Outcome(player with { Collected = [.. player.Collected ?? [], UnlockedMark + chest.Id] }, $"{chest.Id} unlocked", []);

    /// <summary>Client_NotifyTreasureBoxUnlock. The game checks no checksum when it is 0, as in the outer objects of its own paths.</summary>
    public static Outgoing UnlockNotice(Collectible chest) => new ActorReply(PlayerControllerChannel, ChestUnlockedFn,
        new ActorRef(0, [("/Game/Maps/Map_bigworld/XL_map_bigworld_test/_Generated_/" + chest.Cell, 0), ("XL_map_bigworld_test", 0), ("PersistentLevel", 0), (chest.Actor, 0)]),
        (w, guid) => w.Object(guid));

    /// <summary>
    /// Client_NotifyTreasureBoxOpen: the chest plays its opening, loses its icon and dissolves. Without it, it stays there (E-55).
    /// </summary>
    static Outgoing[] OpenNotice(ActorRef? chest) =>
        chest is null ? [] : [new ActorReply(PlayerControllerChannel, ChestOpenedFn, chest, (w, guid) => w.Object(guid))];

    /// <param name="session">Ravens already taken in this session.</param>
    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args,
        ISet<string> session, Random random)
    {
        switch (channel, function)
        {
            case (PlayerControllerChannel, SetCurrentTeleportFn):
                return Outcome.Refuse("nothing to store"); // which teleport the player stands next to
            case (PlayerControllerChannel, ActivateTeleportFn):
                return ActivateTeleport(data, player, args.Name());
            case (PlayerControllerChannel, InteractFn):
            {
                string actor = args.Actor();
                int option = args.Int32();
                // The official server confirms every request; without the answer the client keeps waiting (F-190).
                var confirm = new ControllerRpc(ConfirmInteractFn, _ => { });
                Outgoing[] finished = args.Target is { } at ? [new ActorReply(PlayerControllerChannel, InteractFinishedFn, at, (w, guid) => w.Object(guid).Int32(option))] : [];
                if (VisionSystem.PockmonOf(data, actor) is { } vision)
                    return VisionSystem.Interact(data, player, vision, args.Target, option, [confirm, .. finished], DateTimeOffset.UtcNow, random);
                if (data.World.ByActor.TryGetValue(actor, out var target))
                    return target.Kind == "OracleStone" ? TakeStone(data, player, target, args.Target, session, random, [.. finished, confirm])
                        : Collect(data, player, target, random, [.. OpenNotice(args.Target), .. finished]) is { Player: not null } opened ? opened
                        : new Outcome(player, $"{target.Id} not opened: {Collect(data, player, target, random, finished).Description}", [confirm]);
                if (WorldFlagSystem.CouponOf(actor) is { } coupon)
                {
                    var taken = WorldFlagSystem.Set(data, player, coupon, true, DateTimeOffset.UtcNow, random);
                    return new Outcome(taken.Player ?? player, taken.Description, [.. finished, confirm, .. taken.Messages]);
                }
                // Sightseeing photo points (BP_WorldPhotoView_Base_C_...): their BPInteractFinished opens the selfie
                // camera with OpenNewSelfieUI(InteractFly, ExploreID, ...). The interaction is not client-side only, so
                // without ClientInteractFinished the client only gets the confirmation and the photo point never opens.
                if (args.Target is not null && actor.StartsWith("BP_WorldPhotoView_", StringComparison.OrdinalIgnoreCase))
                    return new Outcome(player, $"photo view {actor} (option {option})", [.. finished, confirm]);
                // A weekly safe asks to be opened (common message 130) when its interaction finishes.
                if (actor.StartsWith("BP_WorldSafeBox_", StringComparison.OrdinalIgnoreCase))
                    return new Outcome(player, $"safe {actor} forced", [.. finished, confirm]);
                if (QuestSystem.WaitsForInteraction(data, player, actor))
                    return new Outcome(player, $"story interaction {actor} (option {option})", [.. finished, confirm]);
                return new Outcome(player, $"interaction without a system: {actor} (option {option})", [confirm]);
            }
            case (PlayerStateChannel, AddDropItemFn):
                return PickUp(data, player, args.Name(), args.Name(), random);
            case (PlayerStateChannel, FinishViewPointFn):
                return FinishViewPoint(data, player, args.Name());
            default: return null;
        }
    }

    /// <summary>
    /// A photo at a sightseeing spot: ServerFinishViewPoint(WP_...). The official server adds the spot to map
    /// exploration and answers with ClientPopUpMapExploreTip(area, "ViewPoint") (capture 27/12, 472.06 -> 472.21).
    /// </summary>
    public static Outcome FinishViewPoint(GameDataManager data, PlayerProfile player, string id)
    {
        if (!data.World.ViewAreas.TryGetValue(id, out string? area) || !data.World.ExploreValues.ContainsKey(id))
            return Outcome.Refuse($"unknown viewpoint {id}");
        string mark = ViewMark + id;
        if ((player.Collected ?? []).Contains(mark, StringComparer.OrdinalIgnoreCase))
            return Outcome.Refuse($"viewpoint {id} already photographed");
        var after = player with { Collected = [.. player.Collected ?? [], mark] };
        return new Outcome(after, $"viewpoint {id}", [new StateRpc(ExploreTipFn, w => w.Name(area).Name(id))]);
    }

    /// <summary>
    /// A raven leaves when the server says so: icon off, message 83 about the actor, interaction finished and confirmed (five official samples).
    /// The client asks twice within milliseconds and the second time only gets the confirmation.
    /// </summary>
    static Outcome TakeStone(GameDataManager data, PlayerProfile player, Collectible stone, ActorRef? actor, ISet<string> session, Random random, Outgoing[] finish)
    {
        if (!session.Add("taken/" + stone.Id)) return new Outcome(player, $"{stone.Id} asked again", [finish[^1]]);
        Outgoing[] leave = [new StateRpc(RemoveStoneIconFn, w => w.Name(stone.Id)),
            .. actor is null ? (Outgoing[])[] : [new ActorReply(PlayerStateChannel, CommonToClientFn, actor, (w, guid) => w.HottaInts(StoneTakenType).Object(guid))], .. finish];
        var given = Collect(data, player, stone, random, []);
        return given.Player is null ? new Outcome(player, $"{given.Description}; it leaves", leave) // taken before Mint knew how to remove it
            : given with { Messages = [new StateRpc(ExploreTipFn, w => w.Name(stone.AreaId).Name("OracleStone")), .. leave, .. given.Messages] };
    }

    static Outcome Collect(GameDataManager data, PlayerProfile player, Collectible target, Random random, Outgoing[] finished)
    {
        if ((player.Collected ?? []).Contains(target.Id, StringComparer.OrdinalIgnoreCase)) return Outcome.Refuse($"{target.Id} already collected");
        if (target.NeedUnlock && !IsUnlocked(player, target)) return Outcome.Refuse($"{target.Id} is still locked");
        if (ServerDrops.Resolve(data, target.DropId, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { } rewards)
            return Outcome.Refuse($"{target.Id}: reward {target.DropId} is not in the game tables");

        bool stone = target.Kind == "OracleStone";
        var after = RewardSystem.Apply(data, player, rewards) with { Collected = [.. (player.Collected ?? []).Where(c => !c.Equals(UnlockedMark + target.Id, StringComparison.OrdinalIgnoreCase)), target.Id] };
        var messages = new List<Outgoing>();
        if (!stone)
        {
            messages.Add(new StateRpc(ExploreTipFn, w => w.Name(target.AreaId).Name("TreasureBox")));
        }
        AddRoleExp(data, messages, player, after);
        messages.AddRange(finished); // official order: opened, finished, confirmed and then the items
        if (!stone) messages.Add(new ControllerRpc(ConfirmInteractFn, _ => { }));
        ProgressionSystem.AddStacks(messages, player, after, stone ? OracleStoneReason : ChestReason, toast: true);
        return new Outcome(after, $"{target.Id} collected", messages);
    }

    static Outcome ActivateTeleport(GameDataManager data, PlayerProfile player, string id)
    {
        if (!data.TeleportPoints.TryGetValue(id, out var point)) return Outcome.Refuse($"unknown teleport {id}");
        if ((player.Teleports ?? []).Any(t => t.PointId == point.Id && t.Unlocked != 0)) return Outcome.Refuse($"{point.Id} already active");
        var after = player with
        {
            Teleports = [.. (player.Teleports ?? []).Where(t => t.PointId != point.Id), new PlayerTeleport(point.Id)],
        };
        var messages = new List<Outgoing>();
        if (point.RewardId == "drop_MapTransfer")
        {
            after = RewardSystem.AddRoleExp(data, after, MapTransferExp);
            messages.Add(new StateRpc(ExploreTipFn, w => w.Name(point.AreaId).Name("MapTransfer")));
            AddRoleExp(data, messages, player, after);
        }
        else if (point.RewardId == "drop_WertheimerTower")
        {
            after = RewardSystem.AddRoleExp(data, after, TowerExp);
            messages.Add(new StateRpc(ExploreTipFn, w => w.Name(point.AreaId).Name("WertheimerTower")));
            if (point.UnlockFogId.Length > 0) messages.Add(new StateRpc(UnlockFogFn, w => w.Text(point.UnlockFogId).Bool(true))); // opens the map with its animation
            AddRoleExp(data, messages, player, after);
        }
        return new Outcome(after, $"teleport {point.Id} activated", messages);
    }

    /// <summary>The client asks for each item that an enemy dropped; only rows of an enemy group are valid.</summary>
    static Outcome PickUp(GameDataManager data, PlayerProfile player, string group, string item, Random random)
    {
        if (!group.StartsWith("drop_mon_", StringComparison.OrdinalIgnoreCase)) return Outcome.Refuse($"{group} is not enemy loot");
        var loot = RewardSystem.Resolve(data, group, player.RoleLevel, AppraisalSystem.Current(data, player), random)?
            .Where(r => r.ItemId.Equals(item, StringComparison.OrdinalIgnoreCase)).Take(1).ToList();
        if (loot is not { Count: 1 }) return Outcome.Refuse($"{group} has no {item} at this level");
        var after = RewardSystem.Apply(data, player, loot);
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, player, after, MonsterDropReason, toast: true);
        return new Outcome(after, $"picked up {loot[0].Amount} {item}", messages);
    }

    /// <summary>ClientNotifyRoleExpChange, if the account experience changed.</summary>
    public static void AddRoleExp(GameDataManager data, List<Outgoing> messages, PlayerProfile before, PlayerProfile after)
    {
        if (before.RoleLevel == after.RoleLevel && before.RoleExp == after.RoleExp) return;
        long gained = after.RoleExp - before.RoleExp;
        for (int level = before.RoleLevel; level < after.RoleLevel; level++) gained += data.RoleLevels[level].UpgradeExp;
        messages.Add(new StateRpc(RoleExpFn, w => w.Int32(before.RoleLevel).Int32(after.RoleLevel).Int32((int)before.RoleExp).Int32((int)after.RoleExp)
            .Int32((int)gained).Int32(AppraisalSystem.Current(data, before)).Int32(AppraisalSystem.Current(data, after))));
    }
}
