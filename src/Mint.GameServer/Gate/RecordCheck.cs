using System.Net.Sockets;
using System.Text.Json;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.Gate;

namespace Mint.GameServer.Gate;

/// <summary>Offline checks of the live record updates (F-161).</summary>
internal static class RecordCheck
{
    /// <summary>Logs in over loopback, changes the account and reads what the client would receive.</summary>
    public static async Task<bool> RunAsync(GameDataManager data, byte[] login, byte[] heartbeat, Action<string> log)
    {
        string path = Path.Combine(Path.GetTempPath(), $"mint-records-{Guid.NewGuid():N}.json");
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var db = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, starter: RewardSystem.DefaultStarter);
            db.Update("1000001", p => AccountSystem.ChooseRole(data, p, 0)); // the choice has its own check (role-check)
            string? player = null;
            var server = new GateServer(new GateOptions { Port = 0, GameData = data }, _ => { }, (uid, _) => player = uid, db);
            server.Start();
            _ = server.RunAsync(cts.Token);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", server.Port, cts.Token);
            var stream = tcp.GetStream();
            await GateFrame.WriteAsync(stream, login, cts.Token);
            int logins = 0;
            while (logins < 2)
                if (GateEnvelope.Parse(await GateFrame.ReadAsync(stream, cts.Token) ?? throw new EndOfStreamException()).MessageId == GateMessageId.PlayerData) logins++;

            async Task<List<(string Table, int Row, int Column, List<RecordValue> Values)>> Change(Func<PlayerProfile, PlayerProfile> change)
            {
                db.Update(player!, change);
                await server.PublishAsync(player!, cts.Token);
                await GateFrame.WriteAsync(stream, new GateEnvelope(GateMessageId.Heartbeat, null, heartbeat).Serialize(), cts.Token);
                var got = new List<(string, int, int, List<RecordValue>)>();
                while (true)
                {
                    var e = GateEnvelope.Parse(await GateFrame.ReadAsync(stream, cts.Token) ?? throw new EndOfStreamException());
                    if (e.MessageId == GateMessageId.HeartbeatReply) return got;
                    got.Add(RecordUpdate.Parse(e.MessageId, e.Payload));
                }
            }

            var teleport = data.TeleportPoints.Values.First(t => t.Id == "MapTransfer_00302");
            var got = await Change(p => p with { Teleports = [.. p.Teleports!, new PlayerTeleport(teleport.Id)] });
            Expect(got.Any(g => g.Table == "TeleportRecord" && g.Column == -1 && g.Values.Count == 5 && g.Values[0].Text == teleport.Id && g.Values[1].Int == 1), "teleport row");
            Expect(got.Any(g => g.Table == "MapExploreRec" && g.Column == 3 && g.Values[0].Int == 25), "exploration of the area");
            Expect(got.Any(g => g.Table == "MapExploreNumRec" && g.Column == -1 && g.Values[0].Text == "003MapTransfer"), "exploration count");
            Expect(got.Any(g => g.Table == "SimpleQuestRecord" && g.Column == 1 && g.Values[0].Int == 1), "guide task");

            var stones = data.World.Collectibles.Values.Where(c => c.Kind == "OracleStone" && c.AreaId == "003" && c.Index < 64).Take(2).ToList();
            got = await Change(p => p with { Collected = [stones[0].Id] });
            Expect(got.Any(g => g.Table == "StaticOracleStoneDataRec_003" && g.Column == -1 && g.Values[1].Int == 1L << stones[0].Index), "first stone of the area");
            got = await Change(p => p with { Collected = [stones[0].Id, stones[1].Id] });
            Expect(got.Any(g => g.Table == "StaticOracleStoneDataRec_003" && g.Column == 1 &&
                g.Values[0].Int == (1L << stones[0].Index | 1L << stones[1].Index)), "second stone of the area");
            got = await Change(p => p with { RoleLevel = 40 });
            Expect(got.Any(g => g.Table == "WorldLevel" && g.Values[0].Int == data.WorldLevel(40)), "world level");
            Expect((await Change(p => p)).Count == 0, "messages without a change");
            cts.Cancel();
        }
        finally { File.Delete(path); }
        foreach (string failure in failures) log($"  {failure}");
        log($"{(failures.Count == 0 ? "PASS" : "FAIL")} live records over a gate connection (teleport, map, stones, guide)");
        return failures.Count == 0;
    }

    /// <summary>Format check only: official messages [time, id, hex] are read and written again with the same content.</summary>
    public static bool RunCapture(string file, Action<string> log)
    {
        int same = 0, other = 0, unknown = 0;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
        foreach (var m in doc.RootElement.EnumerateArray())
        {
            uint id = m[1].GetUInt32();
            if (id is not (RecordUpdate.AddRow or RecordUpdate.SetCell or RecordUpdate.SetRow or RecordUpdate.SetProperty)) continue;
            try
            {
                var a = RecordUpdate.Parse(id, Convert.FromHexString(m[2].GetString()!));
                var b = RecordUpdate.Parse(id, id == RecordUpdate.SetProperty ? RecordUpdate.Property(1, a.Table, a.Values[0]) : id == RecordUpdate.SetCell
                    ? RecordUpdate.Cell(1, a.Table, a.Row, a.Column, a.Values[0]) : RecordUpdate.Row(1, a.Table, a.Row, a.Values));
                if (a.Table == b.Table && a.Row == b.Row && a.Column == b.Column && a.Values.SequenceEqual(b.Values)) same++; else other++;
            }
            catch (NotSupportedException) { unknown++; }
        }
        log($"{(other == 0 && same > 0 ? "PASS" : "FAIL")} official record updates read and rebuilt: {same} equal, {other} different, {unknown} with types that Mint does not send");
        return other == 0 && same > 0;
    }
}
