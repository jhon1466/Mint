using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Oracle stones, chests, teleports and enemy loot (F-159). Pure, like <see cref="ProgressionSystem"/>.
/// Rewards come from the game tables; the messages and their order from the 27/12 capture.
/// </summary>
internal static class ExplorationSystem
{
    const int PlayerControllerChannel = 3, PlayerStateChannel = 4;
    public const int ActivateTeleportFn = 161, SetCurrentTeleportFn = 172, UnlockChestFn = 183, InteractFn = 203, AddDropItemFn = 562, LeaveDropItemFn = 757, EnemyLootFn = 242, ChestOpenedFn = 105, ChestUnlockedFn = 106;
    public const int FinishViewPointFn = 668;
    internal const int OpenChestType = 170, TurnEndType = 173, CaseInteractState = 14;
    internal const int InteractAnimationFn = 170, PickUpAnimation = 2; // of the character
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
    internal const string ViewMark = "viewpoint/", RewardMark = "explorereward/";
    public const int AreaRewardsFn = 683;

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
                {
                    var notice = args.Target;
                    if (target.Kind != "OracleStone" && SceneSeconds(actor) is > 0 and var seconds && Collect(data, player, target, random, finished) is { Player: not null })
                        return new Outcome(player, $"{target.Id}: scene of {seconds} s", [confirm, new SceneOrder(actor, seconds, p => Open(data, p, target, notice, random))]);
                    return target.Kind == "OracleStone" ? TakeStone(data, player, target, args.Target, session, random, [.. finished, confirm])
                        : Collect(data, player, target, random, [.. OpenNotice(args.Target), .. finished], args.Target) is { Player: not null } opened ? opened
                        : new Outcome(player, $"{target.Id} not opened: {Collect(data, player, target, random, finished).Description}", [confirm]);
                }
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
                {
                    // Its blueprint shows the helper that forces it for five seconds; then it asks to be opened.
                    string safe = actor;
                    return new Outcome(player, $"safe {actor} forced", [confirm, new SceneOrder(safe, SceneSeconds(safe), p => new Outcome(p, $"safe {safe} finished without asking", finished))]);
                }
                if (QuestSystem.WaitsForInteraction(data, player, actor))
                    return new Outcome(player, $"story interaction {actor} (option {option})", [.. finished, confirm,
                        // Petting this one is also a "pick up" in its blueprint (E-133).
                        .. args.Target is { } pet && actor.StartsWith("BP_Scaled_TwiTwi_Collection", StringComparison.OrdinalIgnoreCase) ? (Outgoing[])[new PawnActorReply(InteractAnimationFn, pet, WritePickUp)] : []]);
                return new Outcome(player, $"interaction without a system: {actor} (option {option})", [confirm]);
            }
            case (PlayerStateChannel, AddDropItemFn):
                return PickUp(data, player, args.Name(), args.Name(), session);
            case (PlayerStateChannel, LeaveDropItemFn):
            {
                string from = args.Text(), left = args.Name();
                foreach (string mark in session.Where(m => m.StartsWith($"{LootMark}{from}/", StringComparison.OrdinalIgnoreCase) && m.Split('/')[3].Equals(left, StringComparison.OrdinalIgnoreCase)).ToList()) session.Remove(mark);
                return new Outcome(player, $"{left} was left on the ground", []);
            }
            case (PlayerStateChannel, FinishViewPointFn):
                return FinishViewPoint(data, player, args.Name());
            case (PlayerStateChannel, AreaRewardsFn):
                return AreaRewards(data, player, args.Name(), random);
            default: return null;
        }
    }

    /// <summary>Points of an area whose rewards were taken: column 1 of MapExploreRec.</summary>
    public static int RewardsTaken(PlayerProfile player, string area) => (player.Collected ?? []).Where(c => c.StartsWith(RewardMark + area + "/", StringComparison.OrdinalIgnoreCase))
        .Select(c => int.Parse(c[(c.LastIndexOf('/') + 1)..], System.Globalization.CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max();

    /// <summary>
    /// ServerGetRewards(area): every reward above the points already paid that the area has reached, at once, as the
    /// official code does (RVA 0x84D8220).
    /// </summary>
    public static Outcome AreaRewards(GameDataManager data, PlayerProfile player, string area, Random random)
    {
        if (!data.World.ExploreRewards.TryGetValue(area, out var steps)) return Outcome.Refuse($"unknown area {area}");
        int taken = RewardsTaken(player, area), points = ExplorationProgress.Areas(player, data).FirstOrDefault(a => a.Area == area).Value;
        var ready = steps.Where(s => s.Points > taken && s.Points <= points).ToList();
        if (ready.Count == 0) return Outcome.Refuse($"area {area} has no reward that waits ({points} points, {taken} paid)");
        var rewards = new List<RewardSystem.Reward>();
        foreach (var step in ready)
        {
            if (RewardSystem.Resolve(data, step.Drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } some) return Outcome.Refuse($"drop {step.Drop} is not known");
            rewards.AddRange(some);
        }
        var noted = player with { Collected = [.. player.Collected ?? [], $"{RewardMark}{area}/{ready[^1].Points}"] };
        return EventSystem.Give(data, player, noted, RewardSystem.Merge(rewards), $"exploration of {area}: rewards up to {ready[^1].Points} points", _ => []);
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

    /// <summary>
    /// ClientTryStartInteractAnim(object, PickUp) to the character in play: each one has its own way to pick things up (E-133).
    /// Official capture 27/12: HunterBox (262.95) and CharacterUpBox (1275.06), in the same instant as the confirmation; never for ravens
    /// or the big chests. The blueprints say which objects use it: every box of the kind "Envir" inherits PickUp.
    /// </summary>
    internal static void WritePickUp(RpcWriter w, ulong guid) => w.Object(guid).Enum(PickUpAnimation, 3);

    static Outcome Collect(GameDataManager data, PlayerProfile player, Collectible target, Random random, Outgoing[] finished, ActorRef? actor = null, bool confirm = true)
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
        if (!stone && confirm) messages.Add(new ControllerRpc(ConfirmInteractFn, _ => { }));
        if (target.Kind == "Envir" && actor is not null) messages.Add(new PawnActorReply(InteractAnimationFn, actor, WritePickUp));
        ProgressionSystem.AddStacks(messages, player, after, stone ? OracleStoneReason : ChestReason, toast: true);
        return new Outcome(after, $"{target.Id} collected", messages);
    }

    /// <summary>
    /// InteractDuration of the blueprints: the dice chests (Lv2, Lv3 and Lv4_TreasureBox_Base) take six seconds while the character throws the
    /// die; the safes (Once_WorldSafeBox_Base, BP_WorldSafeBox_Base) five. The rest opens at once.
    /// </summary>
    public static float SceneSeconds(string actor) =>
        System.Text.RegularExpressions.Regex.IsMatch(actor, @"^Lv[234]_TreasureBox_", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? 6
        : System.Text.RegularExpressions.Regex.IsMatch(actor, @"^(BP_|Lv[234]_|Once_)WorldSafeBox_", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? 5 : 0;

    /// <summary>
    /// SendEnterStateRequestToClient(CaseInteract): [int32 0][float seconds][bool 0]. Official capture 27/12, 1312.19: the client plays the scene,
    /// says that the turn is over (common message 173) and asks to open the chest (170) 5.7 s after the interaction.
    /// </summary>
    public static void WriteScene(BitWriter w, float seconds, float time)
    {
        w.WriteBit(true);
        w.WriteBits(CaseInteractState, 7);
        w.WriteInt32(3);
        w.WriteByte(4); w.WriteInt32(0);
        w.WriteByte(10); w.WriteUInt32(BitConverter.SingleToUInt32Bits(seconds));
        w.WriteByte(1); w.WriteInt32(0);
        w.WriteInt32(0);  // no wrapped parameters
        w.WriteUInt32(BitConverter.SingleToUInt32Bits(time));
        w.WriteBits(1, 2); // decided by the server
        w.WriteBits(0, 2); // no prediction key
        w.WriteBit(true);
    }

    /// <summary>Common messages 170 (open this chest) and 173 (the die has stopped).</summary>
    public static Outcome? HandleCommon(GameDataManager data, PlayerProfile player, int type, RpcReader args, Random random)
    {
        if (type == TurnEndType) return new Outcome(player, "the turn of the scene is over", []);
        if (type != OpenChestType) return null;
        string actor = args.Actor();
        return data.World.ByActor.TryGetValue(actor, out var chest) && chest.Kind != "OracleStone" ? Open(data, player, chest, args.Target, random) : Outcome.Refuse($"chest {actor} is unknown");
    }

    /// <summary>End of the scene: opened, finished and the items. The confirmation was given when it began.</summary>
    static Outcome Open(GameDataManager data, PlayerProfile player, Collectible chest, ActorRef? actor, Random random) =>
        Collect(data, player, chest, random, [.. OpenNotice(actor), .. actor is null ? (Outgoing[])[] : [new ActorReply(PlayerControllerChannel, InteractFinishedFn, actor, (w, guid) => w.Object(guid).Int32(0))]], actor, confirm: false);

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

    /// <summary>What lies on the ground in this session: mark/enemy/group/item/amount.</summary>
    const string LootMark = "loot/";

    /// <summary>
    /// What an enemy leaves when it falls (F-348): the official server tells the client, which puts it on the ground and asks for each
    /// item when the player takes it. Null when that enemy leaves nothing.
    /// </summary>
    internal static (string Said, Outgoing Message)? Drop(GameDataManager data, PlayerProfile player, FallenEnemy enemy, CombatSystem.NetCharacter target, ISet<string> session, Random random)
    {
        if (data.LootOf(enemy) is not { } group) return null;
        if (RewardSystem.Resolve(data, group, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } some) return null;
        var items = RewardSystem.Merge(some).Select(r => (r.ItemId, r.Amount)).ToList();
        string id = Guid.NewGuid().ToString("N").ToUpperInvariant();
        foreach (var (item, amount) in items) session.Add($"{LootMark}{id}/{group}/{item}/{amount}");
        return ($"{group}: {string.Join(", ", items.Select(i => $"{i.ItemId} x{i.Amount}"))}", new StateRpc(EnemyLootFn, w => WriteLoot(w, items, target, id)));
    }

    /// <summary>ClientCharacterDeadDropItem: the items, the enemy as the fight names it, its actor (empty in the capture) and the id of this loot.</summary>
    internal static void WriteLoot(RpcWriter w, IReadOnlyList<(string ItemId, long Amount)> items, CombatSystem.NetCharacter target, string id)
    {
        w.Awards(items);
        w.Raw.WriteBit(true);
        w.Raw.WriteBitsFrom(target.Raw, target.Bits);
        w.Bool(false).Text(id);
    }

    /// <summary>The client asks for each item that an enemy dropped: only what lies on the ground is given, and once.</summary>
    static Outcome PickUp(GameDataManager data, PlayerProfile player, string group, string item, ISet<string> session)
    {
        var lying = session.Where(m => m.StartsWith(LootMark, StringComparison.OrdinalIgnoreCase)).Select(m => (Mark: m, Parts: m.Split('/'))).Where(m => m.Parts[3].Equals(item, StringComparison.OrdinalIgnoreCase)).ToList();
        if (lying.Count == 0) return Outcome.Refuse($"{item} of {group} is not on the ground");
        var (mark, parts) = lying.FirstOrDefault(m => m.Parts[2].Equals(group, StringComparison.OrdinalIgnoreCase), lying[0]);
        session.Remove(mark);
        List<RewardSystem.Reward> loot = [new(parts[3], long.Parse(parts[4], System.Globalization.CultureInfo.InvariantCulture))];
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
