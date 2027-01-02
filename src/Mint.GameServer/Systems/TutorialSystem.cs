using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Order to take the player elsewhere: the client enters its LevelTransfer state, loads the place and moves there.</summary>
/// <param name="Silent">Only the change of map, without the order.</param>
internal sealed record TransferOrder(string Id, int LoadingType, TransferPoint Point, bool Silent = false) : Outgoing;

/// <summary>
/// What the client asks for while the story plays besides the quests themselves (F-171): moving to the next scene,
/// guides, walking pace and the player's name. Formats and order from the official tutorial of 27/12.
/// </summary>
internal static class TutorialSystem
{
    public const int RequestTransferFn = 215;                                              // PlayerController
    public const int ExitLevelFn = 767, UnloadLayerFn = 887;                              // PlayerState
    public const int MapTravelFn = 697;                                                   // PlayerState
    const int ClientSpecialLoadingFn = 186;
    internal const int MapTravelLoading = 1;
    public const int AddGuideFn = 569, GuideDoneFn = 687, NamingFn = 727, SetGaitFn = 827; // PlayerState
    const int ClientAddGuideFn = 219, ClientNamingSuccessFn = 342, ClientFinishedGuideFn = 461, ClientSetGaitFn = 493;

    // UHTCharacterStateManagerComponent, a component of every pawn.
    public const string StateComponentName = "StateManagerComponent";
    public const int RoomPairState = 49; // RoomPairBehavior: an action with a guest
    public const int StateFunctionCount = 8, BreakStateToServerFn = 4, EnterStateToClientFn = 5, EnterStateToServerFn = 6, LevelTransferState = 24, SelfieNormalWalkState = 15, SelfieWalkState = 20, SelfieDroneState = 22, VehicleCombatState = 57;
    const int MaxNameLength = 32;

