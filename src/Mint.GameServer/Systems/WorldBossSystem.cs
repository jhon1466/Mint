using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>Row of DT_GameplayEntrance: a place that the client asks for when the player comes near its door.</summary>
public sealed record GameplayEntrance(string Id, IReadOnlyList<(string Map, string Layer)> Layers, IReadOnlyList<SceneCondition> Conditions, string Entry);

/// <summary>Row of DT_MonsterDropBox: the box that a boss of the world leaves.</summary>
/// <param name="Spawner">Where the boss comes out, as the fight names it.</param>
/// <param name="Point">The same point as the tables write it.</param>
/// <param name="Seconds">How long the box stays: until ten seconds before the boss can come back.</param>
public sealed record BossBox(string Id, string Spawner, string Point, string Body, TransferPoint At, string Drop, string Stamina, int Cost, int Limit, int Seconds, string Area, string Exit);

/// <summary>What the client has asked for in this session.</summary>
public sealed class GameplayVisits
{
    /// <summary>Layers turned on by gameplay.</summary>
    public Dictionary<string, List<string>> Open { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Where the player is fighting. Its place stays until they come out.</summary>
    public string? Inside { get; set; }
    /// <summary>The client has let go of the place while the player was inside.</summary>
    public bool Owed { get; set; }
}

/// <summary>
/// Bosses of the world (F-361, F-362): the door that loads the place of the fight, the way in, and the box with the reward. From the
/// server code that the game carries: 0x8419880 (747), 0x84199A0 (886), 0x8418AC0 (634) and 0xA063F50 (the box).
/// </summary>
internal static class WorldBossSystem
{
    public const int VisitFn = 747, LeaveFn = 886, EnterFn = 634, CommonFn = 614, VisitedFn = 205, LeftFn = 299;
    /// <summary>"Yes" in the window of the box (0x9A9C123).</summary>
    public const int ClaimType = 75;
    const int LoadingType = 4, Reason = 0x16;
    const string Claimed = "BossBox:";
    public const string Kills = "WorldBossKills";

    /// <summary>The id as the official records write it ("Boss_15_BP_WorldBoss").</summary>
    public static string RecordId(BossBox box) => "B" + box.Id[1..];

    public static IEnumerable<(BossBox Box, int Times)> Boxes(GameDataManager data, PlayerProfile player) =>
        data.World.BossBoxes.Values.Select(b => (b, (int)TycoonSystem.Count(player, Claimed + b.Id))).Where(b => b.Item2 > 0);

    static void Visit(RpcWriter w, string id, byte[] visit)
    {
        w.Name(id);
        w.Raw.WriteBit(true);
        w.Raw.WriteBytes(visit);
    }

    static List<string> LayersOf(GameplayEntrance place, string map) =>
        [.. place.Layers.Where(l => l.Map.Equals(map, StringComparison.OrdinalIgnoreCase)).Select(l => l.Layer)];

    /// <param name="on">Layers that are already there for another reason; they are not this door's to take away.</param>
    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, GameplayVisits visits, IReadOnlyCollection<string> on, DateTimeOffset now)
    {
        if (channel != 4 || function is not (VisitFn or LeaveFn or EnterFn)) return null;
        int start = args.Raw.Position;
        string id = args.Name();
        if (!data.World.Gameplays.TryGetValue(id, out var place)) return Outcome.Refuse($"gameplay {id} is not in the tables");
        if (function == EnterFn)
        {
            if (place.Entry.Length == 0) // the anomalies answer it
            {
                args.Raw.Position = start;
                (visits.Inside, visits.Owed) = (place.Id, false);
                return null;
            }
            if (!place.Conditions.All(c => SceneSystem.Holds(data, player, c, now))) return Outcome.Refuse($"gameplay {id} is not open yet");
            if (TutorialSystem.Transfer(data, place.Entry, LoadingType) is not { } way) return Outcome.Refuse($"gameplay {id}: no way in");
            (visits.Inside, visits.Owed) = (place.Id, false);
            return new Outcome(player, $"gameplay {id}: in by {place.Entry}", [way]);
        }
        if (!args.Raw.ReadBit()) return Outcome.Refuse($"gameplay {id}: no visit");
        byte[] visit = args.Raw.ReadBytes(16);
        if (function == VisitFn)
        {
            if (!place.Conditions.All(c => SceneSystem.Holds(data, player, c, now))) return Outcome.Refuse($"gameplay {id} is not open yet");
            var messages = new List<Outgoing>();
            if (!visits.Open.ContainsKey(place.Id))
            {
                var mine = LayersOf(place, QuestSystem.MapOf(player)).Where(l => !on.Contains(l, StringComparer.OrdinalIgnoreCase)).ToList();
                visits.Open[place.Id] = mine;
                messages.AddRange(mine.Select(l => QuestSystem.Layer(l, QuestSystem.LayerActive)));
            }
            messages.Add(new StateRpc(VisitedFn, w => { Visit(w, place.Id, visit); w.Bool(true); }));
            return new Outcome(player, $"gameplay {id}: its place is ready", messages);
        }
        bool pendingOnly = args.Bool();
        // The official client knows that the player is inside and does not ask; Mint cannot tell it, so the place waits for them to come out.
        if (pendingOnly && visits.Open.ContainsKey(place.Id)) return new Outcome(player, $"gameplay {id}: stays", []);
        bool inside = place.Id.Equals(visits.Inside, StringComparison.OrdinalIgnoreCase);
        if (inside) visits.Owed = true;
        return new Outcome(player, $"gameplay {id}: {(inside ? "kept, the player is inside" : "gone")}",
            [.. inside ? [] : Close(data, player, visits, place.Id, now), new StateRpc(LeftFn, w => Visit(w, place.Id, visit))]);
    }

