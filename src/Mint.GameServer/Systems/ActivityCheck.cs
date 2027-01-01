using Mint.Protocol.Gate;
using System.Net;
using System.Text.Json;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Gate;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>Offline check of achievements, daily tasks and mail: official messages, claims, refusals and storage.</summary>
internal static class ActivityCheck
{
    sealed record Official(List<JsonElement[]> Component, List<JsonElement[]> Mail);

    static (string Hex, int Bits) Args(Action<RpcWriter> write)
    {
        var w = new BitWriter();
        write(new RpcWriter(w));
        return (Convert.ToHexString(w.ToRawBytes()), w.Position);
    }

    static RpcReader Read(Action<RpcWriter> write)
    {
        var (hex, bits) = Args(write);
        return new RpcReader(new BitReader(Convert.FromHexString(hex)), bits);
    }

    public static async Task<bool> RunAsync(GameDataManager data, Action<string> log, string? officialPath)
    {
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        int equal = 0, claims = 0;

        if (officialPath is not null)
        {
            var official = JsonSerializer.Deserialize<Official>(File.ReadAllText(officialPath))!;
            foreach (var row in official.Component)
            {
                var r = new BitReader(Convert.FromHexString(row[2].GetString()!));
                r.ReadBits(2);
                if (r.ReadPackedUInt64() != 317800) continue; // the component in that session
                bool fromServer = row[0].GetString() == "S>C";
                if (fromServer) r.ReadBit();
                r.ReadPackedUInt32();
                int function = (int)r.ReadBits(2);
                int bits = (int)r.ReadPackedUInt32();
                if (!fromServer)
                {
                    var values = new RpcReader(r, bits).HottaInts(out int type);
                    Expect(function == AchievementSystem.RequestFn && type == 103 && values is [3, >= 0 and < 8], $"official claim {type} [{string.Join(",", values)}]");
                    claims++;
                    continue;
                }
                int start = r.Position;
                r.ReadBits(1 + 16 + 1);
                string name = System.Text.Encoding.UTF8.GetString(r.ReadBytes(r.ReadInt32())).TrimEnd('\0');
                name += $"_{r.ReadInt32() - 1}";
                long progress = (long)r.ReadBits(64);
                var (built, size) = Args(w => AchievementSystem.WriteTip(w, new PlayerAchievement(name, progress, 1, Repeated: bits > 412 - 64 + (name.LastIndexOf('_') + 1 - 7) * 8)));
                var mine = new BitReader(Convert.FromHexString(built));
                r.Position = start;
                bool same = size == bits;
                for (int i = 0; same && i < bits; i++) same = r.ReadBit() == mine.ReadBit();
                Expect(same, $"official popup {name}: {bits} bits, Mint {size}");
                if (same) equal++;
            }
            foreach (var row in official.Mail)
            {
                string id = new RpcReader(new BitReader(Convert.FromHexString(row[1].GetString()!)), row[0].GetInt32()).HottaText(out int type);
                Expect(id.StartsWith("Player_", StringComparison.Ordinal) && type is 5 or 6, $"official mail request {type}");
            }
            Expect(equal == 8 && claims == 6 && official.Mail.Count == 3, $"official messages: {equal} popups, {claims} claims, {official.Mail.Count} mails");
        }
        Expect(Args(DailySystem.Activation(0, 20).Args) == ("5200000000", 34) && Args(DailySystem.Activation(40, 70).Args) == ("510000001A01000000", 66), "official activity messages");
        Expect(Args(DailySystem.Record(6).Args) == ("0D00000000", 33) && Args(DailySystem.Record(62).Args) == ("7D00000000", 33), "official activity record");

        // The claim travels inside a component block: the router must reach it, and the call after it.
        var seen = new List<string>();
        var session = new WorldSession(new IPEndPoint(IPAddress.Loopback, 1), new ControlSessionState(1, 1, 1, new byte[16]), 1);
        var router = new WorldRpcRouter(_ => { }, onRequest: (_, channel, function, args) =>
        {
            seen.Add($"{channel}/{function}/{(channel == AchievementSystem.Channel ? string.Join(",", args.HottaInts(out int t)) + "/" + t : "")}");
            return Task.FromResult(true);
        });
        await router.DispatchPacketAsync(session, ClientRpcCheck.BuildComponentRequest(1, AchievementSystem.RequestFn, w => w.HottaInts(103, 3, 5)));
        Expect(seen.SequenceEqual(["-1/3/3,5/103"]), $"component request: {string.Join(" ", seen)}");

        string path = Path.Combine(Path.GetTempPath(), $"mint-activity-{Guid.NewGuid():N}.json");
        try
        {
            PlayerDatabase Open() => new("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, skipTutorialForNewPlayers: false, starter: RewardSystem.DefaultStarter);
            var db = Open();
            var random = new Random(1);
            var now = DateTimeOffset.UtcNow;
            db.GetOrCreatePlayer("a");
            var sync = new RecordSync(db.GetOrCreatePlayer("a"), data);
            Outcome? last = null;
            PlayerProfile Do(Func<PlayerProfile, Outcome?> decide) => db.Update("a", p =>
            {
                last = decide(p) is { } o ? AccountSystem.AfterChange(data, p, o, random) : null;
                return last?.Player ?? p;
            });
            Outcome Give(PlayerProfile p, params (string Id, long Amount)[] r) => new(RewardSystem.Apply(data, p, r.Select(x => new RewardSystem.Reward(x.Id, x.Amount)).ToList()), "test", []);
            Outcome? Claim(PlayerProfile p, int category) => AchievementSystem.Handle(data, p, AchievementSystem.Channel, 3, Read(w => w.HottaInts(103, 3, category)));

            Expect(db.GetOrCreatePlayer("a").Achievements is null or { Count: 0 }, "new account without achievements");
            var player = Do(p => Give(p, ("Gold", 60000)));
            Expect(player.Achievements!.First(a => a.Id == "develop_48") is { Progress: 60000, AchievedTicks: 0 } && last!.Messages.OfType<ComponentRpc>().Any() == false, "gold counts");
            Do(p => Claim(p, 5));
            Expect(last is { Player: null }, "claim before reaching it is refused");
            player = Do(p => Give(p, ("Gold", 40000), ("CharacterCard_1019", 1)));
            Expect(player.Achievements!.First(a => a.Id == "develop_48") is { Progress: 100000, AchievedTicks: > 0, Claimed: false }, "gold goal reached");
            Expect(player.Achievements!.First(a => a.Id == "develop_42").Progress == 1 && last!.Messages.OfType<ComponentRpc>().Count() == 1, "second character counts once, one popup");
            long Diamonds() => db.GetOrCreatePlayer("a").Items!.Where(i => i.ItemId.Equals("Annulith", StringComparison.OrdinalIgnoreCase)).Sum(i => i.Amount);
            player = Do(p => Claim(p, 5));
            long won = Diamonds();
            Expect(last?.Player is not null && won == data.World.Achievements["develop_48"].Awards.Sum(a => a.Amount) && won > 0, $"achievement reward {won}");
            Do(p => Claim(p, 5));
            Expect(last is { Player: null } && Diamonds() == won, "second claim is refused");
            Do(p => Claim(p, 9));
            Expect(last is { Player: null }, "unknown category is refused");

            // Daily tasks: sign-in is always done; five enemies complete another.
            Outcome? Daily(PlayerProfile p, int function, int index = 0, int days = 0) =>
                DailySystem.Handle(data, p, 4, function, Read(w => w.Int32(index)), now.AddDays(days));
            Do(p => Daily(p, DailySystem.RewardFn, 5));
            Expect(last is { Player: null }, "activity reward without activity is refused");
            // What each task of the table asks for counts (E-125). Only the bank robbery is missing in Mint.
            var idle = player with { Daily = null };
            int Count(PlayerProfile p, string id) => DailySystem.Today(p, now).Progress?.GetValueOrDefault(id) ?? 0;
            PlayerProfile Spent(string name, int points) => DailySystem.Track(data, idle, TycoonSystem.Add(idle, CityStaminaSystem.Used + name, points), now);
            Expect(Count(Spent("Stamina", 180), "D1003") == 180 && Count(Spent("Stamina", 180), "D1009") == 0 && Count(Spent("CityStamina", 10), "D1009") == 10, "daily: energy");
            Expect(Count(DailySystem.Track(data, idle, TycoonSystem.Add(idle, LikeabilitySystem.GiftsGiven + "1075", 1), now), "D1006") == 1, "daily: gift");
            var skilled = idle;
            for (int i = 0; i < 4; i++) skilled = DailySystem.Used(data, skilled, "Ability.UltraSkill", now);
            Expect(Count(skilled, "D1005") == 3 && ReferenceEquals(DailySystem.Used(data, skilled, "Ability.UltraSkill", now), skilled) && ReferenceEquals(DailySystem.Used(data, idle, "Ability.Other", now), idle), "daily: ultimate");
            // The clocks of the official server, bit by bit (27/12 11:08:11.529).
            var clock = new Mint.Protocol.World.BitWriter();
            ClockSystem.Write(clock, new DateTime(2026, 12, 27, 11, 8, 11, 529));
            string clocks = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(clock.ToRawBytes()))[..16];
            Expect((clock.Position, clocks) == (2952, "F83C4367B4630AFC"), $"official clocks: {clock.Position} {clocks}");
            Do(p => new Outcome(DailySystem.Defeated(data, p, 7, now), "test", []));
            player = Do(p => Daily(p, DailySystem.SubmitFn));
            Expect(player.Daily is { Activation: 40 } && last!.Messages.OfType<StateRpc>().Count(m => m.Function == DailySystem.ClientActivationFn) == 2, $"activity {player.Daily?.Activation}");
            Do(p => Daily(p, DailySystem.SubmitFn));
            Expect(last is { Player: null }, "tasks are handed in once");
            long before = Diamonds();
            player = Do(p => Daily(p, DailySystem.RewardFn, 5));
            Expect(player.Daily!.Rewards == 6 && Diamonds() == before + 20, $"tiers 20 and 40 paid: record {player.Daily.Rewards}, {Diamonds() - before}");
            Do(p => Daily(p, DailySystem.RewardFn, 5));
            Expect(last is { Player: null }, "tiers are paid once");
            Expect(DailySystem.Today(player, now.AddDays(1)) is { Activation: 0, Rewards: 0 } && DailySystem.Rows(player, data, now.AddDays(1)).Count(r => r.State == 2) == 1, "next day starts again");

            // Mail: only the one of the tables, at its level, and paid once.
            Expect(player.Mails is null or { Count: 0 }, "no mail yet");
            player = Do(p => new Outcome(p with { RoleLevel = 11 }, "test", []));
            Expect(player.Mails is { Count: 1 }, "mail at account level 11");
            string id = player.Mails!.FirstOrDefault()?.MailId ?? "";
            Outcome? Mail(PlayerProfile p, int type, string which) => MailSystem.Handle(data, p, 4, 696, Read(w => w.HottaText(which, type)), now, random);
            Do(p => Mail(p, 5, id));
            Expect(last!.Player!.Mails![0] is { Read: true, Received: false }, "mail open");
            player = Do(p => Mail(p, 6, id));
            Expect(last?.Player is not null && player.Items!.Any(i => i.Amount == 56000), $"mail reward: {last?.Description}");
            Do(p => Mail(p, 6, id));
            Expect(last is { Player: null }, "mail is paid once");
            Do(p => Mail(p, 6, "Player_x"));
            Expect(last is { Player: null }, "unknown mail is refused");

            int updates = sync.Update(player, data).Count;
            // The notice of Mint: in every account, in every language, with its link, and nothing removes it (F-268).
            RecordValue[]? Line(PlayerProfile p, string which) => PlayerRecords.LiveRows("MailRecord", p, data).FirstOrDefault(r => r[0].Text == which);
            const string notice = NoticeSystem.MailId;
            var line = Line(player, notice)!;
            string[] languages = ["zh-CN", "zh-Hans", "zh-Hant", "en", "ja", "ko", "es", "de", "fr", "ru"]; // those of the official mails
            Expect(new[] { 3, 5, 18 }.All(c => languages.All(l => line[c].Text!.Contains($"<{l}>"))) && line[18].Text!.StartsWith(NoticeSystem.Repository + "|", StringComparison.Ordinal), "notice in every language");
            Expect(NoticeSystem.Texts.All(t => t.Content.Contains(NoticeSystem.Repository) && t.Content.Contains(NoticeSystem.Author)), "notice: author and link");
            Expect(line[14].Int == 0 && RedPointSystem.Marks(data, player, now).Any(m => m.Message == notice), "notice not read yet");
            Expect(Line(player with { Sandbox = true, Mails = null }, notice) is not null, "notice in an account with everything");
            player = Do(p => Mail(p, 5, notice));
            Expect(Line(player, notice)![14].Int == 1 && !RedPointSystem.Marks(data, player, now).Any(m => m.Message == notice), "notice read");
            foreach (int type in new[] { 2, 3, 4, 5, 6 }) { Do(p => Mail(p, type, notice)); Expect(last is { Player: null }, $"notice refuses {type}"); }

            // The other buttons: star, delete one, delete the read ones and claim everything.
            Outcome? All(PlayerProfile p, int type) => MailSystem.Handle(data, p, 4, 696, Read(w => w.HottaNone(type)), now, random);
            player = Do(p => Mail(p, 3, id));
            Expect(Line(player, id)![13].Int == 1, "mail with star");
            Do(p => All(p, 8));
            Expect(last is { Player: null }, "a mail with star stays");
            Expect(Open().GetOrCreatePlayer("a").Mails!.First(m => m.MailId == id).Starred, "star kept after reopening");
            player = Do(p => Mail(p, 4, id));
            sync.Update(player, data);
            player = Do(p => All(p, 8));
            Expect(Line(player, id) is null && Line(player, notice) is not null && sync.Update(player, data).Any(m => m.MessageId == RecordUpdate.DeleteRow), "read mails deleted, the notice stays");
            Expect(MailSystem.Deliver(data, player, now).Mails!.Count == player.Mails!.Count, "a deleted mail does not come back");
            Expect(player.Mails!.Single(m => m.MailId == notice) is { Deleted: false }, "deleting the read ones leaves the notice alone");
            Do(p => Mail(p, 6, id));
            Expect(last is { Player: null }, "a deleted mail pays nothing");
            var fresh = player with { Mails = [new PlayerMail(id, now.ToUnixTimeSeconds())] };
            Expect(Mail(fresh, 2, id) is { Player: null }, "a mail with rewards is not deleted");
            Expect(All(fresh, 7) is { Player: { } rich } && rich.Mails![0].Received && All(rich, 7) is { Player: null } && Mail(rich, 2, id) is { Player: not null }, "claim all, once, and delete");

            updates += sync.Update(player, data).Count;
            foreach (string table in PlayerRecords.LiveTables)
            {
                var rows = PlayerRecords.LiveRows(table, player, data);
                Expect(rows.Select((a, i) => rows.Skip(i + 1).Any(b => RecordSync.SameRow(table, a, b))).All(same => !same), $"{table} has rows that cannot be told apart");
            }
            Expect(updates > 0 && sync.Update(player, data).Count == 0, $"live records: {updates}");
            foreach (string table in new[] { "AchievementRecord", "MailRecord", "SimpleQuestRecord" })
            {
                var columns = RecordSchemas.Main.First(t => t.Name == table).Columns;
                var rows = PlayerRecords.LiveRows(table, player, data);
                Expect(rows.Count > 0 && rows.All(r => r.Select(v => v.Type).SequenceEqual(columns)), $"{table}: columns");
            }
            db = Open();
            var again = db.GetOrCreatePlayer("a");
            Expect(again.Achievements!.SequenceEqual(player.Achievements!) && again.Mails!.SequenceEqual(player.Mails!) && again.Daily!.Rewards == 6, "kept after reopening");
            int measured = data.World.Achievements.Values.Count(a => AchievementSystem.IsMeasured(player, a, data));
            log($"activity: {equal} official popups and {claims} claims equal; achievements measured {measured}/{data.World.Achievements.Count}, daily tasks {data.World.DailyTasks.Count}, tiers {data.World.ActivityTiers.Count}, mails {data.World.Mails.Count}, live updates {updates}");
        }
        finally { File.Delete(path); }
        foreach (string failure in failures) log($"  FAIL {failure}");
        log(failures.Count == 0 ? "activity PASS" : "activity FAIL");
        return failures.Count == 0;
    }
}
