using System.Text.Json;

namespace Mint.GameServer.Data;

/// <summary>One piece of the recommended board and the cell from which it is placed.</summary>
public sealed record GuidePiece(string Id, int Row, int Column);
/// <summary>What the game itself recommends for a character on its cultivation screen.</summary>
/// <param name="Forks">Weapons, the best one first.</param>
/// <param name="CoreMain">Main attributes for the cartridge, the best one first.</param>
/// <param name="Attributes">Attributes to look for in the modules, the best one first.</param>
public sealed record CharacterGuide(string CharacterId, IReadOnlyList<string> Forks, string Core, int CoreLevel, IReadOnlyList<string> CoreMain,
    IReadOnlyList<string> Attributes, IReadOnlyList<GuidePiece> Pieces, int ModuleLevel, int Level, int ForkLevel, IReadOnlyDictionary<string, int> Abilities);

/// <summary>DT_CultivationGuideData and DT_EquipmentPlanData (F-312).</summary>
public sealed class CultivationTables
{
    public Dictionary<string, CharacterGuide> Guides { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static CultivationTables Load(string directory)
    {
        var t = new CultivationTables();
        static IEnumerable<JsonElement> List(JsonElement v, string name) =>
            v.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : [];
        static List<string> Names(JsonElement v, string name) => [.. List(v, name).Select(n => n.GetString() ?? "").Where(n => n is not ("" or "None"))];
        static int Int(JsonElement v, string name) => (int)ProgressionTables.Number(v, name);

        ProgressionTables.Rows(directory, "Equipment/DT_EquipmentPlanData", (id, v) =>
        {
            var pieces = List(v, "EquipmentSlots").SelectMany((row, r) => (row.GetString() ?? "").Split(',').Select((cell, c) => new GuidePiece(cell.Trim(), r, c)))
                .Where(p => p.Id is not ("" or "0" or "-1")).ToList();
            t.Guides[id] = new CharacterGuide(id, [], ProgressionTables.Text(v, "CoreID"), Int(v, "CoreLvl"), Names(v, "CoreMainAttrList"),
                Names(v, "RecommendAttrList"), pieces, Int(v, "EquipmentLvl"), 0, 0, new Dictionary<string, int>());
        });
        ProgressionTables.Rows(directory, "Character/CultivationGuide/DT_CultivationGuideData", (id, v) =>
        {
            if (!t.Guides.TryGetValue(id, out var guide) || List(v, "WorldLevelRecommendList").LastOrDefault() is not { ValueKind: JsonValueKind.Object } last) return;
            var abilities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in List(last, "SkillRecommendGradeList").Concat(List(last, "MaleSkillRecommendGradeList")))
                abilities[ProgressionTables.Text(a, "AbilityId")] = Int(a, "RecommendLevel");
            t.Guides[id] = guide with
            {
                Forks = [.. List(v, "RecommendForkList").Select(f => ProgressionTables.Text(f, "ForkItemId")).Where(f => f is not ("" or "None"))],
                Level = Int(last, "CharacterRecommendLevel"), ForkLevel = Int(last, "ForkRecommendLevel"), Abilities = abilities,
            };
        });
        return t;
    }
}
