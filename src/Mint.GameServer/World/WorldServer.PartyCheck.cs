using System.Net;
using System.Net.Sockets;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

public sealed partial class WorldServer
{
    /// <summary>
    /// Runs live team changes against a loopback sink: every playable character joins the party once, then the
    /// controlled character is removed. Checks the resulting party, the stored team and the reliable sequence
    /// of every channel (a gap would stall the client). Uses a throw-away database.
    /// </summary>
    internal static async Task<bool> RunPartyCheckAsync(GameDataManager gameData, Action<string> log)
    {
        string path = Path.Combine(Path.GetTempPath(), $"mint-party-{Guid.NewGuid():N}.json");
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        sink.Client.ReceiveBufferSize = 4 << 20;
        var lines = new List<string>();
        try
        {
            var options = new WorldReplicationOptions
            {
                GameData = gameData,
                Database = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path),
            };
            options.SetPlayerUid("check");
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var server = new WorldServer(0, line => { lock (lines) lines.Add(line); }, options) { _udp = udp, _pawnLoadDelay = TimeSpan.Zero };
            var roster = options.GetOwnedCharacters();
            const int baseSequence = 1020; // close to the 1024 wrap on purpose
            var session = new WorldSession((IPEndPoint)sink.Client.LocalEndPoint!, new ControlSessionState(1, 1, 1, new byte[16]), 1)
            {
                Roster = roster, BaseReliableSequence = baseSequence, Formations = options.GetFormations(), ActivePawnGuid = 6,
                FormationPawns = Enumerable.Range(0, 4).Select(i =>
                    new FormationPawnEntry(i == 0 ? 5 : 7 + i, i == 0 ? 6ul : (ulong)(10 + i * 2), roster[i].CharacterId, 1, (uint)(i + 1))).ToList(),
            };

            async Task RequestAsync(int function, Action<BitWriter> write)
            {
                var w = new BitWriter();
                write(w);
                await server.HandleFormationAsync(session, function, new BitReader(w.ToRawBytes()), w.Position);
                await session.PartyGate.WaitAsync(); // the world part runs in the background
                session.PartyGate.Release();
            }

            bool ok = true;
            for (int i = 4; i < roster.Count; i++)
            {
                uint serial = (uint)(i + 1);
                await RequestAsync(FormationSystem.ServerCharacterChangeFormationFn, w =>
                {
                    w.WriteBit(true); w.WriteUInt32(1); w.WriteUInt32(serial);
                    w.WriteBit(false);
                    w.WriteBit(true); w.WriteInt32(1);
                });
                ok &= session.FormationPawns.Count == 4 && session.FormationPawns[1].CharacterId == roster[i].CharacterId;
            }
            // Remove the controlled leader: control must move to another member.
            await RequestAsync(FormationSystem.ServerCharacterUnEquipFormationFn, w => { w.WriteBit(false); w.WriteBit(false); });
            ok &= session.FormationPawns.Count == 3 && session.ActivePawnGuid == session.FormationPawns[0].ActorGuid;
            var saved = options.GetPlayerProfile()!;
            ok &= saved.Formation!.SequenceEqual(session.FormationPawns.Select(p => p.CharacterId)) &&
                  saved.ActiveCharacterId == session.FormationPawns[0].CharacterId;

            string? problem;
            lock (lines) problem = lines.FirstOrDefault(l => l.Contains("failed") || l.Contains("rejected") || l.Contains("no ability"));
            if (problem is not null) log($"  {problem}");
            ok &= problem is null;

            await Task.Delay(100);
            var arrivals = new List<byte[]>();
            var (packets, largest, closed, sequencesOk) = await ReadSinkAsync(sink, baseSequence, log, seen: arrivals);
            ok &= sequencesOk;
            // The client has no uses of the skill of Chiichan until the server tells them (F-306).
            var uses = new BitWriter();
            new AbilitySystem.SkillUses().Message(server.UseSeconds, null)(uses);
            if (roster.Skip(4).Any(c => c.CharacterId == "1073") && FirstWith(arrivals, uses) < 0) { log("  FAIL Chiichan came without the uses of her skill"); ok = false; }
            // Every character that came and left takes its weapon away with it.
            int weapons = roster.Skip(4).SkipLast(1).Count(c => gameData.Weapons.ContainsKey(c.CharacterId));
            ok &= closed == roster.Count - 4 + 1 + weapons && packets > 0 && weapons > 0;
            // The abyss (F-254) brings each of its teams into the world and gives the own one back, without touching the saved team.
            var own = session.FormationPawns.Select(p => p.CharacterId).ToList();
            var strangers = roster.Select(c => c.CharacterId).Except(own).Take(4).ToList();
            async Task AbyssAsync(int type, params Wrapper[] values)
            {
                var w = new BitWriter();
                new RpcWriter(w).Enum(type, 5).Wrappers(values);
                await server.ApplyAsync(session, "abyss", player => server.RunAbyss(session, gameData, player, 4, AbyssSystem.RequestFn, new RpcReader(new BitReader(w.ToRawBytes()), w.Position)));
                await Task.Delay(150);
                await session.PartyGate.WaitAsync();
                session.PartyGate.Release();
            }
            bool World(IEnumerable<string> who) => session.FormationPawns.Select(p => p.CharacterId).SequenceEqual(who) && session.FormationPawns.Any(p => p.ActorGuid == session.ActivePawnGuid);
            PlayerAbyssTeam Half(int half) => new([.. strangers.Skip(half * 2 - 2).Take(2).Select((id, i) => new PlayerAbyssMember(i, id))], "None", half);
            string season = gameData.Abyss.Seasons.Keys.First(s => s != "Abyss_Common" && AbyssSystem.Open(gameData, s, DateTimeOffset.UtcNow));
            await AbyssAsync(1, Wrapper.Name(season), Wrapper.Int32(1), AbyssSystem.Teams([Half(1), Half(2)]));
            bool teams = World(strangers.Take(2));
            await AbyssAsync(4);
            await AbyssAsync(3);
            for (int i = 0; i < 20 && session.Abyss is { Fighting: true }; i++)
                await server.ApplyAsync(session, "abyss", player => AbyssSystem.Defeated(gameData, player, session.Abyss!, 50, server.ServerClock, DateTimeOffset.UtcNow, Random.Shared));
            await AbyssAsync(15);
            await AbyssAsync(14);
            teams &= World(strangers.Skip(2)) && session.Abyss is { Fighting: true, Half: 2 };
            await AbyssAsync(12);
            teams &= World(own) && options.GetPlayerProfile()!.Formation!.SequenceEqual(own);
            var swaps = await ReadSinkAsync(sink, baseSequence, log);
            if (!teams || !swaps.Ok) log($"  teams of the abyss: {string.Join(",", session.FormationPawns.Select(p => p.CharacterId))} own {string.Join(",", own)}");
            ok &= teams && swaps.Ok;
            // Another team can be filled, used and left again (E-59).
            var first = session.Party.ToList();
            await RequestAsync(FormationSystem.ServerCharacterEquipFormationFn, w => { w.WriteBit(true); w.WriteUInt32(1); w.WriteUInt32(session.SerialOf(first[1])); w.WriteBit(true); w.WriteInt32(5); });
            bool others = World(first) && session.Formations.Formations.Count == 6;
            await RequestAsync(FormationSystem.ServerActiveCharacterFormationFn, w => { w.WriteBit(true); w.WriteInt32(5); });
            others &= World([first[1]]) && options.GetPlayerProfile() is { ActiveFormation: 5 } sixth && sixth.ActiveCharacterId == first[1];
            await RequestAsync(FormationSystem.ServerActiveCharacterFormationFn, w => w.WriteBit(false));
            others &= World(first);
            // Fifteen full teams with long names need several packets.
            session.Formations = new([.. Enumerable.Repeat(new PlayerFormation(new string('W', 64), [.. roster.Take(4).Select(c => c.CharacterId)]), 15)], 0);
            await server.SendFormationsAsync(session, CancellationToken.None);
            await Task.Delay(50);
            var changes = await ReadSinkAsync(sink, baseSequence, log);
            if (!others || !changes.Ok || changes.Largest > 1200) log($"  other teams: {string.Join(",", session.FormationPawns.Select(p => p.CharacterId))}, largest {changes.Largest}");
            ok &= others && changes.Ok && changes.Largest <= 1200;
            log($"{(ok ? "PASS" : "FAIL")} live party changes ({roster.Count} characters, {packets} packets, {closed} pawns removed, largest {largest} B)");
            return ok;
        }
        finally { File.Delete(path); }
    }

    /// <summary>Position of the first packet that carries these bits, at any alignment; -1 if none does.</summary>
    static int FirstWith(List<byte[]> packets, BitWriter wanted)
    {
        static string Bits(byte[] bytes, int count) => string.Create(count, bytes, (span, b) => { for (int i = 0; i < span.Length; i++) span[i] = (b[i >> 3] >> (i & 7) & 1) == 1 ? '1' : '0'; });
        string bits = Bits(wanted.ToRawBytes(), wanted.Position);
        return packets.FindIndex(p => Bits(p, p.Length * 8).Contains(bits, StringComparison.Ordinal));
    }

    /// <summary>Per channel, reliable sequences must be consecutive.</summary>
    /// <param name="together">Several tasks were sending at once: neighbours may arrive changed, like over any network, but none may be missing.</param>
    static async Task<(int Packets, int Largest, int Closed, bool Ok)> ReadSinkAsync(UdpClient sink, int baseSequence, Action<string> log, bool together = false, List<byte[]>? seen = null)
    {
        const int Near = 16;
        var waiting = new Dictionary<int, HashSet<int>>();
        var next = new Dictionary<int, int>();
        int packets = 0, largest = 0, closed = 0;
        bool ok = true;
        while (sink.Available > 0)
        {
            byte[] packet = (await sink.ReceiveAsync()).Buffer;
            seen?.Add(packet);
            packets++;
            largest = Math.Max(largest, packet.Length);
            var r = new BitReader(packet);
            r.ReadBits(6); r.ReadUInt32(); r.ReadUInt32(); r.ReadBit(); r.ReadBits(10); r.ReadBit(); r.ReadByte();
            bool control = r.ReadBit(), open = control && r.ReadBit(), close = control && r.ReadBit();
            if (close) { r.ReadBits(4); closed++; }
            r.ReadBit();
            if (!r.ReadBit()) continue; // unreliable
            int channel = (int)r.ReadPackedUInt32();
            r.ReadBits(3);
            int sequence = (int)r.ReadBits(10);
            if (together && !open && next.TryGetValue(channel, out int wanted) && sequence != wanted && ((sequence - wanted) & 0x3FF) <= Near)
            {
                if (!waiting.TryGetValue(channel, out var early)) waiting[channel] = early = [];
                early.Add(sequence);
                continue;
            }
            if (open && sequence != baseSequence || next.TryGetValue(channel, out int expected) && sequence != expected)
            {
                log($"  channel {channel}: sequence {sequence}");
                ok = false;
            }
            next[channel] = (sequence + 1) & 0x3FF;
            while (waiting.TryGetValue(channel, out var kept) && kept.Remove(next[channel])) next[channel] = (next[channel] + 1) & 0x3FF;
        }
        foreach (var (channel, left) in waiting.Where(w => w.Value.Count > 0))
        {
            log($"  channel {channel}: {next[channel]} never came");
            ok = false;
        }
        return (packets, largest, closed, ok);
    }

    /// <summary>Runs the whole world entry for a new account and for a sandbox one, without a client.</summary>
    internal static async Task<bool> RunEntryCheckAsync(GameDataManager gameData, Action<string> log)
    {
        var results = await Task.WhenAll(EntryAsync(RewardSystem.DefaultStarter, 1), EntryAsync(RewardSystem.DefaultStarter, 1, sex: 1), EntryAsync(null, 4), EntryAsync(RewardSystem.DefaultStarter, 4, map: "DLC_FilmOrbit_map_WP"));
        return results.All(r => r);

        async Task<bool> EntryAsync(StarterKit? starter, int partySize, int sex = 0, string? map = null)
        {
            string path = Path.Combine(Path.GetTempPath(), $"mint-entry-{Guid.NewGuid():N}.json");
            using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            sink.Client.ReceiveBufferSize = 4 << 20;
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var lines = new List<string>();
            try
            {
                var options = new WorldReplicationOptions
                {
                    GameData = gameData,
                    Database = new PlayerDatabase("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, starter: starter),
                };
                options.SetPlayerRoleId(1);
                options.SetPlayerUid("check");
                if (starter is not null)
                {
                    options.Database.Update("check", p => AccountSystem.ChooseRole(gameData, p, sex));
                    options.Database.Update("check", p => RewardSystem.Apply(gameData, p, [new("Gold", 10000), new("CharacterUpMaterial_lv1", 3)]));
                }
                if (map is not null) options.Database.SaveMap("check", map, gameData.World.Transfers["DLC_FilmOrbit_Entrance"].Transform);
                // Entering again in the middle of the last fight (F-217).
                if (map is not null)
                    options.Database.Update("check", p => p with { TutorialSkipped = false, TrackedQuest = "q110083", CompletedQuests = ["q110081"], Quests = [new PlayerQuest("q110083", [], 0)] });
                var server = new WorldServer(0, line => { lock (lines) lines.Add(line); }, options) { _udp = udp };
                var endpoint = (IPEndPoint)sink.Client.LocalEndPoint!;
                var state = new ControlSessionState(1, 1, 1, new byte[16]);
                byte[] cookie = new byte[20];
                server._connected[endpoint] = cookie;
                server._controlStates[endpoint] = state;
                await server.SendInitialReplicationAsync(endpoint, state, CancellationToken.None);
                await Task.Delay(100);
                var sent = new List<byte[]>();
                var (packets, largest, _, ok) = await ReadSinkAsync(sink, ControlPacket.FirstReliableSequence(cookie), log, seen: sent);
                // The main screen writes the notice only when it is made, so it has to come before the unlocks of the menus (F-308).
                BitWriter notice = new(), unlock = new();
                NoticeSystem.Beside().Args(new RpcWriter(notice));
                unlock.WriteBytes(System.Text.Encoding.ASCII.GetBytes(options.GetUnlockedFunctions()[0]));
                int noticeAt = FirstWith(sent, notice), unlockAt = FirstWith(sent, unlock);
                if (noticeAt < 0 || unlockAt < noticeAt) { log($"  FAIL notice in packet {noticeAt}, first menu in {unlockAt}"); ok = false; }
                ok &= server._sessions.TryGetValue(endpoint, out var session) && session.InitialSyncComplete &&
                      session.FormationPawns.Count == partySize && session.FormationPawns.All(p => session.Weapons.ContainsKey(p.ActorGuid) == gameData.Weapons.ContainsKey(p.CharacterId)) && session.Map == (map ?? QuestSystem.BigWorld) &&
                      session.FormationPawns[0].CharacterId == options.GetOwnedCharacters()[0].CharacterId;
                string? problem;
                lock (lines) problem = lines.FirstOrDefault(l => l.Contains("failed") || l.Contains("no ability"));
                if (problem is not null) { log($"  {problem}"); ok = false; }
                if (map is not null)
                {
                    int told, ready;
                    lock (lines) (told, ready) = (lines.FindIndex(l => l.Contains("quests in progress told: q110083")), lines.FindIndex(l => l.Contains("possession sent")));
                    int hour;
                    lock (lines) hour = lines.FindIndex(l => l.Contains("hour of the day told"));
                    if (hour < 0 || hour > told) { log($"  FAIL hour told at {hour}, quests at {told}: a quest that holds the hour makes the client drop it"); ok = false; }
                    if (told < 0 || ready < told) { log($"  FAIL quests told at {told}, character at {ready}"); ok = false; }
                }
                log($"{(ok ? "PASS" : "FAIL")} world entry, {(starter is null ? "sandbox" : "new")} account {options.GetOwnedCharacters()[0].CharacterId} on {options.EntryLevel.Package} ({partySize}-character party, {packets} packets, largest {largest} B, {options.GetUnlockedFunctions().Count} menus)");
                return ok;
            }
            finally { File.Delete(path); }
        }
    }
}
