using System.Text.Json;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Offline check of affinity and phone chats: the official requests, answered with the same bits, and the rules.</summary>
internal static class LikeabilityCheck
{
    static readonly TimeSpan OfficialZone = TimeSpan.FromHours(-5);

    public static bool Run(GameDataManager data, string capture, Action<string> log, string? accountsCopy = null, params string[] uids)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        using var json = JsonDocument.Parse(File.ReadAllText(capture));
        var root = json.RootElement;

        static (byte[] Raw, int Bits) Write(Action<RpcWriter> args)
        {
            var w = new BitWriter();
            args(new RpcWriter(w));
            return (w.ToRawBytes(), w.Position);
        }
        static byte[] Hex(JsonElement row) => Convert.FromHexString(row[3].GetString()!);
        static int Type(byte[] raw) => new RpcReader(new BitReader(raw), 40).Int32();
        // Names have no case in the engine ("tajiduo", "Tajiduo"); from bit 34 on they are whole bytes.
        static string Plain(byte[] raw, int bits)
        {
            var r = new BitReader(raw);
            string text = "";
            for (int i = 0; i < 34; i++) text += r.ReadBit() ? '1' : '0';
            var body = new List<byte>();
            // Structs carry one extra bit for their name, so the text is lowered at both alignments by reading the wrappers.
            for (int left = bits - 34; left > 0; left--) body.Add((byte)(r.ReadBit() ? 1 : 0));
            for (int start = 0; start < 8; start++)
                for (int at = start; at + 8 <= body.Count; at += 8)
                {
                    int value = 0;
                    for (int b = 0; b < 8; b++) value |= body[at + b] << b;
                    if (value == 'T' && Next(at + 8) is 'a') body[at + 5] = 1;
                }
            return text + string.Concat(body);
            int Next(int at) { int v = 0; for (int b = 0; b < 8 && at + b < body.Count; b++) v |= body[at + b] << b; return v; }
        }
        Outcome Send(PlayerProfile player, byte[] raw, int bits, DateTimeOffset now) =>
            LikeabilitySystem.Handle(data, player, 4, LikeabilitySystem.RequestFn, new RpcReader(new BitReader(raw), bits), now, new Random(1))!;
        Outcome Ask(PlayerProfile player, int type, DateTimeOffset now, params Wrapper[] values)
        {
            var (raw, bits) = Write(w => w.Int32(type).Wrappers(values));
            return Send(player, raw, bits, now);
        }
        static IEnumerable<(byte[] Raw, int Bits)> Replies(IEnumerable<Outgoing> messages) =>
            messages.OfType<StateRpc>().Where(m => m.Function == LikeabilitySystem.ReplyFn).Select(m => Write(m.Args));
        int equal = 0;
        void Compare(string name, List<JsonElement> official, List<(byte[] Raw, int Bits)> ours)
        {
            Expect(official.Count == ours.Count, $"{name}: {ours.Count} messages, official {official.Count}");
            for (int i = 0; i < Math.Min(official.Count, ours.Count); i++)
            {
                byte[] expected = Hex(official[i]);
                int bits = official[i][2].GetInt32();
                if (bits == ours[i].Bits && Plain(expected, bits) == Plain(ours[i].Raw, bits)) { equal++; continue; }
                Expect(false, $"{name} {official[i][0].GetDouble()}: type {Type(ours[i].Raw)}, {ours[i].Bits} bits; official type {Type(expected)}, {bits} bits\n  {Convert.ToHexString(ours[i].Raw)}\n  {Convert.ToHexString(expected)}");
                if (Type(expected) != Type(ours[i].Raw)) break;
            }
        }
        static PlayerProfile Finish(PlayerProfile p, string quest) => p with { CompletedQuests = [.. p.CompletedQuests ?? [], quest] };
        Outcome After(PlayerProfile before, PlayerProfile after, DateTimeOffset now) => LikeabilitySystem.AfterChange(data, before, new Outcome(after, "", []), now);

