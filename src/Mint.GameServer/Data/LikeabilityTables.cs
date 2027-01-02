using System.Text.Json;

namespace Mint.GameServer.Data;

/// <param name="OnLevel">Level of affinity with <paramref name="Id"/>; otherwise a finished quest.</param>
public sealed record ChatCondition(bool OnLevel, string Id, int Value);
public enum ChatPush { Immediately, SwitchScene, NextDay, GameTime, Delay }
/// <summary>One sentence of a phone chat (FLikeabilityChatItemData).</summary>
/// <param name="Flag">ELikeabilityActiveChatFLagType: mark of the chat in the list of the phone.</param>
/// <param name="RoleId">Character whose affinity the client refreshes when the chat ends.</param>
public sealed record ChatItem(string Id, string ChatId, int Flag, IReadOnlyList<ChatCondition> Conditions, string? Next,
    IReadOnlyList<string?> Options, string? QuestId, string? DropId, ChatPush Push, int Day, int Hour, double Delay, string? RoleId,
    IReadOnlyList<string> HideChats, IReadOnlyList<(string ChatId, IReadOnlyList<string> Items)> Refresh);
/// <param name="Needed">Points to leave the level before (index 0 is level 1).</param>
public sealed record AffinityLevel(int Needed, string? DropId, IReadOnlyList<string> Quests, string? ChatItemId);
public sealed record AffinityRole(string Id, int FirstLevel, IReadOnlyList<AffinityLevel> Levels, IReadOnlyList<(int Level, int Value, string ChatItemId)> Chats);
public sealed record AffinityGift(int Points, IReadOnlyDictionary<string, int> Special, bool Unlimited);

/// <summary>Affinity with the characters and phone chats (F-212).</summary>
public sealed class LikeabilityTables
{
    /// <summary>ELikeabilityActiveChatFLagType: up to here they mark a chat, "CancelActive" takes the mark away.</summary>
    public const int CancelFlag = 8, NoFlag = 9;
    static readonly string[] Flags = ["MainStory", "ExtraStory", "SideStory", "DailyLife", "MainStorySingle", "ExtraStorySingle", "SideStorySingle", "DailyLifeSingle", "CancelActive", "NoOperate"];

    public Dictionary<string, AffinityRole> Roles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, AffinityGift> Gifts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ChatItem> Items { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Group (contact of the phone) of each chat.</summary>
    public Dictionary<string, string> Groups { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Bond of each character (LikeabilityID of DT_Character): Hotori is 1052 and her bond is 1029 (E-139).</summary>
    public Dictionary<string, string> OfCharacter { get; } = new(StringComparer.OrdinalIgnoreCase);
    public AffinityRole? RoleOf(string characterId) => Roles.GetValueOrDefault(OfCharacter.GetValueOrDefault(characterId, characterId));
    public int GiftsPerRole { get; private set; }
    public int GiftsPerDay { get; private set; }

    public static LikeabilityTables Load(string directory)
    {
        var t = new LikeabilityTables();
        static string? Named(JsonElement v, string name) => ProgressionTables.Text(v, name) is { } text && text is not ("" or "None") ? text : null;
        static bool Bool(JsonElement v, string name) => v.TryGetProperty(name, out var b) && b.ValueKind == JsonValueKind.True;
        static IEnumerable<JsonElement> List(JsonElement v, string name) =>
            v.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : [];
        static string Kind(JsonElement v, string name) => ProgressionTables.Text(v, name).Split("::")[^1];
        static List<string> Names(JsonElement v, string name) => [.. List(v, name).Select(n => n.GetString()!).Where(n => n is not ("" or "None"))];
        void Rows(string file, Action<string, JsonElement> row) => ProgressionTables.Rows(directory, "LikeabilitySystem/" + file, row);

        Rows("DT_LikeabilityBaseConfigData", (_, v) =>
        {
            t.GiftsPerRole = (int)ProgressionTables.Number(v, "SendGiftTimes");
            t.GiftsPerDay = (int)ProgressionTables.Number(v, "TotalSendGiftTimes");
        });
        Rows("DT_LikeabilityChatData", (id, v) => { if (Named(v, "GroupId") is { } group) t.Groups[id] = group; });
        Rows("DT_LikeabilityGiftData", (id, v) => t.Gifts[id] = new AffinityGift((int)ProgressionTables.Number(v, "DefaultLikeabilityValue"),
            List(v, "SpeicalGiftDatas").GroupBy(s => ProgressionTables.Text(s, "RoleId"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (int)ProgressionTables.Number(g.First(), "LikeabilityValue"), StringComparer.OrdinalIgnoreCase), Bool(v, "bUnlimit")));
        Rows("DT_LikeabilityRoleData", (id, v) => t.Roles[id] = new AffinityRole(id, (int)ProgressionTables.Number(v, "InitLikeabilityLevel"),
            [.. List(v, "LevelInfo").Select(l => new AffinityLevel((int)ProgressionTables.Number(l, "MaxValue"), Named(l, "AwardId"), Names(l, "Conditions"), Named(l, "ChatItemID")))],
            [.. List(v, "LevelChatInfos").Where(c => Named(c, "ChatItemID") is not null).Select(c =>
                ((int)ProgressionTables.Number(c, "LikeabilityLevel"), (int)ProgressionTables.Number(c, "LikeabilityValue"), Named(c, "ChatItemID")!))]));

        ProgressionTables.Rows(directory, "Character/DT_Character", (id, v) =>
        {
            if (v.TryGetProperty("ElementData", out var element) && element.ValueKind == JsonValueKind.Object && Named(element, "LikeabilityID") is { } bond) t.OfCharacter[id] = bond;
        });

        string chats = Path.Combine(directory, "LikeabilitySystem", "chatitem");
        if (!Directory.Exists(chats)) return t;
        foreach (string file in Directory.EnumerateFiles(chats, "*.json").Order(StringComparer.Ordinal))
            Rows("chatitem/" + Path.GetFileNameWithoutExtension(file), (id, v) => t.Items[id] = new ChatItem(id, ProgressionTables.Text(v, "ChatID"),
                Array.IndexOf(Flags, Kind(v, "ChatFlagType")) is >= 0 and var flag ? flag : NoFlag,
                [.. List(v, "Conditions").Select(c => new ChatCondition(Kind(c, "ChatConditionType") == "LikeabilityLevel", ProgressionTables.Text(c, "ConfigID"), (int)ProgressionTables.Number(c, "ConfigValue")))],
                Named(v, "NextSetenceID"), [.. List(v, "Options").Select(o => Named(o, "NextSetenceID"))], Named(v, "QuestId"), Named(v, "DropID"),
                Enum.TryParse<ChatPush>(Kind(v, "ChatPushType"), out var push) ? push : ChatPush.Immediately,
                (int)ProgressionTables.Number(v, "PustGameTimeDay"), (int)ProgressionTables.Number(v, "PustGameTimeHour"),
                v.TryGetProperty("DelayPushTime", out var delay) && delay.ValueKind == JsonValueKind.Number ? delay.GetDouble() : 0, Named(v, "LikeabilityID"),
                Names(v, "HideChatIDs"), [.. List(v, "ForceRefreshChatDatas").Select(r => (ProgressionTables.Text(r, "ChatID"), (IReadOnlyList<string>)Names(r, "ChatItemIDs")))]));
        return t;
    }
}
