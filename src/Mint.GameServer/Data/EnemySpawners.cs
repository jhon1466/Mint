using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mint.GameServer.Data;

/// <summary>An enemy that fell: the spawn point that the fight names, and its whole health.</summary>
public sealed record FallenEnemy(string Spawner, float Health);

/// <summary>
/// The enemies of each wave of every spawn point of the maps, apart those that wait for others to die (F-339). The messages of a fight do not name the enemy, only its point
/// and its health. Only an enemy that is surely another one is refused: a mission that does not count its enemy has no way out.
/// </summary>
public sealed class EnemySpawners
{
    Dictionary<string, List<string[]>> _points = new(StringComparer.OrdinalIgnoreCase);
    HashSet<string> _classes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Loot group of each enemy (DropGroupID), only of those that have one.</summary>
    readonly Dictionary<string, string> _loot = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Loot of an enemy that fell (F-348), or null when it has none. Its point says which enemies it can be; when they do not leave the same,
    /// its health tells which one fell.
    /// </summary>
    public string? LootOf(FallenEnemy enemy, Func<string, IReadOnlyCollection<float>> healthOf)
    {
        if (!_points.TryGetValue(enemy.Spawner, out var waves)) return null;
        var names = waves.SelectMany(w => w).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Select(n => _loot.GetValueOrDefault(n)).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1
            && names.Where(n => healthOf(n).Contains(enemy.Health)).ToList() is { Count: > 0 } known) names = known;
        return names.Select(n => _loot.GetValueOrDefault(n)).FirstOrDefault(l => l is not null);
    }

    public int Count => _points.Count;
    public IReadOnlyDictionary<string, List<string[]>> Points => _points;

    /// <summary>"/Game/.../mon_01_BP.mon_01_BP_C" is mon_01_BP.</summary>
    public static string ClassOf(string path)
    {
        string name = path[(path.LastIndexOf('.') + 1)..];
        return name.EndsWith("_C", StringComparison.Ordinal) ? name[..^2] : name;
    }

    /// <summary>Whether that enemy can be one of <paramref name="wanted"/>.</summary>
    /// <param name="healthOf">Whole healths of an enemy by its name, for the points with several waves.</param>
    public bool CanBe(FallenEnemy enemy, IReadOnlyList<string> wanted, Func<string, IReadOnlyCollection<float>> healthOf)
    {
        if (wanted.Count == 0 || !_points.TryGetValue(enemy.Spawner, out var waves)) return true;
        bool Wanted(string name) => wanted.Contains(name, StringComparer.OrdinalIgnoreCase);
        if (waves.Any(w => w.Any(Wanted)))
        {
            var others = waves.Where(w => !w.Any(Wanted)).SelectMany(w => w).ToList();
            if (others.Count == 0 || others.Any(n => wanted.Any(w => Kin(n, w)))) return true;
            // Waves of which only some are the enemy asked for (the two shapes of B110011): its health tells which one fell.
            if (waves.SelectMany(w => w).Where(Wanted).Any(n => healthOf(n).Contains(enemy.Health))) return true;
            return !others.Any(n => healthOf(n).Contains(enemy.Health));
        }
        var names = waves.SelectMany(w => w).ToList();
        if (names.Any(n => wanted.Any(w => Kin(n, w)))) return true;
        // An enemy of the city does not count for a mission whose own enemies have other names.
        return !wanted.Any(_classes.Contains) && (!names.All(Ordinary) || wanted.Any(Ordinary));
    }

    static bool Ordinary(string name) => name.Contains("_World", StringComparison.OrdinalIgnoreCase) || name.Contains("_Vision", StringComparison.OrdinalIgnoreCase);

    /// <summary>Two enemies made for the same mission, such as mon_02_BP_q110070 and mon_02_BP_q110070_Drop.</summary>
    static bool Kin(string a, string b) => Quest(a) is { } x && Quest(b) is { } y && (x.StartsWith(y, StringComparison.OrdinalIgnoreCase) || y.StartsWith(x, StringComparison.OrdinalIgnoreCase));

    static string? Quest(string name) => Regex.Match(name, @"(?:^|_)([A-Za-z]{1,3}\d{4,})") is { Success: true } m ? m.Groups[1].Value : null;

    public static EnemySpawners Load(string configDir)
    {
        var tables = new EnemySpawners();
        string path = Path.Combine(configDir, "Mint", "EnemySpawners.json");
        if (!File.Exists(path)) return tables;
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        string[] names = [.. json.RootElement.GetProperty("Classes").EnumerateArray().Select(n => n.GetString()!)];
        foreach (var point in json.RootElement.GetProperty("Points").EnumerateObject())
            tables._points[point.Name] = [.. point.Value.EnumerateArray().Select(w => w.EnumerateArray().Select(i => names[i.GetInt32()]).ToArray())];
        tables._classes = new(names, StringComparer.OrdinalIgnoreCase);
        foreach (string file in new[] { "DT_MonsterStaticData_BigWorld", "DT_MonsterStaticData_BigWorld_Gameplay", "DT_MonsterStaticData_BigWorld_Quest" })
            ProgressionTables.Rows(configDir, "Monster/" + file, (id, v) =>
            {
                if (v.TryGetProperty("DropGroupID", out var loot) && loot.GetString() is { Length: > 0 } group && group != "None") tables._loot.TryAdd(id, group);
            });
        return tables;
    }
}
