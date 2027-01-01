using System.Buffers.Binary;
using K4os.Compression.LZ4;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// ClientQuestLoginSnapshot (F-217): the quests in progress, told in one message while the client is still loading. Actors ask for
/// the quest when they appear and never again (the boss of q110083 only wakes up then), so it has to be there before them.
/// Layout read from HTGame.exe (0x8bf7680, 0x8c08a30) and from the official messages.
/// </summary>
internal static class QuestSnapshot
{
    public const int Fn = 380;
    internal const byte InProgress = 2;
    const byte Version = 4, Lz4 = 1, StatusInProgress = 1;

    internal sealed record Objective(string Id, bool Completed, bool Optional, bool Failed, int Progress, int Needed, int WaitingDays = 0);
    internal sealed record Entry(string QuestId, int OnlineSeconds, IReadOnlyList<Objective> Objectives, byte Status = StatusInProgress);

    /// <summary>Null without quests in progress: the official server sends the empty ClientReliableQuestInfo then.</summary>
    public static StateRpc? Login(GameDataManager data, PlayerProfile player)
    {
        var quests = (player.Quests ?? []).Select(q => (Saved: q, Info: data.World.Quests.GetValueOrDefault(q.QuestId))).Where(q => q.Info is not null)
            .Select(q => new Entry(q.Info!.Id, 0, [.. q.Info.Objectives.Select(o =>
            {
                int done = q.Saved.Progress.GetValueOrDefault(o.Id);
                return new Objective(o.Id, done >= o.Amount, o.Optional, false, done, o.Amount);
            })])).ToList();
        if (quests.Count == 0) return null;
        string tracked = quests.FirstOrDefault(q => q.QuestId.Equals(player.TrackedQuest, StringComparison.OrdinalIgnoreCase))?.QuestId ?? "None";
        return Message(Pack(InProgress, Serialize(tracked, quests)));
    }

    /// <summary>Finished quests (ClientReliableSubmittedQuest): a bit that says whether there is a list, and the names.</summary>
    internal static StateRpc Submitted(IReadOnlyList<string> quests) => new(394, w =>
    {
        w.Raw.WriteBit(quests.Count > 0);
        if (quests.Count == 0) return;
        w.Raw.WriteUInt16((ushort)quests.Count);
        foreach (string quest in quests) RpcWriter.RawName(w.Raw, quest);
    });

    internal const byte ChapterKind = 1;

