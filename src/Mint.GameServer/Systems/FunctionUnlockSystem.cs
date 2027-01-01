using System.Net;
using System.Net.Sockets;
using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Unlocks client UI features (BigMap, Bag, CharacterMainform, CharacterFormation, LotteryMain,
/// Mall, MailMainForm, QuestPanel, etc.) via AHTPlayerState::ClientFunctionUnlock (1.5.5 fn=300).
/// </summary>
internal static class FunctionUnlockSystem
{
    /// <summary>
    /// Verified in HTGame.exe 1.5.5 AHTPlayerState NetRPC table (base offset +152):
    /// - Client_SyncSwitches: 38 + 152 = 190. Param: TArray&lt;FSwitchInfo(int32 SwitchType, int32 SwitchState)&gt;.
    /// - ClientFunctionUnlock: 148 + 152 = 300. Param: FName FunctionID.
    /// - ClientSyncFinishAndTrigGuideData: 294 + 152 = 446. Params: TArray&lt;FName&gt; InFinishGuidesArray, TArray&lt;FName&gt; InTrigGuidesArray.
    /// - ClientSyncFinishedGuide: 295 + 152 = 447. Param: FName InGuideID (appends 1 finished guide without overwriting).
    /// </summary>
    public const int ClientSyncSwitchesFn = 193;
    public const int ClientFunctionUnlockFn = 309;
    public const int ClientSyncFinishAndTrigGuideDataFn = 460;
    public const int ClientSyncFinishedGuideFn = 461;
    public const int PlayerStateFunctionCount = 907;

    /// <summary>
    /// Tutorials of the account via ClientSyncFinishAndTrigGuideData: the finished ones and those that already came up. The client
    /// adds what each message brings, so they go in batches that fit a packet. Each number of the channel is taken when its
    /// message leaves: the player already asks for things by then, and a repeated number is thrown away by the client (E-41).
    /// </summary>
    public static async Task SendGuidesAsync(
        UdpClient udp,
        IPEndPoint endpoint,
        ControlSessionState state,
        int playerStateChannel,
        Func<int> nextReliableSequence,
        IReadOnlyList<string> finished,
        IReadOnlyList<string> triggered,
        Func<int> getJitterClockMs,
        CancellationToken ct)
    {
        const int batchSize = 18; // 18 FNames + headers fit well under the 1024-byte UE packet limit.
        List<(string[] Finished, string[] Triggered)> batches = [.. finished.Chunk(batchSize).Select(c => (c, Array.Empty<string>())), .. triggered.Chunk(batchSize).Select(c => (Array.Empty<string>(), c))];
        if (batches.Count == 0) batches.Add(([], [])); // an account without guides gets one empty message
        foreach (var batch in batches)
        {
            var outgoing = state.ReserveActorPacket();
            var packet = ActorRpcPacket.Create(
                state.BasisPacket,
                outgoing.Sequence,
                outgoing.ClientAck,
                outgoing.ClientHistory,
                playerStateChannel,
                nextReliableSequence(),
                functionIndex: ClientSyncFinishAndTrigGuideDataFn,
                functionCount: PlayerStateFunctionCount,
                writeArgs: w =>
                {
                    foreach (var list in new[] { batch.Finished, batch.Triggered })
                    {
                        w.WriteBit(list.Length > 0);
                        if (list.Length == 0) continue;
                        w.WriteUInt16((ushort)list.Length);
                        foreach (string guide in list) WriteFName(w, guide);
                    }
                },
                jitterClockMs: getJitterClockMs(),
                frameTime: outgoing.FrameTime,
                firstPresenceBit: false);
            state.TrackReliablePacket(outgoing.Sequence, packet, Environment.TickCount64);
            await udp.SendAsync(packet, endpoint, ct);
            await Task.Delay(25, ct);
        }
    }

    /// <summary>
    /// Enables gameplay/UI feature switches via AHTPlayerState::Client_SyncSwitches (fn=190).
    /// The RPC carries the COMPLETE switch snapshot (official client log: one call, num=121,
    /// types 1..121), so it must be a single bunch: splitting it in batches makes the client
    /// keep only the last batch, leaving every feature below it locked ("Función bloqueada").
    /// </summary>
    public static async Task<int> SendSyncSwitchesAsync(
        UdpClient udp,
        IPEndPoint endpoint,
        ControlSessionState state,
        int playerStateChannel,
        int psNextSeq,
        Func<int> getJitterClockMs,
        CancellationToken ct,
        int totalSwitches = 121,
        int firstSwitchType = 1)
    {
        // 121 entries * 8 bytes + 2-byte count = 970 B, which matches the official ~988 B datagram
        // and stays below the UE5 1024-byte packet limit. Larger snapshots would need fragmentation.
        if (totalSwitches <= 0 || totalSwitches > 121)
            throw new ArgumentOutOfRangeException(nameof(totalSwitches));

        var outgoing = state.ReserveActorPacket();
        var packet = ActorRpcPacket.Create(
            state.BasisPacket,
            outgoing.Sequence,
            outgoing.ClientAck,
            outgoing.ClientHistory,
            playerStateChannel,
            psNextSeq,
            functionIndex: ClientSyncSwitchesFn,
            functionCount: PlayerStateFunctionCount,
            writeArgs: w =>
            {
                w.WriteUInt16((ushort)totalSwitches);
                for (int i = 0; i < totalSwitches; i++)
                {
                    w.WriteInt32(firstSwitchType + i); // SwitchType
                    w.WriteInt32(1);                   // SwitchState = enabled/unlocked
                }
            },
            jitterClockMs: getJitterClockMs(),
            frameTime: outgoing.FrameTime);
        state.TrackReliablePacket(outgoing.Sequence, packet, Environment.TickCount64);
        await udp.SendAsync(packet, endpoint, ct);
        return (psNextSeq + 1) & 0x3FF;
    }

    /// <summary>
    /// Sends one AHTPlayerState::ClientFunctionUnlock (fn=300) per FunctionUnlockDataTable row.
    /// The official backend does not need it (its quest/level state satisfies every row), but Mint's
    /// world state is synthetic, so the server asserts the unlock authoritatively. Packets are
    /// throttled (150 ms) because a dense ch4 reliable burst stalls the channel and the client's
    /// heartbeat times out; sequences are allocated per packet so the heartbeat can interleave.
    /// </summary>
    public static async Task<int> SendAllUnlocksAsync(
        UdpClient udp,
        IPEndPoint endpoint,
        ControlSessionState state,
        int playerStateChannel,
        Func<int> nextReliableSequence,
        IReadOnlyList<string> functionIds,
        Func<int> getJitterClockMs,
        CancellationToken ct,
        int delayMs = 150,
        Action<string>? log = null)
    {
        int sent = 0;
        int lastSeq = 0;
        foreach (string functionId in functionIds)
        {
            if (string.IsNullOrWhiteSpace(functionId)) continue;
            var outgoing = state.ReserveActorPacket();
            lastSeq = nextReliableSequence();
            var packet = ActorRpcPacket.Create(
                state.BasisPacket,
                outgoing.Sequence,
                outgoing.ClientAck,
                outgoing.ClientHistory,
                playerStateChannel,
                lastSeq,
                functionIndex: ClientFunctionUnlockFn,
                functionCount: PlayerStateFunctionCount,
                writeArgs: w => WriteFName(w, functionId),
                jitterClockMs: getJitterClockMs(),
                frameTime: outgoing.FrameTime);
            state.TrackReliablePacket(outgoing.Sequence, packet, Environment.TickCount64);
            await udp.SendAsync(packet, endpoint, ct);
            sent++;
            if (log is not null && sent % 25 == 0)
                log($"function unlocks: {sent}/{functionIds.Count}");
            if (delayMs > 0)
                await Task.Delay(delayMs, ct);
        }
        return (lastSeq + 1) & 0x3FF;
    }

    /// <summary>
    /// Quests a new account counts as done: the skipped prologue (q1000xx and q1100xx, F-49), out of the
    /// quests that unlock something.
    /// </summary>
    public static IReadOnlyList<string> SkippedPrologueQuests(GameDataManager data) =>
        data.PrologueSubmittedQuests.Where(q => q.StartsWith("q1000", StringComparison.Ordinal) || q.StartsWith("q1100", StringComparison.Ordinal)).ToList();

    /// <summary>Functions whose FunctionUnlockDataTable conditions the player meets. Conditions of systems Mint
    /// does not have yet count as not met.</summary>
    public static IReadOnlyList<string> UnlockedFunctions(GameDataManager data, PlayerProfile player)
    {
        bool Met(UnlockRequirement r) => r.Type switch
        {
            "PlayerLevel" => player.RoleLevel >= r.Value,
            "SpecifiedQuest" => QuestSystem.IsDone(player, r.Id),
            "TycoonLevel" => TycoonSystem.Level(player) >= r.Value,
            "PukalandLevel" => TycoonSystem.Level(player, TycoonSystem.Pukaland) >= r.Value,
            "OpenStore" => StoreSystem.Of(player).Brands.Any(b => b.Id == r.Id),
            "FishingLevel" => FishingSystem.Of(player).Level >= r.Value,
            "ItemGet" => (player.Forks ?? []).Any(f => string.Equals(f.ForkId, r.Id, StringComparison.OrdinalIgnoreCase)) ||
                         (player.Items ?? []).Any(i => string.Equals(i.ItemId, r.Id, StringComparison.OrdinalIgnoreCase)),
            _ => false,
        };
        return data.FunctionUnlockRules
            .Where(rule => rule.Requires.Count == 0 || (rule.Any ? rule.Requires.Any(Met) : rule.Requires.All(Met)))
            .Select(rule => rule.Id).ToList();
    }

    static void WriteFName(BitWriter w, string name) => RpcWriter.RawName(w, name);
}