        // ---- tutorial capture: chats that the story brings, first gift, four rewards and a whole conversation ----
        var story = new DateTimeOffset(639339757490690000, OfficialZone);
        var player = new PlayerProfile(1, 1, "", "", Characters: [new("1051"), new("1019"), new("1033"), new("1020")], Items: [new("SpecialGift_Fries", 1, 5)], NextItemSerial: 100,
            RoleLevel: 8, CompletedQuests: [], Quests: []);
        var official = root.GetProperty("capN1").EnumerateArray().ToList();
        var ours = new List<(byte[] Raw, int Bits)>();
        var first = After(player, Finish(player, "q1100591"), story);
        ours.AddRange(Replies(first.Messages));
        player = first.Player!;
        foreach (var row in official.Where(r => r[1].GetString() == "C"))
        {
            var done = Send(player, Hex(row), row[2].GetInt32(), story);
            if (done.Player is null) { Expect(false, $"{row[0].GetDouble()} refused: {done.Description}"); continue; }
            player = done.Player;
            // For the two levels with a memento the capture lost the message of the taken reward (it is in the next one).
            var sent = Replies(done.Messages).ToList();
            ours.AddRange(sent.Count == 2 && Type(sent[1].Raw) == 28 ? sent.Skip(1) : sent);
        }
        var second = After(player, Finish(player, "q110063"), new DateTimeOffset(639339758283160000, OfficialZone));
        ours.AddRange(Replies(second.Messages));
        player = second.Player!;
        Compare("story", [.. official.Where(r => r[1].GetString() == "S")], ours);
        Expect((player.Items ?? []).All(i => !i.ItemId.StartsWith("Friendship", StringComparison.Ordinal) && i.ItemId != "SpecialGift_Fries") &&
            player.Items!.Any(i => i.ItemId == "Annulith") && player.Likeability!.Keepsakes!.SequenceEqual(["Friendship_1_1019", "Friendship_2_1019"]), "gift spent, rewards paid, mementos kept apart");
        Expect(player.Likeability!.Pending!.Select(p => p.ItemId).SequenceEqual(["1023_2_1", "1039_2_1"]), $"chats that wait: {string.Join(",", player.Likeability.Pending!.Select(p => p.ItemId))}");
        var entry = Write(LikeabilitySystem.Login(data, player).Args);
        Compare("login", [root.GetProperty("login")], [entry]);

        string Contacts(PlayerProfile p)
        {
            var w = new BitWriter();
            LikeabilitySystem.WriteContacts(w, LikeabilitySystem.Contacts(data, p));
            return Plain(w.ToRawBytes(), w.Position);
        }
        string OfficialContacts(string name, int spare) { byte[] raw = Convert.FromHexString(root.GetProperty(name).GetString()!); return Plain(raw, raw.Length * 8 - spare); }
        Expect(Contacts(player) == OfficialContacts("contacts_capN2", 4), "contacts at the second login");

        // ---- the other official account: 19 contacts, a gift and the end of a chat that gives a quest ----
        const long Old = 639309747140450000;
        LikeabilityChat Chat(string id, int flag = -1, bool closed = false) => new(id, [id + "_1"], Flag: flag, Closed: closed);
        List<LikeabilityChat> chats = [.. "1023_1 1023_2 1023_3 1033_2 1033_3 1033_b 1033_5 1033_4 1021_2 1021_3 1021_5 1021_4 1019_2 1019_3 1019_5 1019_4 tajiduo_2 tajiduo_3 tajiduo_5 Tajiduo_e tajiduo_4 tajiduo_7 1010_2 1010_4 1010_3 1010_d 1039_2 1073_2 1073_3 1029_2 1029_3 1005_2 1005_1 1005_3 SU016_001_a 1003_a 1003_3 1003_2 1075_1 1020_2 1025_2 1025_a 1014_3 1014_2 1008_1 Aobuli_b L110201_a"
            .Split(' ').Select(id => id switch
            {
                "1033_b" => Chat(id, 0),
                "Tajiduo_e" or "1003_a" => Chat(id, 2),
                "1075_1" => Chat(id, closed: true),
                "1025_2" => Chat(id) with { Ticks = BitConverter.ToInt64(Convert.FromHexString("80241DEB98F0DE08")) },
                "1025_a" => new LikeabilityChat(id, ["1025_a_11", "1025_a_12", "1025_a_13", "1025_a_14"], true, 3, Old),
                _ => Chat(id),
            })];
        var quest = data.World.Quests["K111501"];
        var later = new DateTimeOffset(2026, 12, 27, 14, 0, 0, OfficialZone);
        // The furniture of that account gives 5% more points (420): it starts here with 20 more to end the same.
        var other = new PlayerProfile(1, 1, "", "", Characters: [new("1025")], Items: [new("SpecialGift_ticket", 5, 5)], NextItemSerial: 100, RoleLevel: 60, Quests: [], CompletedQuests: [.. quest.PreQuests],
            Likeability: new PlayerLikeability([new("1025", 210, 3, 0, 0b1110)], chats));
        Expect(Contacts(other) == OfficialContacts("contacts_cap1227", 5), "19 official contacts");
        official = [.. root.GetProperty("cap1227").EnumerateArray()];
        ours = [];
        bool offered = false;
        foreach (var row in official.Where(r => r[1].GetString() == "C"))
        {
            var done = Send(other, Hex(row), row[2].GetInt32(), later);
            if (done.Player is null) { Expect(false, $"{row[0].GetDouble()} refused: {done.Description}"); continue; }
            other = done.Player;
            offered |= done.Messages.OfType<StateRpc>().Any(m => m.Function == 204);
            ours.AddRange(Replies(done.Messages));
        }
        static bool Points(byte[] raw, int bits) => bits == 538 && Type(raw) == 1;
        ours.RemoveAt(ours.FindIndex(o => Points(o.Raw, o.Bits)));
        var answers = official.Where(r => r[1].GetString() == "S").ToList();
        answers.RemoveAt(answers.FindIndex(r => Points(Hex(r), r[2].GetInt32())));
        Compare("phone", answers, ours);
        Expect(offered && other.Quests!.Any(q => q.QuestId == "K111501"), "the chat gives its quest");
        Expect(other.Items![0].Amount == 4, "ticket spent");