    static List<Outgoing> Close(GameDataManager data, PlayerProfile player, GameplayVisits visits, string id, DateTimeOffset now)
    {
        if (!visits.Open.Remove(id, out var layers)) return [];
        var needed = SceneSystem.States(data, player, now); // what an anomaly in progress keeps on
        return [.. layers.Where(l => needed.GetValueOrDefault(l) == 0).Select(l => QuestSystem.Layer(l, QuestSystem.LayerInactive))];
    }

    /// <summary>The player has been sent out of the fight of a boss: what the client had let go of goes away.</summary>
    public static List<Outgoing> Sent(GameDataManager data, PlayerProfile player, GameplayVisits visits, string where, DateTimeOffset now) =>
        data.World.BossBoxes.Values.Any(b => b.Exit.Equals(where, StringComparison.OrdinalIgnoreCase)) ? Left(data, player, visits, now) : [];

    /// <summary>The player is no longer inside (also 659).</summary>
    public static List<Outgoing> Left(GameDataManager data, PlayerProfile player, GameplayVisits visits, DateTimeOffset now)
    {
        if (visits.Inside is not { } id) return [];
        bool owed = visits.Owed;
        (visits.Inside, visits.Owed) = (null, false);
        return owed ? Close(data, player, visits, id, now) : [];
    }

    public static PlayerProfile Defeated(GameDataManager data, PlayerProfile player, IEnumerable<FallenEnemy> fallen)
    {
        int bosses = fallen.Count(f => data.World.BossBoxes.ContainsKey(f.Spawner));
        return bosses == 0 ? player : TycoonSystem.Add(player, Kills, bosses);
    }

    /// <summary>The reward of a box: energy for what its table pays.</summary>
    public static Outcome Claim(GameDataManager data, PlayerProfile player, BossBox box, DateTimeOffset now, Random random)
    {
        int times = (int)TycoonSystem.Count(player, Claimed + box.Id);
        if (box.Limit > 0 && times >= box.Limit) return new Outcome(player, $"{box.Id}: no more rewards", [CloneSystem.Tip("ui_monster_drop_box_receive_limit")]);
        if (box.Cost > 0 && (!data.City.Stamina.ContainsKey(box.Stamina) || CityStaminaSystem.Now(data, player, box.Stamina, now).Value < box.Cost))
            return new Outcome(player, $"{box.Id}: it takes {box.Cost} of {box.Stamina}", [CloneSystem.Tip("ui_clone_award_stamina_not_enough")]);
        if (RewardSystem.Resolve(data, box.Drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { Count: > 0 } some) return Outcome.Refuse($"drop {box.Drop} is not known");
        var rewards = RewardSystem.Merge(some);
        var messages = new List<Outgoing>();
        var paid = TycoonSystem.Add(box.Cost > 0 ? CityStaminaSystem.Consume(data, player, box.Stamina, box.Cost, now, messages).Player : player, Claimed + box.Id);
        var after = RewardSystem.Apply(data, paid, rewards);
        messages.Add(ProgressionSystem.Popup(rewards));
        ExplorationSystem.AddRoleExp(data, messages, paid, after);
        ProgressionSystem.AddStacks(messages, paid, after, Reason);
        return new Outcome(after, $"box of {box.Id}, {box.Cost} stamina: {string.Join(", ", rewards.Select(r => $"{r.ItemId} x{r.Amount}"))}", messages);
    }
}
