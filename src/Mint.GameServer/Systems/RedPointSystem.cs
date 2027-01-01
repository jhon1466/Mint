using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.Gate;

namespace Mint.GameServer.Systems;

/// <summary>
/// Red marks of the menus. The server decides them: a row of RedPointServerRec1 [type.message, type, state] appears when
/// there is something to claim and goes away when it is claimed (F-231). Everything comes from the account, so a mark can
/// never stay behind. Marks of news that the client puts by itself do not travel here.
/// </summary>
internal static class RedPointSystem
{
    public const int MessageFn = 746;

    public static IEnumerable<(string Type, string Message)> Marks(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        if (player.Sandbox) yield break;
        var open = FunctionUnlockSystem.UnlockedFunctions(data, player).ToHashSet();
        var visions = VisionSystem.Effective(data, player, now);
        if (visions.Awards.Any(a => a.State == 1)) yield return ("Redpoint.VisionAwardReceiveState", "None");
        foreach (var group in visions.Rows.Where(r => r.State == 4).GroupBy(r => data.Vision.Visions[r.Id].Category))
            if (!visions.Categories.Any(c => c.Id.Equals(group.Key, StringComparison.OrdinalIgnoreCase)))
                yield return ("Redpoint.NewVision", group.Last().Id);
        if (visions.Advanced.Any(a => a.State == 2))
            yield return ("Redpoint.Menu.BigMap.AdvVision.AdvVisionInnerUI.AdvVisionNewDiffculty", "None");
        if (open.Contains("Achievement"))
            foreach (string category in (player.Achievements ?? []).Where(a => a is { AchievedTicks: not 0, Claimed: false })
                .Select(a => data.World.Achievements.GetValueOrDefault(a.Id)?.Category).OfType<string>().Distinct())
                yield return ("Redpoint.Menu.Achievement", category);
        if (open.Contains("WorldLevelReward"))
            foreach (int level in EventSystem.ReadyLevels(data, player).Where(l => l > 1)) // the official server sends no mark for level 1 (F-297)
                yield return ("Redpoint.Menu.RoleLevelReward", level.ToString());
        if (open.Contains("AdventureManual"))
        {
            if (EventSystem.GuideHasRewards(data, player)) yield return ("Redpoint.AdventureManual.Wizard", "None");
            if (DailySystem.HasRewards(data, player, now)) yield return ("Redpoint.AdventureManual.Daily", "None");
            if (open.Contains("AdventureTeach") && TeachSystem.Ready(data, player).Count > 0) yield return ("Redpoint.AdventureManual.Teaching.Award", "None");
        }
        if (TycoonSystem.CanLevelUp(data, player)) yield return ("Redpoint.Menu.Tycoon.LevelUp", "None");
        if (TycoonSystem.CanLevelUp(data, player, TycoonSystem.Pukaland)) yield return ("Redpoint.Menu.Tycoon.Pukaland", "None");
        if (TycoonSystem.HasAward(player)) yield return ("Redpoint.Menu.Tycoon.Rank", "None");
        if (PassSystem.HasTasks(data, player, now)) yield return ("Redpoint.CombatAward.Quest", "CombatAwardQuestDaily");
        if (PassSystem.HasLevels(data, player, now))
        {
            yield return ("Redpoint.CombatAward", "CombatAwardGetAward");
            yield return ("Redpoint.CombatAward.Level", "CombatAwardGetAward");
        }
        foreach (var slot in EventSystem.ReadyPath(data, player)) yield return ("Redpoint.ActivityAwardMain.ConfigActivity.StrongPath.SingleAward", slot.Index.ToString());
        if (AbyssSystem.HasPrizes(data, player, now)) yield return ("Redpoint.Abyss.Entrance", "None");
        if (open.Contains("Activity"))
        {
            if (AbyssSystem.HasTasks(data, player)) yield return ("Redpoint.ActivityAwardMain.ConfigActivity.AbyssCommon", "None");
            if (NetFishingSystem.HasGifts(data, player, now)) yield return ("Redpoint.ActivityAwardMain.OpActivity.NetFishing.LevelUpgrade", "None");
            if (EventSystem.ReadySign(data, player).Count > 0) yield return ("Redpoint.ActivityAwardMain.ConfigActivity.Signup", "0");
            foreach (var fork in EventSystem.ReadyForks(data, player)) yield return ("Redpoint.ActivityAwardMain.ConfigActivity.CollectingFork.SingleAward", fork.ForkId);
            foreach (var task in EventSystem.ReadyCity(data, player)) yield return ("Redpoint.ActivityAwardMain.ConfigActivity.ActCityGameplay.SingleAward", task.Id);
        }
        if (open.Contains("Store")) foreach (var mark in StoreSystem.Marks(data, player, now)) yield return mark;
        foreach (string id in RacingSystem.Ready(data, player))
        {
            yield return ("Redpoint.Menu.Tycoon.Racing.RacingPVEStarAwardsReceiveState", id);
            yield return ("Redpoint.Map.CityGameplayEntry.Race", id);
        }
        if (player.Mails?.Any(m => m.MailId == NoticeSystem.MailId) != true) yield return ("Redpoint.Menu.Mail.MailItem", NoticeSystem.MailId);
        foreach (var mail in player.Mails ?? [])
            if (!mail.Deleted && (!mail.Read || !mail.Received) && data.World.Mails.Any(m => m.Id == mail.MailId)) yield return ("Redpoint.Menu.Mail.MailItem", mail.MailId);
        foreach (var chat in player.Likeability?.Chats ?? [])
            if (chat is { Read: false, Closed: false } && chat.ChatId.LastIndexOf('_') is > 0 and var cut) yield return ($"Redpoint.Menu.LikeabilityChat.Chat.{chat.ChatId[..cut]}", chat.ChatId);
    }

    public static List<RecordValue[]> Rows(GameDataManager data, PlayerProfile player, DateTimeOffset now) => [.. Marks(data, player, now)
        .Select(m => new RecordValue[] { RecordValue.Wide($"{m.Type}.{m.Message}"), RecordValue.Wide(m.Type), 0 })];

    /// <summary>The client reports the news it showed (types 0 menu, 1 read, 2 remove). Marks of rewards stay until they are claimed.</summary>
    public static Outcome? Handle(PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (channel != 4 || function != MessageFn) return null;
        var names = args.HottaNames(out int type);
        return new Outcome(player, $"menu news {type} {string.Join(".", names)}", []);
    }
}
