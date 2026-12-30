using System.Text.Json;

namespace Mint.GameServer.Data;

/// <param name="Target">Item or notified value of the objective.</param>
/// <param name="Spend">ItemInBag: counts what is spent instead of what is gained.</param>
/// <param name="Exp">Pass experience.</param>
/// <param name="Capped">The experience counts for the weekly maximum.</param>
public sealed record EventTask(string Id, string Refresh, string Objective, string Target, long Amount, int Level, IReadOnlyList<string> Quests,
    bool Spend, string DropId, int Exp, bool Capped);
public sealed record PathSlot(int Index, int Level, string DropId);
public sealed record ForkEntry(string Row, string ForkId, string DropId);
public sealed record PassSeason(string Id, DateTimeOffset Start, DateTimeOffset End, int MaxLevel, IReadOnlyList<string> Tasks, int WeekMaxExp, IReadOnlyList<PassLevel> Levels);
/// <summary>Free reward of a pass level; the other two are part of the paid pass.</summary>
public sealed record PassLevel(int Exp, string ItemId, int Amount, bool Notice);

/// <summary>Events of the phone, hunter's path and combat pass of the 1.6.0 client (F-231).</summary>
public sealed class EventTables
{
    public List<PathSlot> Path { get; } = [];
    /// <summary>Row name and reward of each sign-in day.</summary>
    public List<(string Row, string DropId)> SignIn { get; } = [];
    public List<ForkEntry> Forks { get; } = [];
    public List<EventTask> City { get; } = [];
    public List<EventTask> Goals { get; } = [];
    public Dictionary<string, EventTask> PassTasks { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<PassSeason> Seasons { get; } = [];

    public PassSeason? SeasonAt(DateTimeOffset now) => Seasons.FirstOrDefault(s => now >= s.Start && now < s.End);

    public static EventTables Load(string directory)
    {
        var t = new EventTables();
        static string Text(JsonElement v, string name) => ProgressionTables.Text(v, name);
        static int Number(JsonElement v, string name) => (int)ProgressionTables.Number(v, name);
        static JsonElement Get(JsonElement v, string name) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name, out var o) ? o : default;
        static IEnumerable<JsonElement> Items(JsonElement v, string name) => Get(v, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];
        static List<string> Texts(JsonElement v, string name) => Items(v, name).Select(i => i.GetString() ?? "").ToList();
        void Rows(string file, Action<string, JsonElement> row) => ProgressionTables.Rows(directory, file, row);

        Rows("Activity/DT_ActivityStrongPathDataTable", (_, v) => t.Path.Add(new PathSlot(Number(v, "UniqueID"), Number(v, "HuntLevelReq"), Text(v, "DropID"))));
        Rows("Activity/DT_ActivitySignInDataTable", (id, v) => t.SignIn.Add((id, Text(v, "AwardID"))));
        Rows("Activity/DT_ActivityCollectingForkDataTable", (id, v) => t.Forks.Add(new ForkEntry(id, Text(v, "ForkId"), Text(v, "DropID"))));

        static EventTask Task(string id, JsonElement v)
        {
            var o = Get(v, "ObjectiveInfo");
            var award = Get(v, "QuestAwardData");
            string kind = Text(o, "ObjectiveType").Split("::")[^1];
            string target = Texts(o, "ItemIDArray").FirstOrDefault() ?? (kind switch { "AbyssCompleted" => Text(o, "AbyssID"), "CloneCompleted" => Text(o, "CloneType").Split("::")[^1], "CommonStaminaUsed" => Text(o, "StaminaName"), "EquipmentLevelUp" => Text(o, "ItemType").Split("::")[^1], _ => null }) ?? Text(o, "NotifyItemType").Split("::")[^1];
            int level = kind switch { "StrongPathAward" => Number(o, "RoleLevel"), "SignInAward" => Number(o, "SignInAwardDay"), "AdventureManual" => Number(o, "Chapter"), "AbyssCompleted" => Number(o, "AbyssLevel"), _ => Number(o, "Level") };
            var exp = Items(award, "SimpleAwards").Where(a => Text(a, "ItemID") is "Combat_exp" or "Combat_limitexp").ToList();
            return new EventTask(id, Text(v, "QuestRefreshType").Split("::")[^1], kind, target, Math.Max(1, Number(o, "Amount")), level, Texts(o, kind == "CloneCompleted" ? "CloneIDArray" : "SubQuests"),
                Get(o, "bUseItem").ValueKind == JsonValueKind.True, Text(award, "AwardGroupID"), exp.Sum(a => Number(a, "Amount")), exp.Any(a => Text(a, "ItemID") == "Combat_limitexp"));
        }
        Rows("SimpleQuest/DT_CityGameplaySimpleQuest", (id, v) => t.City.Add(Task(id, v)));
        Rows("SimpleQuest/DT_NewBieSimpleQuest", (id, v) => t.Goals.Add(Task(id, v)));
        Rows("SimpleQuest/DT_CombatAwardQuest", (id, v) => t.PassTasks[id] = Task(id, v));

        var levels = new Dictionary<string, SortedDictionary<int, PassLevel>>(StringComparer.OrdinalIgnoreCase);
        Rows("CombatAward/DT_CombatAwardConfig", (id, v) =>
        {
            int cut = id.LastIndexOf('_');
            if (cut < 0 || !int.TryParse(id[(cut + 1)..], out int level)) return;
            if (!levels.TryGetValue(id[..cut], out var pack)) levels[id[..cut]] = pack = [];
            var free = Get(v, "NormalAward");
            pack[level] = new PassLevel(Number(v, "RequireExp"), Text(free, "ItemID"), Number(free, "Amount"), Get(v, "bIsNeedNoticeActiveAward").ValueKind == JsonValueKind.True);
        });
        Rows("CombatAward/DT_CombatAwardEntranceConfig", (id, v) => t.Seasons.Add(new PassSeason(id, ProgressionTables.OverseaDate(v, "StartDateTime"),
            ProgressionTables.OverseaDate(v, "EndDateTime"), Number(v, "MaxLevel"), [.. Texts(v, "DailyQuestArray"), .. Texts(v, "WeeklyQuestArray"), .. Texts(v, "OnceQuestArray")],
            Number(v, "WeeklyGetMaxExp"), levels.TryGetValue(Text(v, "AwardConfigPackId"), out var rows) ? [.. rows.Values] : [])));
        return t;
    }
}