    /// <summary>
    /// How far each line of chapters is done, for the finished quests that do not fit in the list (F-354). The client counts as
    /// finished every quest of the line up to that place (HTGame.exe 0xA18B8D0), so it only goes as far as nothing is missing.
    /// </summary>
    internal static (List<(int Index, float Progress)> Lines, HashSet<string> Covered) Chapters(GameDataManager data, IReadOnlySet<string> done)
    {
        var lines = new List<(int, float)>();
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var chapters = data.World.Chapters.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var line in data.World.Quests.Values.Where(q => q.Order > 0 && chapters.ContainsKey(q.Mission)).GroupBy(q => chapters[q.Mission].Line, StringComparer.OrdinalIgnoreCase))
        {
            float reached = 0;
            foreach (var place in line.GroupBy(q => Place(chapters[q.Mission], q)).OrderBy(g => g.Key))
            {
                if (place.Any(q => q.Enabled && !done.Contains(q.Id))) break;
                reached = place.Key;
                covered.UnionWith(place.Select(q => q.Id));
            }
            if (reached > 0) lines.Add((data.World.Chapters.Last(c => c.Line.Equals(line.Key, StringComparison.OrdinalIgnoreCase)).Index, reached));
        }
        return (lines, covered);
    }

    internal static float Place(QuestChapter chapter, QuestInfo quest) => (float)(chapter.Value * 10000 + quest.Order);

    internal static StateRpc ChapterMessage(IReadOnlyList<(int Index, float Progress)> lines)
    {
        var o = new VehicleSystem.Bytes();
        o.Int(lines.Count);
        foreach (var (index, progress) in lines) o.Int(index).Int(BitConverter.SingleToInt32Bits(progress));
        return Message(Pack(ChapterKind, o.ToArray()));
    }

    internal static StateRpc Message(byte[] packet) => new(Fn, w =>
    {
        w.Raw.WriteBit(true);
        w.Raw.WriteUInt16((ushort)packet.Length);
        w.Raw.WriteBytes(packet);
    });

    /// <summary>Version, compression, size, CRC seeded with the kind, kind, LZ4 block and the size again.</summary>
    internal static byte[] Pack(byte kind, byte[] raw)
    {
        const int header = 11;
        var packet = new byte[header + LZ4Codec.MaximumOutputSize(raw.Length) + 4];
        packet[0] = Version;
        packet[1] = Lz4;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(2), raw.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(6), InventorySystem.MemCrc32(raw, kind));
        packet[10] = kind;
        int n = LZ4Codec.Encode(raw, packet.AsSpan(header), LZ4Level.L00_FAST);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(header + n), raw.Length);
        return packet[..(header + n + 4)];
    }

    /// <summary>Tracked quest, three more kinds of tracking that Mint does not use, and the quests.</summary>
    internal static byte[] Serialize(string tracked, IReadOnlyList<Entry> quests)
    {
        var o = new VehicleSystem.Bytes();
        Name(o, tracked);
        for (int i = 0; i < 3; i++) Name(o, "None");
        o.Int(quests.Count);
        foreach (var q in quests)
        {
            Name(o, q.QuestId);
            o.Byte(q.Status).Byte(0).Int(q.OnlineSeconds).Int(q.Objectives.Count);
            foreach (var b in q.Objectives)
            {
                Name(o, q.QuestId);
                Name(o, b.Id);
                o.Byte((byte)((b.Completed ? 1 : 0) | (b.Optional ? 2 : 0) | (b.Failed ? 4 : 0))).Int(b.Progress).Int(b.Needed).Int(b.WaitingDays);
            }
        }
        return o.ToArray();
    }

    /// <summary>None is a name that the engine knows (number 0); the others go as text and number.</summary>
    static void Name(VehicleSystem.Bytes o, string value)
    {
        if (value is "" or "None") { o.Byte(1).Byte(0); return; }
        var (text, number) = RpcWriter.SplitName(value);
        o.Byte(0).Text(text).Int(number);
    }

    /// <summary>Rebuilds the official messages from what they say: the content has to come out the same, byte by byte.</summary>
    internal static bool RunCapture(string path, Action<string> log)
    {
        int equal = 0, quests = 0;
        var rows = System.Text.Json.JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path))!;
        foreach (string row in rows)
        {
            byte[] packet = Convert.FromHexString(row);
            byte kind = packet[10];
            var raw = new byte[BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(2))];
            if (LZ4Codec.Decode(packet.AsSpan(11, packet.Length - 15), raw) != raw.Length) { log("  FAIL snapshot does not decompress"); continue; }
            var built = raw;
            if (kind == InProgress)
            {
                var (tracked, list) = Read(raw);
                quests += list.Count;
                built = Serialize(tracked, list);
            }
            // The LZ4 block may be cut in another way: header, size at the end and what comes out of it have to be the same.
            byte[] mine = Pack(kind, built), back = new byte[raw.Length];
            if (built.AsSpan().SequenceEqual(raw) && mine.AsSpan(0, 11).SequenceEqual(packet.AsSpan(0, 11)) && mine.AsSpan(mine.Length - 4).SequenceEqual(packet.AsSpan(packet.Length - 4)) &&
                LZ4Codec.Decode(mine.AsSpan(11, mine.Length - 15), back) == raw.Length && back.AsSpan().SequenceEqual(raw)) equal++;
            else log($"  FAIL snapshot of kind {kind}");
        }
        log($"quest snapshots {(equal == rows.Count && quests > 0 ? "PASS" : "FAIL")}: {equal}/{rows.Count} official messages equal, {quests} quests in progress");
        return equal == rows.Count && quests > 0;
    }

    internal static (string Tracked, List<Entry> Quests) Read(byte[] raw)
    {
        int at = 0;
        byte Byte() => raw[at++];
        int Int() { at += 4; return BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(at - 4)); }
        string Text()
        {
            if (Byte() == 1) { at++; return "None"; }
            int length = Int();
            string text = System.Text.Encoding.UTF8.GetString(raw, at, length - 1);
            at += length;
            int number = Int();
            return number == 0 ? text : $"{text}_{number - 1}";
        }
        string tracked = Text();
        for (int i = 0; i < 3; i++) Text();
        var quests = new List<Entry>();
        for (int n = Int(); n > 0; n--)
        {
            string id = Text();
            byte status = Byte();
            at++;
            int seconds = Int();
            var objectives = new List<Objective>();
            for (int k = Int(); k > 0; k--)
            {
                Text();
                string objective = Text();
                byte flags = Byte();
                objectives.Add(new(objective, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0, Int(), Int(), Int()));
            }
            quests.Add(new(id, seconds, objectives, status));
        }
        return (tracked, quests);
    }
}
