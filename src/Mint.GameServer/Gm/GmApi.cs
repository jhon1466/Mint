using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.GameServer.World;

namespace Mint.GameServer.Gm;

/// <summary>
/// HTTP API of the GM tool. Only on this PC (127.0.0.1) and only with the token that the tool passes in MINT_GM_TOKEN;
/// without that variable it does not start. The game never uses it.
/// </summary>
internal sealed class GmApi(GameDataManager data, PlayerDatabase database, WorldServer world, string token) : IAsyncDisposable
{
    public const int DefaultPort = 18090;
    const int MinToken = 24, MaxForks = 20;
    const long MaxItems = 999_999_999;

    public sealed record Request(string? Id = null, long? Amount = null, int? Level = null, int? Breakthrough = null, int? Awaken = null);

    readonly DateTime _started = DateTime.UtcNow;
    readonly byte[] _token = Encoding.UTF8.GetBytes(token);
    WebApplication? _app;
    public int Port { get; private set; }

    public static async Task<GmApi?> StartFromEnvironmentAsync(GameDataManager data, PlayerDatabase database, WorldServer world, Action<string> log)
    {
        string? token = Environment.GetEnvironmentVariable("MINT_GM_TOKEN");
        if (string.IsNullOrEmpty(token)) return null;
        if (token.Length < MinToken) { log($"GM API off: the token needs {MinToken} characters"); return null; }
        var api = new GmApi(data, database, world, token);
        await api.StartAsync(int.TryParse(Environment.GetEnvironmentVariable("MINT_GM_PORT"), out int port) ? port : DefaultPort);
        log($"GM API listening on 127.0.0.1:{api.Port}");
        return api;
    }

    /// <summary>Ctrl+C belongs to the game server.</summary>
    sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    public async Task StartAsync(int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IHostLifetime, NoLifetime>();
        builder.WebHost.ConfigureKestrel(k => { k.Listen(IPAddress.Loopback, port); k.Limits.MaxRequestBodySize = 64 * 1024; });
        var app = _app = builder.Build();
        app.Use(async (http, next) =>
        {
            byte[] sent = Encoding.UTF8.GetBytes(http.Request.Headers["X-GM-Token"].ToString());
            if (!CryptographicOperations.FixedTimeEquals(sent, _token)) { await Error(http, 401, "clave GM incorrecta"); return; }
            // A web page cannot send this header without a CORS permission, which is never given.
            try { await next(http); }
            catch (Exception ex) when (ex is JsonException or BadHttpRequestException) { await Error(http, 400, "petición no válida"); }
        });

        var api = app.MapGroup("/api/gm");
        api.MapGet("/status", () => Results.Json(new
        {
            uptimeSeconds = (long)(DateTime.UtcNow - _started).TotalSeconds, database = database.DatabasePath,
            accounts = database.ListPlayers().Count, online = world.OnlinePlayer,
        }));
        api.MapGet("/catalog", () => Results.Json(Catalog()));
        api.MapGet("/accounts", () => Results.Json(database.ListPlayers().Select(p => Summary(p.Key, p.Value))));
        api.MapGet("/accounts/{uid}", (string uid) => database.FindPlayer(uid) is { } p ? Results.Json(Detail(uid, p)) : Fail(404, "esa cuenta no existe"));
        api.MapDelete("/accounts/{uid}", (string uid) =>
        {
            if (world.OnlinePlayer == uid) return Fail(409, "la cuenta está jugando: cierra el juego antes de borrarla");
            return database.DeletePlayer(uid) is { } backup ? Results.Json(new { message = $"cuenta borrada; copia en {backup}", live = false }) : Fail(404, "esa cuenta no existe");
        });
        api.MapPost("/accounts/{uid}/{operation}", async (string uid, string operation, HttpContext http) =>
        {
            var body = await http.Request.ReadFromJsonAsync<Request>() ?? new();
            if (Operation(operation, body) is not { } decide) return Fail(404, "operación desconocida");
            var (ok, text, live) = await world.ChangeAccountAsync(uid, $"GM {operation}", decide);
            return ok ? Results.Json(new { message = text, live }) : Fail(409, text);
        });
        await app.StartAsync();
        Port = new Uri(app.Urls.First()).Port;
    }

