using System.Text.Json;

namespace Mint.GameServer.Data;

/// <summary>Abilities that Lacrimosa can take from the enemies (DT_LacrimosaCollectionData, F-265).</summary>
public sealed class StealTables
{
    /// <param name="Avatar">Package of the enemy that he becomes.</param>
    public sealed record Steal(string Id, string Ability, string Avatar, float Scale, float Attack)
    {
        public string AvatarName => Avatar[(Avatar.LastIndexOf('/') + 1)..];
    }

    public Dictionary<string, Steal> All { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What an enemy gives, by the name of its row ("mon_14_BP_q110022"). The longest name that fits is its own.</summary>
    public Steal? From(string enemy) => All.Values.Where(s => enemy.StartsWith(s.AvatarName, StringComparison.OrdinalIgnoreCase) && (enemy.Length == s.AvatarName.Length || enemy[s.AvatarName.Length] == '_'))
        .MaxBy(s => s.AvatarName.Length);

    public static StealTables Load(string configDir)
    {
        var tables = new StealTables();
        string path = Path.Combine(configDir, "LacrimosaCollection", "DT_LacrimosaCollectionData.json");
        if (!File.Exists(path)) return tables;
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var row in json.RootElement[0].GetProperty("Rows").EnumerateObject())
        {
            var taken = row.Value.GetProperty("StolenAbilityCollection");
            var ability = taken.GetProperty("AbilityCfg");
            static string Package(JsonElement asset) => asset.GetProperty("AssetPathName").GetString()!.Split('.')[0];
            tables.All[row.Name] = new Steal(row.Name, Package(ability.GetProperty("AbilityClass")), Package(taken.GetProperty("TargetAvatarClass")),
                ability.GetProperty("ChangeAvatarCapsuleScale").GetSingle(), taken.GetProperty("TargetAtk").GetSingle());
        }
        return tables;
    }
}