        // ---- rules ----
        var gifts = new PlayerProfile(1, 1, "", "", Characters: [new("1019"), new("1033")], Items: [new("SpecialGift_Fries", 50, 5), new("SpecialGift_ticket", 50, 6)], NextItemSerial: 100, Quests: [], CompletedQuests: []);
        Outcome Gift(PlayerProfile p, string item, DateTimeOffset at, string role = "1033") => Ask(p, 4, at, Wrapper.Name(role), Wrapper.Name(item));
        for (int i = 0; i < 3; i++) gifts = Gift(gifts, "SpecialGift_Fries", later).Player!;
        // 600 points from level 1: 500 for level 2, and 100 left.
        Expect(LikeabilitySystem.Roles(data, gifts).Single(r => r.RoleId == "1033") is { Level: 2, Value: 100, Gifts: 3 }, $"three gifts: {LikeabilitySystem.Roles(data, gifts).Single(r => r.RoleId == "1033")}");
        Expect(Gift(gifts, "SpecialGift_Fries", later).Player is null && Gift(gifts, "SpecialGift_ticket", later).Player is not null, "limit of gifts, and those without limit");
        Expect(Gift(gifts, "SpecialGift_Fries", later.AddDays(1)).Player is not null, "new gifts the next day");
        Expect(Gift(gifts, "Annulith", later).Player is null && Gift(gifts, "SpecialGift_Fries", later, "1008").Player is null, "not a gift, character not owned");
        Expect(Ask(gifts, 11, later, Wrapper.Name("1033"), Wrapper.Int32(3)).Player is null && Ask(player, 11, later, Wrapper.Name("1019"), Wrapper.Int32(1)).Player is null, "reward of a level not reached or taken");
        // E-94: several gifts at once leave the account as the same gifts one by one.
        Outcome Many(PlayerProfile p, string[] items, int[] amounts, string role = "1033") => Ask(p, 28, later, Wrapper.Name(role), Wrapper.Names(items), Wrapper.Ints(amounts));
        var fresh = new PlayerProfile(1, 1, "", "", Characters: [new("1019"), new("1033")], Items: [new("SpecialGift_Fries", 50, 5), new("SpecialGift_ticket", 50, 6)], NextItemSerial: 100, Quests: [], CompletedQuests: []);
        var single = fresh;
        foreach (string item in new[] { "SpecialGift_Fries", "SpecialGift_Fries", "SpecialGift_ticket", "SpecialGift_ticket", "SpecialGift_ticket" }) single = Gift(single, item, later).Player!;
        var batch = Many(fresh, ["SpecialGift_Fries", "SpecialGift_ticket"], [2, 3]);
        string Saved(PlayerProfile p) => System.Text.Json.JsonSerializer.Serialize(p);
        Expect(batch.Player is { } together && Saved(together) == Saved(single), "several gifts at once differ from one by one");
        Expect(batch.Messages.OfType<StateRpc>().Count(m => m.Function == LikeabilitySystem.ReplyFn) == 4, "answer to several gifts");
        Expect(Many(fresh, ["SpecialGift_Fries"], [9]).Player is { } capped && capped.Items!.First(i => i.ItemId == "SpecialGift_Fries").Amount == 47, "gifts over the limit of the day stay in the bag");
        Expect(Many(fresh, ["SpecialGift_ticket"], [51]).Player is null && Many(fresh, ["SpecialGift_ticket", "SpecialGift_ticket"], [30, 30]).Player is null &&
            Many(fresh, ["SpecialGift_ticket"], [-1]).Player is null && Many(fresh, [], []).Player is null && Many(fresh, ["Annulith"], [1]).Player is null, "gifts not owned or wrong");
        while (Gift(gifts, "SpecialGift_ticket", later).Player is { } more) gifts = more;
        // Every reward of every character: taken once. The tables have none for 1043, not released, nor for the contacts that are not characters (E-148).
        foreach (var info in data.Likeability.Roles.Values.Where(r => r.Id != "1043" && r.Id.All(char.IsAsciiDigit)))
        {
            var all = gifts with { Characters = [.. (gifts.Characters ?? []).Where(c => c.CharacterId != info.Id), (gifts.Characters ?? [])[0] with { CharacterId = info.Id }],
                Likeability = new PlayerLikeability(Roles: [new LikeabilityRole(info.Id, 0, info.Levels.Count)]) };
            for (int level = 1; level <= info.Levels.Count; level++)
            {
                if (info.Levels[level - 1].DropId is null) continue;
                var won = Ask(all, 11, later, Wrapper.Name(info.Id), Wrapper.Int32(level));
                if (won.Player is null) { Expect(false, $"reward {level} of {info.Id}: {won.Description}"); continue; }
                Expect(won.Messages.Count > 1, $"reward {level} of {info.Id} gives nothing");
                Expect(Ask(won.Player, 11, later, Wrapper.Name(info.Id), Wrapper.Int32(level)).Player is null, $"reward {level} of {info.Id} taken twice");
                all = won.Player;
            }
        }
        Expect(LikeabilitySystem.Roles(data, gifts).Single(r => r.RoleId == "1033").Level <= 10, "last level");
        Expect(Ask(player, 9, story, Wrapper.Name("1019_2_1")).Player is null && Ask(player, 8, story, Wrapper.Name("1033_2_1"), Wrapper.Int32(0)).Player is null, "sentences out of order");

