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
    public const int ActivateTeleportFn = 161, SetCurrentTeleportFn = 172, UnlockChestFn = 183, InteractFn = 203, AddDropItemFn = 562;
    internal const int ConfirmInteractFn = 128, InteractFinishedFn = 135, CommonToClientFn = 257, RemoveStoneIconFn = 400;
    const int RoleExpFn = 352, ExploreTipFn = 376, StoneTakenType = 83;
    const int MonsterDropReason = 13, ChestReason = 16, OracleStoneReason = 54;
    /// <summary>drop_MapTransfer is not in the client tables: the official server gave 50 account experience and no items.</summary>
    const int MapTransferExp = 50;

    /// <param name="unlockedChests">Chests that this session reported as unlocked (their guards are beaten).</param>
    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args,
        ISet<string> unlockedChests, Random random)
    {
        switch (channel, function)
        {
            case (PlayerControllerChannel, SetCurrentTeleportFn):
                return Outcome.Refuse("nothing to store"); // which teleport the player stands next to
            case (PlayerControllerChannel, ActivateTeleportFn):
                return ActivateTeleport(data, player, args.Name());
            case (PlayerControllerChannel, UnlockChestFn):
            {
                string actor = args.Actor();
                if (!data.World.ByActor.TryGetValue(actor, out var chest)) return Outcome.Refuse($"unknown chest {actor}");
                unlockedChests.Add(chest.Id);
                return Outcome.Refuse($"{chest.Id} unlocked, waiting for the player to open it");
            }
            case (PlayerControllerChannel, InteractFn):
            {
                string actor = args.Actor();
                int option = args.Int32();
                // The official server confirms every request; without the answer the client keeps waiting (F-190).
                var confirm = new ControllerRpc(ConfirmInteractFn, _ => { });
                Outgoing[] finished = args.Target is { } at ? [new ActorReply(PlayerControllerChannel, InteractFinishedFn, at, (w, guid) => w.Object(guid).Int32(option))] : [];
                if (data.World.ByActor.TryGetValue(actor, out var target))
                    return target.Kind == "OracleStone" ? TakeStone(data, player, target, args.Target, unlockedChests, random, [.. finished, confirm])
                        : Collect(data, player, target, unlockedChests, random, finished) is { Player: not null } opened ? opened
                        : new Outcome(player, $"{target.Id} not opened: {Collect(data, player, target, unlockedChests, random, finished).Description}", [confirm]);
                if (WorldFlagSystem.CouponOf(actor) is { } coupon)
                {
                    var taken = WorldFlagSystem.Set(data, player, coupon, true, DateTimeOffset.UtcNow, random);
                    return new Outcome(taken.Player ?? player, taken.Description, [.. finished, confirm, .. taken.Messages]);
                }
                return new Outcome(player, $"interaction without a system: {actor} (option {option})", [confirm]);
            }
            case (PlayerStateChannel, AddDropItemFn):
                return PickUp(data, player, args.Name(), args.Name(), random);
            default: return null;
        }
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
        var given = Collect(data, player, stone, session, random, []);
        return given.Player is null ? new Outcome(player, $"{given.Description}; it leaves", leave) // taken before Mint knew how to remove it
            : given with { Messages = [new StateRpc(ExploreTipFn, w => w.Name(stone.AreaId).Name("OracleStone")), .. leave, .. given.Messages] };
    }

    static Outcome Collect(GameDataManager data, PlayerProfile player, Collectible target, ISet<string> unlockedChests, Random random, Outgoing[] finished)
    {
        if ((player.Collected ?? []).Contains(target.Id, StringComparer.OrdinalIgnoreCase)) return Outcome.Refuse($"{target.Id} already collected");
        if (target.NeedUnlock && !unlockedChests.Contains(target.Id)) return Outcome.Refuse($"{target.Id} is still locked");
        if (RewardSystem.Resolve(data, target.DropId, player.RoleLevel, data.WorldLevel(player.RoleLevel), random) is not { } rewards)
            return Outcome.Refuse($"{target.Id}: reward {target.DropId} is not in the game tables");

        bool stone = target.Kind == "OracleStone";
        var after = RewardSystem.Apply(data, player, rewards) with { Collected = [.. player.Collected ?? [], target.Id] };
        var messages = new List<Outgoing>();
        if (!stone)
        {
            messages.Add(new ControllerRpc(ConfirmInteractFn, _ => { }));
            messages.Add(new StateRpc(ExploreTipFn, w => w.Name(target.AreaId).Name("TreasureBox")));
        }
        AddRoleExp(data, messages, player, after);
        messages.AddRange(finished);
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
        return new Outcome(after, $"teleport {point.Id} activated", messages);
    }

    /// <summary>The client asks for each item that an enemy dropped; only rows of an enemy group are valid.</summary>
    static Outcome PickUp(GameDataManager data, PlayerProfile player, string group, string item, Random random)
    {
        if (!group.StartsWith("drop_mon_", StringComparison.OrdinalIgnoreCase)) return Outcome.Refuse($"{group} is not enemy loot");
        var loot = RewardSystem.Resolve(data, group, player.RoleLevel, data.WorldLevel(player.RoleLevel), random)?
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
            .Int32((int)gained).Int32(data.WorldLevel(before.RoleLevel)).Int32(data.WorldLevel(after.RoleLevel))));
    }
}