    static IResult Fail(int status, string error) => Results.Json(new { error }, statusCode: status);
    static Task Error(HttpContext http, int status, string error)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(new { error });
    }

    Func<PlayerProfile, Outcome>? Operation(string name, Request r)
    {
        string id = r.Id?.Trim() ?? "";
        return name switch
        {
            "items" => p => GiveItem(p, id, r.Amount ?? 1),
            "remove-item" => p => RemoveItem(p, id, r.Amount ?? 1),
            "forks" => p => GiveFork(p, id, r.Amount ?? 1),
            "characters" => p => GiveCharacters(p, [id]),
            "all-characters" => p => GiveCharacters(p, Playable(p).Where(c => !Owns(p, c)).ToList()),
            "character-level" => p => ProgressionSystem.SetLevel(data.Progression, p, id, r.Level ?? 0),
            "character-breakthrough" => p => ProgressionSystem.SetBreakthrough(data.Progression, p, id, r.Breakthrough ?? 0),
            "character-awaken" => p => ProgressionSystem.SetAwaken(data, p, id, r.Awaken ?? 0),
            "fashions" => p => GiveFashions(p, [id]),
            "all-fashions" => p => GiveFashions(p, FashionIds().Where(f => !OwnsFashion(p, f)).ToList()),
            "vehicles" => p => GiveVehicles(p, [id]),
            "all-vehicles" => p => GiveVehicles(p, VehicleIds().Where(v => !OwnsVehicle(p, v)).ToList()),
            "role-level" => p => RaiseAccount(p, r.Level ?? 0),
            "teleports" => UnlockTeleports,
            "finish-quest" => p => QuestSystem.Skip(data, p, id, Random.Shared),
            _ => null,
        };
    }

    static bool Owns(PlayerProfile p, string character) => p.Characters?.Any(c => c.CharacterId == character) == true;
    bool IsFashion(string id) => data.Progression.Items.TryGetValue(id, out var item) &&
        item.Type.Equals("FASHION", StringComparison.OrdinalIgnoreCase) && Name(id).Length > 0;
    bool OwnsFashion(PlayerProfile p, string id) => p.Items?.Any(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)) == true;
    static string FashionCharacter(string id)
    {
        var match = Regex.Match(id, @"^Fashion_(?:character_)?(\d{3,4})", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : "";
    }
    IEnumerable<string> FashionIds()
    {
        var playable = data.PlayableCharacters.Select(c => c.CharacterId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return data.Progression.Items.Keys
            .Where(id => IsFashion(id) && playable.Contains(FashionCharacter(id)))
            .OrderBy(FashionCharacter).ThenBy(id => id, StringComparer.OrdinalIgnoreCase);
    }
    bool IsVehicleItem(string id) => data.Progression.Items.TryGetValue(id, out var item) &&
        item.Type.Equals("VEHICLE_KEY", StringComparison.OrdinalIgnoreCase) && data.Progression.Vehicles.ContainsKey(id);
    bool OwnsVehicle(PlayerProfile p, string id) => p.Items?.Any(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)) == true;
    /// <summary>
    /// Permanent vehicles: only purchaseable templates, one canonical key per vehicle. This leaves out quest/rental
    /// keys, the generic smart key and legacy keys whose name does not match the vehicle they point to.
    /// </summary>
    IEnumerable<string> VehicleIds()
    {
        return data.Progression.Vehicles.Values
            .Where(v => v.VehicleId.Length > 0 && v.VehicleType.Equals("EVTT_Buy_Template", StringComparison.OrdinalIgnoreCase))
            .GroupBy(v => v.VehicleId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.FirstOrDefault(v => v.Name.Trim().Equals(v.VehicleName.Trim(), StringComparison.OrdinalIgnoreCase)) ?? g.First())
            .Where(v => IsVehicleItem(v.ItemId))
            .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ThenBy(v => v.VehicleId, StringComparer.OrdinalIgnoreCase)
            .Select(v => v.ItemId);
    }

    /// <summary>The two protagonists are the same person: an account only has the one it chose.</summary>
    IEnumerable<string> Playable(PlayerProfile p) =>
        data.PlayableCharacters.Select(c => c.CharacterId).Where(id => !data.Protagonists.Contains(id) || p.Sandbox);

    /// <summary>
    /// Things that stay in the bag, account experience and packs that Mint can open. The client uses the other automatic
    /// items at once (stickers, frames, titles...) and Mint does not know their effect: they would be lost, so they are not offered (F-188).
    /// </summary>
    bool IsStack(string id, ItemInfo item) => item.Type != "FORK" && item.Type != "VEHICLE_KEY" && !ShopSystem.Unsupported.Contains(item.Type) &&
        (!item.AutoUse || item.AutoUseDropId is { } drop && Opens(drop) || id.Equals(RewardSystem.RoleExpItem, StringComparison.OrdinalIgnoreCase));
    /// <summary>Some packs have no content in the tables of the game.</summary>
    bool Opens(string drop) => RewardSystem.Resolve(data, drop, 60, data.WorldLevel(60), Random.Shared) is { Count: > 0 };
    const int MaxPacks = 1000;

    Outcome GiveItem(PlayerProfile p, string id, long amount)
    {
        if (!data.Progression.Items.TryGetValue(id, out var item) || !IsStack(id, item)) return Outcome.Refuse($"{id} no es un objeto que Mint pueda dar");
        if (amount is < 1 or > MaxItems) return Outcome.Refuse($"la cantidad debe estar entre 1 y {MaxItems}");
        if (item.AutoUseDropId is { } drop)
        {
            if (amount > MaxPacks) return Outcome.Refuse($"como mucho {MaxPacks} paquetes a la vez");
            var content = new List<RewardSystem.Reward>();
            for (long i = 0; i < amount; i++)
            {
                if (RewardSystem.Resolve(data, drop, p.RoleLevel, data.WorldLevel(p.RoleLevel), Random.Shared) is not { Count: > 0 } pack)
                    return Outcome.Refuse($"Mint no conoce el contenido de {id}");
                content.AddRange(pack);
            }
            return Reward(p, content.GroupBy(c => c.ItemId).Select(g => new RewardSystem.Reward(g.Key, g.Sum(c => c.Amount))).ToList(), $"{amount} x {id}");
        }
        long owned = p.Items?.FirstOrDefault(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase))?.Amount ?? 0;
        if (item.MaxAmount > 0 && owned + amount > item.MaxAmount) return Outcome.Refuse($"el máximo es {item.MaxAmount} y ya tiene {owned}");
        return Reward(p, [new(id, amount)], $"{amount} x {id}");
    }

    Outcome RemoveItem(PlayerProfile p, string id, long amount)
    {
        if (RewardSystem.Spend(p, [new(id, amount)]) is not { } after) return Outcome.Refuse($"no tiene {amount} x {id}");
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, p, after, Reason);
        return new Outcome(after, $"quitado {amount} x {id}", messages);
    }

    Outcome GiveFork(PlayerProfile p, string id, long amount)
    {
        if (!data.Progression.Forks.ContainsKey(id)) return Outcome.Refuse($"el arma {id} no existe");
        return amount is < 1 or > MaxForks ? Outcome.Refuse($"la cantidad debe estar entre 1 y {MaxForks}") : Reward(p, [new(id, amount)], $"{amount} x {id}");
    }

    Outcome GiveCharacters(PlayerProfile p, IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) return Outcome.Refuse("ya tiene todos los personajes");
        if (ids.FirstOrDefault(id => !Playable(p).Contains(id)) is { } unknown) return Outcome.Refuse($"{unknown} no es un personaje que Mint pueda dar");
        if (ids.FirstOrDefault(id => Owns(p, id)) is { } owned) return Outcome.Refuse($"ya tiene el personaje {owned}");
        // The world announces new characters and brings them to the team (WelcomeCharactersAsync).
        return new Outcome(RewardSystem.Apply(data, p, ids.Select(id => new RewardSystem.Reward(id, 1)).ToList()), $"personajes: {string.Join(", ", ids)}", []);
    }

    Outcome GiveFashions(PlayerProfile p, IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) return Outcome.Refuse("ya tiene todos los trajes");
        if (ids.FirstOrDefault(id => !IsFashion(id)) is { } unknown) return Outcome.Refuse($"{unknown} no es un traje que Mint pueda dar");
        if (ids.FirstOrDefault(id => OwnsFashion(p, id)) is { } owned) return Outcome.Refuse($"ya tiene el traje {owned}");
        var after = RewardSystem.Apply(data, p, ids.Select(id => new RewardSystem.Reward(id, 1)).ToList());
        var messages = new List<Outgoing>();
        // Bulk outfit gifts can be ~80 items: the add notifications are enough; skip 80 extra toasts.
        ProgressionSystem.AddStacks(messages, p, after, Reason, toast: false);
        return new Outcome(after, $"trajes: {string.Join(", ", ids)}", messages);
    }

    Outcome GiveVehicles(PlayerProfile p, IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) return Outcome.Refuse("ya tiene todos los vehículos");
        var allowed = VehicleIds().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.FirstOrDefault(id => !allowed.Contains(id)) is { } unknown) return Outcome.Refuse($"{unknown} no es un vehículo que Mint pueda dar");
        if (ids.FirstOrDefault(id => OwnsVehicle(p, id)) is { } owned) return Outcome.Refuse($"ya tiene el vehículo {owned}");
        var after = RewardSystem.Apply(data, p, ids.Select(id => new RewardSystem.Reward(id, 1)).ToList());
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, p, after, Reason, toast: false);
        return new Outcome(after, $"vehículos: {string.Join(", ", ids)}", messages);
    }

    const int Reason = 86; // same as other server gifts
    Outcome Reward(PlayerProfile p, IReadOnlyList<RewardSystem.Reward> rewards, string text)
    {
        var after = RewardSystem.Apply(data, p, rewards);
        var messages = new List<Outgoing>();
        ExplorationSystem.AddRoleExp(data, messages, p, after);
        ProgressionSystem.AddStacks(messages, p, after, Reason, toast: true);
        return new Outcome(after, text, messages);
    }

    /// <summary>Gives the exact experience, so that rewards, menus and quests of each level come as when playing.</summary>
    Outcome RaiseAccount(PlayerProfile p, int level)
    {
        if (!data.RoleLevels.ContainsKey(level)) return Outcome.Refuse($"el nivel {level} no existe");
        if (level <= p.RoleLevel) return Outcome.Refuse($"la cuenta ya es nivel {p.RoleLevel}; solo se puede subir");
        long exp = -p.RoleExp;
        for (int l = p.RoleLevel; l < level; l++) exp += data.RoleLevels[l].UpgradeExp;
        var after = RewardSystem.AddRoleExp(data, p, exp);
        if (after.RoleLevel != level) return Outcome.Refuse("la tabla de niveles no permite llegar a ese nivel");
        var messages = new List<Outgoing>();
        ExplorationSystem.AddRoleExp(data, messages, p, after);
        return new Outcome(after, $"nivel de cuenta {p.RoleLevel} -> {level}", messages);
    }

    Outcome UnlockTeleports(PlayerProfile p)
    {
        var known = (p.Teleports ?? []).Where(t => t.Unlocked != 0).Select(t => t.PointId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = data.BigWorldTeleports.Where(t => !known.Contains(t.Id)).Select(t => new PlayerTeleport(t.Id)).ToList();
        if (missing.Count == 0) return Outcome.Refuse("ya tiene todos los teletransportes");
        return new Outcome(p with { Teleports = [.. (p.Teleports ?? []).Where(t => known.Contains(t.PointId)), .. missing] }, $"{missing.Count} teletransportes abiertos", []);
    }

    object Catalog() => new
    {
        items = data.Progression.Items.Where(i => IsStack(i.Key, i.Value)).Select(i => new { id = i.Key, name = Name(i.Key), type = i.Value.Type, max = i.Value.MaxAmount }),
        forks = data.Progression.Forks.Keys.Select(id => new { id, name = Name(id) }),
        characters = data.PlayableCharacters.Select(c => new
        {
            id = c.CharacterId, name = CharacterName(c.CharacterId), protagonist = data.Protagonists.Contains(c.CharacterId),
            maxBreakthrough = MaxBreakthrough(c.CharacterId), maxAwaken = MaxAwaken(c.CharacterId),
        }),
        fashions = FashionIds().Select(id => new { id, name = Name(id), characterId = FashionCharacter(id) }),
        vehicles = VehicleIds().Select(id => new { id, name = Name(id), vehicleId = data.Progression.Vehicles[id].VehicleId }),
        maxRoleLevel = data.RoleLevels.Keys.DefaultIfEmpty(0).Max(),
        teleports = data.BigWorldTeleports.Count,
    };

    int MaxBreakthrough(string characterId)
    {
        if (!data.Progression.Characters.TryGetValue(characterId, out var info)) return 0;
        int max = 0;
        for (int stage = 0; data.Progression.Breakthroughs.ContainsKey($"{info.BreakthroughPack}_{stage}"); stage++) max = stage;
        return max;
    }
    int MaxAwaken(string characterId) => data.Progression.Characters.GetValueOrDefault(characterId)?.MaxAwaken ?? 0;

    string Name(string id) => data.Progression.Names.GetValueOrDefault(id, "");
    /// <summary>"Ability_004_Lacrimosa" -> Lacrimosa.</summary>
    string CharacterName(string id) => Name(id) is { Length: > 0 } name ? name : data.AbilityAssets.TryGetValue(id, out var assets) ? assets.Folder.Split('_')[^1] : id;

    object Summary(string uid, PlayerProfile p) => new
    {
        uid, name = p.Name ?? "", level = p.RoleLevel, characters = p.Characters?.Count ?? 0, online = world.OnlinePlayer == uid,
        kind = p.Sandbox ? "todo desbloqueado" : p.TutorialSkipped ? "sin prólogo" : "historia", quest = p.TrackedQuest ?? "",
    };

    object Detail(string uid, PlayerProfile p) => new
    {
        summary = Summary(uid, p), exp = p.RoleExp,
        characters = (p.Characters ?? []).Select(c => new { id = c.CharacterId, name = CharacterName(c.CharacterId), level = c.Level, breakthrough = c.BreakthroughLevel, awaken = c.AwakenLevel }),
        items = (p.Items ?? []).Where(i => !IsFashion(i.ItemId) && !IsVehicleItem(i.ItemId)).Select(i => new { id = i.ItemId, name = Name(i.ItemId), amount = i.Amount }),
        fashions = (p.Items ?? []).Where(i => IsFashion(i.ItemId)).Select(i => new { id = i.ItemId, name = Name(i.ItemId), characterId = FashionCharacter(i.ItemId) }),
        vehicles = (p.Items ?? []).Where(i => IsVehicleItem(i.ItemId)).Select(i => new
        {
            id = i.ItemId, name = Name(i.ItemId), vehicleId = data.Progression.Vehicles.GetValueOrDefault(i.ItemId)?.VehicleId ?? "",
        }),
        forks = (p.Forks ?? []).Select(f => new { id = f.ForkId, name = Name(f.ForkId), serial = f.Serial, level = f.Level, owner = f.CharacterId }),
        quests = (p.Quests ?? []).Select(q => new { id = q.QuestId, tracked = q.QuestId.Equals(p.TrackedQuest, StringComparison.OrdinalIgnoreCase) }),
        completedQuests = p.CompletedQuests?.Count ?? 0, teleports = p.Teleports?.Count(t => t.Unlocked != 0) ?? 0,
    };

    public async ValueTask DisposeAsync() { if (_app is not null) await _app.DisposeAsync(); }
}