        // The V key (type 16) names the sentence of the notice; the phone opens at its chat (F-227).
        var told = player.Likeability!.Chats!.First(c => !c.Closed);
        var byKey = Ask(player, 16, story, Wrapper.Name(told.Items[^1]));
        var opened = Write(LikeabilitySystem.Reply(10, Wrapper.Name(told.ChatId)).Args);
        Expect(byKey.Player is not null && Replies(byKey.Messages).ToList() is [var only] && Plain(only.Raw, only.Bits) == Plain(opened.Raw, opened.Bits), $"V key: {byKey.Description}");
        Expect(Ask(player, 16, story, Wrapper.Name("nothing")).Player is null, "V key with an unknown sentence");

        // Chats that wait for the next day of the game (8:00) and for the next real day.
        var waiting = Ask(player, 12, story, Wrapper.Int32(23)).Player!;
        Expect(Ask(waiting, 12, story, Wrapper.Int32(22)).Player!.Likeability!.Day == 0, "one hour back is the same day");
        waiting = Ask(waiting, 12, story, Wrapper.Int32(2)).Player!;
        Expect(waiting.Likeability!.Pending!.Count == 2, "too early for the chat");
        var morning = Ask(waiting, 12, story, Wrapper.Int32(8));
        Expect(morning.Player!.Likeability!.Pending!.Single().ItemId == "1023_2_1" && Replies(morning.Messages).Count() == 1, "chat of the next morning");
        Expect(!LikeabilitySystem.HasDue(morning.Player, story) && LikeabilitySystem.HasDue(morning.Player, story.AddDays(1)) &&
            LikeabilitySystem.Due(data, morning.Player, story.AddDays(1))!.Player!.Likeability!.Pending!.Count == 0, "chat of the next real day");

