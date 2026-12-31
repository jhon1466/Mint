using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.Gate;

namespace Mint.GameServer.Systems;

/// <summary>Mailbox (F-168): the mails of the game tables, delivered when their condition is met. Campaign mails are not copied.</summary>
internal static class MailSystem
{
    public const int RequestFn = 696;
    /// <summary>What each button of the mailbox sends, from the client's code (F-268); 5 and 6 are also in the captures.</summary>
    const int Delete = 2, Star = 3, Unstar = 4, Open = 5, Claim = 6, ClaimAll = 7, DeleteRead = 8, Reason = 86, StateNormal = 2;
    const long KeptSeconds = 180 * 86400; // lifetime of the official mail

    public static PlayerProfile Deliver(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        var due = data.World.Mails.Where(m => player.RoleLevel >= m.MinLevel && (m.QuestId == "" || QuestSystem.IsDone(player, m.QuestId)) &&
            (m.VehicleId == "" || VehicleSystem.Owned(data, player).Contains(m.VehicleId, StringComparer.OrdinalIgnoreCase)) &&
            player.Mails?.Any(x => x.MailId == m.Id) != true).ToList();
        return due.Count == 0 ? player
            : player with { Mails = [.. player.Mails ?? [], .. due.Select(m => new PlayerMail(m.Id, now.ToUnixTimeSeconds()))] };
    }

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, DateTimeOffset now, Random random)
    {
        if (channel != 4 || function != RequestFn) return null;
        string id = args.HottaText(out int type);
        if (type == ClaimAll) return Everything(data, player, now, random);
        if (type == DeleteRead)
        {
            var old = (player.Mails ?? []).Where(m => m is { Read: true, Starred: false, Deleted: false } && m.MailId != NoticeSystem.MailId && Finished(data, m, now)).ToHashSet();
            return old.Count == 0 ? Outcome.Refuse("no read mail to delete")
                : new Outcome(player with { Mails = player.Mails!.Select(m => old.Contains(m) ? m with { Deleted = true } : m).ToList() }, $"{old.Count} read mails deleted", []);
        }
        if (type is < Delete or > Claim) return Outcome.Refuse($"mail message {type} is not known");
        if (id == NoticeSystem.MailId)
            return type != Open ? Outcome.Refuse("the notice of Mint always stays")
                : player.Mails?.Any(m => m.MailId == id) == true ? Outcome.Refuse("the notice was already open")
                : new Outcome(player with { Mails = [.. player.Mails ?? [], new PlayerMail(id, now.ToUnixTimeSeconds(), Read: true, Received: true)] }, "notice of Mint open", []);
        if (player.Mails?.FirstOrDefault(m => m.MailId == id && !m.Deleted) is not { } mail || data.World.Mails.FirstOrDefault(m => m.Id == id) is not { } info)
            return Outcome.Refuse($"mail {id} does not exist");
        PlayerProfile With(PlayerProfile p, PlayerMail changed) => p with { Mails = p.Mails!.Select(m => ReferenceEquals(m, mail) ? changed : m).ToList() };
        if (type == Open)
            return mail.Read ? Outcome.Refuse($"mail {id} was already open") : new Outcome(With(player, mail with { Read = true }), $"mail {id} open", []);
        if (type is Star or Unstar)
            return mail.Starred == (type == Star) ? Outcome.Refuse($"mail {id} already has that star") : new Outcome(With(player, mail with { Starred = type == Star }), $"mail {id} star {type == Star}", []);
        if (type == Delete)
            return Finished(data, mail, now) ? new Outcome(With(player, mail with { Deleted = true }), $"mail {id} deleted", []) : Outcome.Refuse($"mail {id} still has something to claim");
        if (mail.Received) return Outcome.Refuse($"mail {id} was already claimed");
        if (mail.SentUnixSeconds + KeptSeconds < now.ToUnixTimeSeconds()) return Outcome.Refuse($"mail {id} has expired");
        if (Attachments(data, player, info, random) is not { Count: > 0 } rewards) return Outcome.Refuse($"mail {id} has nothing attached");
        var paid = With(RewardSystem.Apply(data, player, rewards), mail with { Read = true, Received = true });
        var messages = new List<Outgoing>();
        ExplorationSystem.AddRoleExp(data, messages, player, paid);
        ProgressionSystem.AddStacks(messages, player, paid, Reason);
        return new Outcome(paid, $"mail {id} claimed", messages);
    }

    /// <summary>Nothing is lost if it goes: claimed, expired or without attachments.</summary>
    static bool Finished(GameDataManager data, PlayerMail mail, DateTimeOffset now) =>
        mail.Received || mail.SentUnixSeconds + KeptSeconds < now.ToUnixTimeSeconds() || data.World.Mails.FirstOrDefault(m => m.Id == mail.MailId) is not { DropId: not ("" or "None") };

    static Outcome Everything(GameDataManager data, PlayerProfile player, DateTimeOffset now, Random random)
    {
        var paid = player;
        var claimed = new HashSet<string>();
        foreach (var mail in player.Mails ?? [])
        {
            if (mail.Deleted || Finished(data, mail, now)) continue;
            if (Attachments(data, paid, data.World.Mails.First(m => m.Id == mail.MailId), random) is not { Count: > 0 } rewards) continue;
            paid = RewardSystem.Apply(data, paid, rewards);
            claimed.Add(mail.MailId);
        }
        if (claimed.Count == 0) return Outcome.Refuse("no mail to claim");
        paid = paid with { Mails = paid.Mails!.Select(m => claimed.Contains(m.MailId) ? m with { Read = true, Received = true } : m).ToList() };
        var messages = new List<Outgoing>();
        ExplorationSystem.AddRoleExp(data, messages, player, paid);
        ProgressionSystem.AddStacks(messages, player, paid, Reason);
        return new Outcome(paid, $"{claimed.Count} mails claimed", messages);
    }

    static IReadOnlyList<RewardSystem.Reward>? Attachments(GameDataManager data, PlayerProfile player, MailInfo info, Random random) =>
        RewardSystem.Resolve(data, info.DropId, player.RoleLevel, AppraisalSystem.Current(data, player), random);

    public static List<RecordValue[]> Rows(PlayerProfile player, GameDataManager data) =>
        [NoticeSystem.Row(player.Mails?.Any(m => m.MailId == NoticeSystem.MailId) == true, DateTimeOffset.UtcNow), .. Own(player, data)];

    static IEnumerable<RecordValue[]> Own(PlayerProfile player, GameDataManager data) => (player.Mails ?? []).Where(m => !m.Deleted)
        .Select(m => (Mail: m, Info: data.World.Mails.FirstOrDefault(i => i.Id == m.MailId))).Where(x => x.Info is not null)
        .Select(x =>
        {
            // Fixed amounts only: the list the player sees must be what the claim pays.
            var items = Attachments(data, player, x.Info!, new Random(0)) ?? [];
            static RecordValue Text(string text) => RecordValue.Wide(text.Length == 0 ? "" : $"<zh-CN>{text}</><en>{text}</><es>{text}</>");
            return new[]
            {
                RecordValue.Wide(x.Mail.MailId), 0, 0, Text(x.Info!.Title), RecordValue.Wide(""), Text(x.Info.Content), RecordValue.Wide(""),
                Text(x.Info.Sender), RecordValue.Wide(string.Join(";", items.Select(i => $"{i.ItemId},{i.Amount}"))), RecordValue.Wide(""),
                RecordValue.Long(x.Mail.SentUnixSeconds), RecordValue.Long(x.Mail.SentUnixSeconds + KeptSeconds), 0, x.Mail.Starred ? 1 : 0,
                x.Mail.Read ? 1 : 0, x.Mail.Received ? 1 : 0, StateNormal, 0, RecordValue.Wide("")
            };
        });
}