    /// <summary>Answers that do not depend on the stored account.</summary>
    public static Outgoing? Echo(int channel, int function, RpcReader args)
    {
        if (channel != 4) return null;
        // Only the plain form [1][gait, 3 bits][three defaults]: the four official requests with a source are not understood.
        if (function == SetGaitFn && args.Left == 7 && args.Bool())
        {
            uint gait = (uint)args.Raw.ReadBits(3);
            return new StateRpc(ClientSetGaitFn, w =>
            {
                for (int i = 0; i < 2; i++) { w.Raw.WriteBit(true); w.Raw.WriteBits(gait, 3); }
            });
        }
        return null;
    }

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (channel == 3 && function == RequestTransferFn)
        {
            string id = args.Name();
            int type = args.Bool() ? (int)args.Raw.ReadBits(args.Left) : 0;
            return Transfer(data, id, type) is { } order
                ? new Outcome(player, $"transfer to {order.Id} (loading type {type})", [order])
                : Outcome.Refuse($"transfer {id} is unknown");
        }
        if (channel != 4) return null;
        if (function == MapTravelFn) return Travel(data, player, args.Text());
        if (function == ExitLevelFn)
        {
            // "Leave this map": the official server answers with the loading screen and the change of map, without an order (F-205).
            string id = args.Name(), map = QuestSystem.MapOf(player);
            int type = args.Bool() ? (int)args.Raw.ReadBits(args.Left) : 0;
            if (map == QuestSystem.BigWorld) return Outcome.Refuse("the player is already in the city");
            if (id == "None") id = ExitOf(data, map) ?? id;
            if (Transfer(data, id, type) is not { } order || order.Point.Level.Equals(map, StringComparison.OrdinalIgnoreCase)) return Outcome.Refuse($"{id} does not leave {map}");
            List<Outgoing> messages = [order with { Silent = true }];
            if (ExitLoading(data, map) is { } loading) messages.Insert(0, new StateRpc(ClientSpecialLoadingFn, w => w.Text(loading)));
            return new Outcome(player, $"leaving {map} to {id}", messages);
        }
        if (function == AddGuideFn)
        {
            // It came up: it does not come up again although the player leaves without finishing it (F-270).
            string guide = args.Name();
            var events = player.Events ?? PlayerEvents.Empty;
            var seen = events.Guides ?? [];
            return new Outcome(seen.Contains(guide) ? player : player with { Events = events with { Guides = [.. seen, guide] } },
                $"guide {guide} came up", [new StateRpc(ClientAddGuideFn, w => w.Name(guide))]);
        }
        if (function == GuideDoneFn)
        {
            string guide = args.Name();
            var done = player.FinishedGuides ?? [];
            return new Outcome(done.Contains(guide) ? player : player with { FinishedGuides = [.. done, guide] },
                $"guide {guide} finished", [new StateRpc(ClientFinishedGuideFn, w => w.Name(guide))]);
        }
        if (function == NamingFn)
        {
            string name = args.Text().Trim();
            if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl)) return Outcome.Refuse("the name is empty or too long");
            return new Outcome(player with { Name = name }, "player named", [new StateRpc(ClientNamingSuccessFn, w => w.Text(name))]);
        }
        return null;
    }

    /// <summary>
    /// Travel from the map to a phone booth, a tower or another point: the official server answers with the same order as in the story,
    /// with the camera of the point (two official travels, F-305). Only to points that the account has.
    /// </summary>
    static Outcome Travel(GameDataManager data, PlayerProfile player, string id)
    {
        if (!data.TeleportPoints.TryGetValue(id, out var point)) return Outcome.Refuse($"unknown teleport {id}");
        if (!point.DefaultActive && (player.Teleports ?? []).All(t => t.PointId != point.Id || t.Unlocked == 0)) return Outcome.Refuse($"{point.Id} is not active yet");
        if (point.Arrival is not { } place || !data.World.Levels.ContainsKey(place.Level)) return Outcome.Refuse($"nobody can travel to {point.Id}");
        return new Outcome(player, $"travel to {point.Id}", [new TransferOrder(point.Id, MapTravelLoading, place)]);
    }

    /// <summary>The loading screen whose name is that of the map: "DLC_filmorbit_map_Exit" for DLC_FilmOrbit_map_WP.</summary>
    static string? ExitLoading(GameDataManager data, string map)
    {
        static string Bare(string s) => s.StartsWith("DLC_", StringComparison.OrdinalIgnoreCase) ? s[4..] : s;
        return data.World.ExitLoadings.Where(l => Bare(map).StartsWith(Bare(l)[..^"_Exit".Length], StringComparison.OrdinalIgnoreCase)).MaxBy(l => l.Length);
    }

    /// <summary>"Leave" without saying where to: the way out that the tables name after the map, in the city.</summary>
    static string? ExitOf(GameDataManager data, string map) => data.World.Transfers
        .Where(t => t.Key.EndsWith("_Exit", StringComparison.OrdinalIgnoreCase) && t.Value.Level.Equals(QuestSystem.BigWorld, StringComparison.OrdinalIgnoreCase) &&
            map.StartsWith(t.Key[..^"_Exit".Length], StringComparison.OrdinalIgnoreCase)).MaxBy(t => t.Key.Length).Key;

    /// <summary>Null if the place is not in the tables or its map is not in the game files.</summary>
    public static TransferOrder? Transfer(GameDataManager data, string id, int loadingType) =>
        data.World.Transfers.TryGetValue(id, out var point) && data.World.Levels.ContainsKey(point.Level) ? new TransferOrder(id, loadingType, point) : null;

    /// <summary>
    /// SendEnterStateRequestToClient(FHTEnterStateRequest, true). Arguments: [level][transform][loading type][transfer id], and the
    /// rotation of the camera in the travels from the map. Twelve official orders have exactly this layout.
    /// </summary>
    public static void WriteOrder(BitWriter w, TransferOrder order, float time)
    {
        const byte int32 = 4, text = 12, rotator = 17;
        void Text(string value)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(value + "\0");
            w.WriteByte(text);
            w.WriteInt32(bytes.Length);
            w.WriteBytes(bytes);
        }
        w.WriteBit(true);
        w.WriteBits(LevelTransferState, 7);
        w.WriteInt32(order.Point.Camera is null ? 4 : 5);
        Text(order.Point.Level);
        Text(order.Point.Transform);
        w.WriteByte(int32);
        w.WriteInt32(order.LoadingType);
        Text(order.Id);
        if (order.Point.Camera is { } camera)
        {
            w.WriteByte(rotator);
            foreach (double angle in new[] { camera.Pitch, camera.Yaw, camera.Roll }) w.WriteUInt64(BitConverter.DoubleToUInt64Bits(angle));
        }
        w.WriteInt32(0);  // no wrapped parameters
        w.WriteUInt32(BitConverter.SingleToUInt32Bits(time));
        w.WriteBits(1, 2); // decided by the server
        w.WriteBits(0, 2); // no prediction key
        w.WriteBit(true);  // the server has already entered the state
    }
}