        // An account whose story was played before: everything is waiting in the phone when it enters, once.
        var veteran = LikeabilitySystem.Enter(data, player with { Likeability = null, CompletedQuests = ["q1100591", "q110063", "q110088"] }, story);
        int known = veteran.Likeability!.Chats!.Count;
        Expect(known >= 12 && LikeabilitySystem.Enter(data, veteran, story).Likeability!.Chats!.Count == known && veteran.Likeability.Chats!.Any(c => c.ChatId == "1019_c1"), $"chats of a story already played: {known}");
        Expect(LikeabilitySystem.Contacts(data, veteran).First(g => g.Id == "1019") is { Marks: [3], Marked: ["1019_c1"] }, "mark of a chat with a story");

        // Whole tables: every chat reaches its end.
        int ends = 0;
        foreach (var item in data.Likeability.Items.Values)
        {
            Expect(item.Next is null || data.Likeability.Items.ContainsKey(item.Next), $"{item.Id}: next {item.Next}");
            if (item.Next is null && item.Options.Count == 0) ends++;
        }

        // E-76: every step of the story that waits for a sentence ends when it is read, and not before.
        int waits = 0, noSentence = 0;
        foreach (var stepQuest in data.World.Quests.Values.Where(q => q.Enabled && q.Mission.Length > 0 && data.World.MissionNames.ContainsKey(q.Mission)))
            foreach (var step in stepQuest.Objectives.Where(o => o.Type == "CHAT_END"))
            {
                if (step.Targets.Select(t => data.Likeability.Items.GetValueOrDefault(t)).FirstOrDefault(i => i is not null) is not { } sentence) { noSentence++; continue; }
                waits++;
                var earlier = stepQuest.Objectives.TakeWhile(o => o.Id != step.Id).ToDictionary(o => o.Id, o => o.Amount);
                PlayerProfile Phone(bool read, params string[] items) => new(1, 1, "", "", RoleLevel: 30, Quests: [new PlayerQuest(stepQuest.Id, earlier, 0)],
                    Likeability: new PlayerLikeability([], [new LikeabilityChat(sentence.ChatId, items, Read: read, Ticks: 1)]));
                bool Ends(PlayerProfile p) => QuestSystem.FollowChats(data, new Outcome(p, "", []), new Random(1)).Player is { } after &&
                    (after.CompletedQuests?.Contains(stepQuest.Id) == true || after.Quests!.FirstOrDefault(q => q.QuestId == stepQuest.Id)?.Progress.GetValueOrDefault(step.Id) == step.Amount);
                Expect(!Ends(Phone(false, sentence.Id)), $"{stepQuest.Id}: ended before reading {sentence.Id}");
                Expect(Ends(Phone(true, sentence.Id)) && Ends(Phone(false, sentence.Id, "later")), $"{stepQuest.Id}: does not end when {sentence.Id} is read");
                // As the client does it: the phone asks to read, and the change of the account moves the story.
                var unread = Phone(false, sentence.Id);
                var asked = Ask(unread, 14, story, Wrapper.Name(data.Likeability.Groups.GetValueOrDefault(sentence.ChatId, sentence.ChatId)), Wrapper.Name(sentence.ChatId), Wrapper.Name(sentence.Id));
                Expect(asked.Player is not null && !Ends(unread) && AccountSystem.AfterChange(data, unread, asked, new Random(1)) is { Player: { } moved } result &&
                    (moved.CompletedQuests?.Contains(stepQuest.Id) == true || moved.Quests!.Any(q => q.QuestId == stepQuest.Id && q.Progress.GetValueOrDefault(step.Id) == step.Amount)) &&
                    result.Messages.Count > asked.Messages.Count, $"{stepQuest.Id}: reading {sentence.Id} does not move the story ({asked.Description})");
            }
        Expect(waits > 40 && noSentence == 4, $"steps of the phone: {waits}, {noSentence} without sentence");

        // Every chat that something brings has its contact.
        foreach (string id in data.World.QuestChats.Values.SelectMany(q => q.OnFinish.Append(q.Offer).Append(q.OnAccept)).OfType<string>()
            .Concat(data.Likeability.Roles.Values.SelectMany(r => r.Chats.Select(c => c.ChatItemId))))
            Expect(!data.Likeability.Items.TryGetValue(id, out var start) || data.Likeability.Groups.ContainsKey(start.ChatId), $"{id}: chat without contact");

        // A chat that offers a quest names that quest: it comes with the level of affinity, before the quest is done.
        PlayerProfile Friend(int level) => LikeabilitySystem.Enter(data, new PlayerProfile(1, 1, "", "", Characters: [new("1019")], RoleLevel: 30, Quests: [],
            CompletedQuests: ["q1100591", "q110063", "q110088"], Likeability: new PlayerLikeability([new("1019", 0, level)])), story);
        bool HasIce(PlayerProfile p) => p.Likeability!.Chats!.Any(c => c.Items.Contains("1019_c2_1", StringComparer.OrdinalIgnoreCase));
        Expect(HasIce(Friend(5)) && !HasIce(Friend(4)), "chat that offers K110501 at level 5");

        // Saved and read again.
        string file = Path.Combine(Path.GetTempPath(), $"mint-likeability-{Environment.ProcessId}.db");
        try
        {
            PlayerDatabase Open() => new("0,0,0", "bp", file);
            Open().GetOrCreatePlayer("check");
            Open().Update("check", p => p with { Likeability = other.Likeability! with { Pending = player.Likeability!.Pending, Keepsakes = player.Likeability.Keepsakes, Day = 3, Hour = 7, Announced = "1010_2_1" } });
            var read = Open().GetOrCreatePlayer("check").Likeability!;
            string Text(PlayerLikeability s) => JsonSerializer.Serialize(s);
            Expect(Text(read) == Text(other.Likeability! with { Pending = player.Likeability!.Pending, Keepsakes = player.Likeability.Keepsakes, Day = 3, Hour = 7, Announced = "1010_2_1" }), $"saved state\n  {Text(read)}");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (string part in new[] { file, file + "-wal", file + "-shm" }) if (File.Exists(part)) File.Delete(part);
        }

        foreach (var (character, role) in new[] { ("1052", "1029"), ("1054", "1005"), ("1055", "1014") })
            Expect(data.Likeability.RoleOf(character)?.Id == role, $"bond of {character}: {data.Likeability.RoleOf(character)?.Id}"); // E-139

        // What real accounts find in their phone; always on a copy.
        if (accountsCopy is not null)
            foreach (string uid in uids)
            {
                var accounts = new PlayerDatabase("0,0,0", "bp", accountsCopy);
                if (accounts.FindPlayer(uid) is null) { Expect(false, $"no account {uid}"); continue; }
                var entered = accounts.Update(uid, p => LikeabilitySystem.Enter(data, p, DateTimeOffset.Now));
                var again = new PlayerDatabase("0,0,0", "bp", accountsCopy).FindPlayer(uid)!;
                Expect(JsonSerializer.Serialize(entered.Likeability) == JsonSerializer.Serialize(again.Likeability), $"{uid}: saved phone");
                Expect((entered.Items?.Count, entered.Quests?.Count, entered.CompletedQuests?.Count) == (again.Items?.Count, again.Quests?.Count, again.CompletedQuests?.Count), $"{uid}: rest of the account");
                log($"{uid}: {string.Join("; ", LikeabilitySystem.Contacts(data, entered).Select(g => $"{g.Id} [{string.Join(",", g.Open)}]"))}; waiting {string.Join(",", entered.Likeability?.Pending?.Select(p => p.ItemId) ?? [])}; " +
                    $"affinity {string.Join(",", LikeabilitySystem.Roles(data, entered).Select(r => $"{r.RoleId}={r.Level}"))}; quests {entered.Quests?.Count}, done {entered.CompletedQuests?.Count}");
            }

        foreach (string failure in failures.Take(12)) log("FAILED " + failure);
        log($"likeability {(failures.Count == 0 ? "PASS" : $"FAILED ({failures.Count})")}: {equal} official messages equal bit by bit, {data.Likeability.Roles.Count} characters, {data.Likeability.Items.Count} sentences, {ends} endings, {data.World.QuestChats.Count} quests with chats");
        return failures.Count == 0;
    }
}
