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

    public sealed record Request(string? Id = null, long? Amount = null, int? Level = null, int? Breakthrough = null, int? Awaken = null, string? Ability = null,
        uint Serial = 0, int? Row = null, int? Column = null, string? Item = null, string[]? Parts = null, int? Index = null, string[]? Characters = null, string? Name = null);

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
        api.MapGet("/accounts/{uid}/needs", (string uid, string? ids, int? level, int? ability, int? fork, int? module, bool? extras) =>
        {
            if (database.FindPlayer(uid) is not { } p) return Fail(404, "esa cuenta no existe");
            var goal = new BuildSystem.Goal(level ?? 0, ability ?? 0, fork ?? 0, module ?? 0, extras ?? false);
            return Results.Json(BuildSystem.Missing(data, p, (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), goal)
                .Select(n => new { id = n.ItemId, name = Name(n.ItemId), need = n.Amount, owned = n.Owned }));
        });
        api.MapDelete("/accounts/{uid}", (string uid) =>
        {
            if (world.OnlinePlayer == uid) return Fail(409, "la cuenta está jugando: cierra el juego antes de borrarla");
            return database.DeletePlayer(uid) is { } backup ? Results.Json(new { message = $"cuenta borrada; copia en {backup}", live = false }) : Fail(404, "esa cuenta no existe");
        });
        api.MapPost("/accounts/{uid}/{operation}", async (string uid, string operation, HttpContext http) =>
        {
            var body = await http.Request.ReadFromJsonAsync<Request>() ?? new();
            if (Teams(operation, body) is { } teams)
            {
                var team = await world.ChangeTeamsAsync(uid, teams);
                return team.Ok ? Results.Json(new { message = team.Text, live = team.Live }) : Fail(409, team.Text);
            }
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

    const int TeamCount = 6, MaxTeamName = 64;
    static Func<FormationSystem.State, (FormationSystem.State?, string)>? Teams(string name, Request r) => name switch
    {
        "team" => state =>
        {
            if (r.Index is not (>= 0 and < TeamCount) || r.Name is { Length: > MaxTeamName }) return (null, "ese equipo no existe");
            int index = r.Index.Value;
            var teams = state.Formations.ToList();
            while (teams.Count <= index) teams.Add(new PlayerFormation("", []));
            teams[index] = teams[index] with { Characters = r.Characters is null ? teams[index].Characters : [.. r.Characters], Name = r.Name ?? teams[index].Name };
            return (new FormationSystem.State(teams, state.Active), $"equipo {index + 1}: {string.Join(", ", teams[index].Characters)}");
        },
        "team-active" => state => r.Index is >= 0 && r.Index < state.Formations.Count && state.Formations[r.Index.Value].Characters.Count > 0
            ? (state with { Active = r.Index.Value }, $"equipo {r.Index + 1} activado") : (null, "ese equipo está vacío"),
        _ => null,
    };

    Outcome GiveBond(PlayerProfile p, string id, long points)
    {
        if (points is < 1 or > 1_000_000) return Outcome.Refuse("los puntos deben estar entre 1 y 1000000");
        if (LikeabilitySystem.Roles(data, p).FirstOrDefault(r => r.RoleId.Equals(id, StringComparison.OrdinalIgnoreCase)) is not { } role) return Outcome.Refuse("ese personaje no tiene vínculo");
        if (role.Level >= data.Likeability.Roles[role.RoleId].Levels.Count) return Outcome.Refuse("ya está en el último nivel de vínculo");
        return LikeabilitySystem.Gain(data, p, id, (int)points) is { } done ? new Outcome(done.Player, $"{id}: {points} puntos de vínculo", done.Messages) : Outcome.Refuse("ese personaje no tiene vínculo");
    }

    /// <summary>A gift from the bag, with the rules and the daily limit of the game.</summary>
    Outcome GiveGift(PlayerProfile p, string id, string item)
    {
        var done = LikeabilitySystem.Give(data, p, id, item, DateTimeOffset.Now);
        return done.Player is not null ? done : Outcome.Refuse(done.Description switch
        {
            "no gifts left today" => "hoy ya no se pueden dar más regalos a ese personaje",
            var why when why.EndsWith("is not owned") => "no tiene ese regalo en la mochila",
            var why when why.EndsWith("last level") => "ya está en el último nivel de vínculo",
            _ => "ese objeto no se le puede regalar",
        });
    }

    const int MaxModules = 20;
    Outcome GiveModule(PlayerProfile p, string id, long amount, int level)
    {
        if (!data.Equipment.Modules.TryGetValue(id, out var info)) return Outcome.Refuse($"el módulo {id} no existe");
        if (amount is < 1 or > MaxModules) return Outcome.Refuse($"la cantidad debe estar entre 1 y {MaxModules}");
        if (level < 0 || level > info.MaxLevel) return Outcome.Refuse($"el nivel debe estar entre 0 y {info.MaxLevel}");
        // By the same road as a prize of the game, so that achievements and tasks count them (E-95); only the level is chosen here.
        var given = RewardSystem.Apply(data, p, [new(id, amount)]);
        var after = given with { Modules = [.. given.Modules!.Select(m => m.Serial >= p.NextItemSerial ? m with { Level = level } : m)] };
        var messages = new List<Outgoing>();
        ProgressionSystem.AddStacks(messages, p, after, Reason, toast: true);
        return new Outcome(after, $"{amount} x {id}", messages);
    }

    Func<PlayerProfile, Func<string, uint>, Outcome>? Operation(string name, Request r)
    {
        string id = r.Id?.Trim() ?? "";
        switch (name)
        {
            case "build": return (p, serialOf) => BuildSystem.Apply(data, p, id, r.Parts ?? [], serialOf, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Random.Shared);
            case "equip-fork": return (p, serialOf) => ProgressionSystem.EquipFork(p, id, r.Serial, serialOf);
            case "equip-module": return (p, serialOf) => ModuleSystem.Fit(data, p, id, r.Serial, r.Row, r.Column, serialOf);
            case "remove-module": return (p, serialOf) => ModuleSystem.TakeOff(data, p, r.Serial, serialOf);
            case "clear-modules": return (p, serialOf) => ModuleSystem.Empty(data, p, id, serialOf);
        }
        return Simple(name, r) is { } simple ? (p, _) => simple(p) : null;
    }

    Func<PlayerProfile, Outcome>? Simple(string name, Request r)
    {
        string id = r.Id?.Trim() ?? "";
        return name switch
        {
            "fork-level" => p => ProgressionSystem.SetForkLevel(data.Progression, p, r.Serial, r.Level ?? 0),
            "module-level" => p => ModuleSystem.SetLevel(data, p, r.Serial, r.Level ?? -1),
            "modules" => p => GiveModule(p, id, r.Amount ?? 1, r.Level ?? 0),
            "bond" => p => GiveBond(p, id, r.Amount ?? 0),
            "gift" => p => GiveGift(p, id, r.Item?.Trim() ?? ""),
            "items" => p => GiveItem(p, id, r.Amount ?? 1),
            "remove-item" => p => RemoveItem(p, id, r.Amount ?? 1),
            "forks" => p => GiveFork(p, id, r.Amount ?? 1),
            "characters" => p => GiveCharacters(p, [id]),
            "all-characters" => p => GiveCharacters(p, Playable(p).Where(c => !Owns(p, c)).ToList()),
            "character-level" => p => ProgressionSystem.SetLevel(data.Progression, p, id, r.Level ?? 0),
            "character-breakthrough" => p => ProgressionSystem.SetBreakthrough(data.Progression, p, id, r.Breakthrough ?? 0),
            "character-awaken" => p => ProgressionSystem.SetAwaken(data, p, id, r.Awaken ?? 0),
            "character-ability" => p => ProgressionSystem.SetAbility(data.Progression, p, id, r.Ability?.Trim() ?? "", r.Level ?? 0),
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
    bool IsStack(string id, ItemInfo item) => item.Type != "FORK" && item.Type != "VEHICLE_KEY" && (!ShopSystem.Unsupported.Contains(item.Type) || data.Progression.VehiclePaints.Contains(id)) &&
        (!item.AutoUse || item.Unlock is not null || item.AutoUseDropId is { } drop && Opens(drop) || item.Uses?.Any(u => u.Kind is ItemUseKind.Affinity or ItemUseKind.Dye or ItemUseKind.Stamina || u.Kind == ItemUseKind.Pack && Opens(u.Target)) == true || id.Equals(RewardSystem.RoleExpItem, StringComparison.OrdinalIgnoreCase));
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
                if (RewardSystem.Resolve(data, drop, p.RoleLevel, AppraisalSystem.Current(data, p), Random.Shared) is not { Count: > 0 } pack)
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
        foreach (string id in ids) after = ShopSystem.Tell(data, after, id, 1, messages, Random.Shared);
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
        foreach (string id in ids) after = ShopSystem.Tell(data, after, id, 1, messages, Random.Shared);
        return new Outcome(after, $"vehículos: {string.Join(", ", ids)}", messages);
    }

    const int Reason = 86; // same as other server gifts
    Outcome Reward(PlayerProfile p, IReadOnlyList<RewardSystem.Reward> rewards, string text)
    {
        var after = RewardSystem.Apply(data, p, rewards);
        var messages = new List<Outgoing>();
        ExplorationSystem.AddRoleExp(data, messages, p, after);
        ProgressionSystem.AddStacks(messages, p, after, Reason, toast: true);
        foreach (var reward in rewards) after = ShopSystem.Tell(data, after, reward.ItemId, reward.Amount, messages, Random.Shared);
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
        // The towers also open their part of the map, as when they are reached on foot.
        var fog = missing.Select(t => data.TeleportPoints.GetValueOrDefault(t.PointId)).Where(t => t is { RewardId: "drop_WertheimerTower", UnlockFogId.Length: > 0 }).Select(t => t!.UnlockFogId).Distinct();
        return new Outcome(p with { Teleports = [.. (p.Teleports ?? []).Where(t => known.Contains(t.PointId)), .. missing] }, $"{missing.Count} teletransportes abiertos",
            [.. fog.Select(id => new StateRpc(ExplorationSystem.UnlockFogFn, w => w.Text(id).Bool(true)))]);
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
        modules = data.Equipment.Modules.Values.Select(m => new { id = m.Id, core = m.Core, quality = m.Quality, maxLevel = m.MaxLevel, cells = m.Cells.Count }),
        guides = data.Cultivation.Guides.Values.Where(g => data.PlayableCharacters.Any(c => c.CharacterId == g.CharacterId)).Select(g => new
        {
            id = g.CharacterId, forks = g.Forks.Where(data.Progression.Forks.ContainsKey), core = g.Core, coreMain = g.CoreMain, attributes = g.Attributes,
            pieces = g.Pieces.Select(x => x.Id), board = GuideBoard(g), level = g.Level, forkLevel = g.ForkLevel, moduleLevel = g.ModuleLevel,
            abilities = BuildSystem.Abilities(data.Progression, g),
        }),
        giftItems = data.Likeability.Gifts.Where(g => Name(g.Key).Length > 0).Select(g => new
        {
            id = data.Progression.ItemId(g.Key), name = Name(g.Key), points = g.Value.Points, special = g.Value.Special, unlimited = g.Value.Unlimited,
            canGive = data.Progression.Items.TryGetValue(g.Key, out var item) && IsStack(g.Key, item),
        }),
        maxRoleLevel = data.RoleLevels.Keys.DefaultIfEmpty(0).Max(),
        teleports = data.BigWorldTeleports.Count,
        missions = _missions.Value.Select(m => new { id = m.Id, name = m.Name, kind = m.Kind, played = m.Played, doubts = m.Doubts, reachable = m.Reachable }),
    };

    /// <summary>Same rows as the board of a character; each piece has its number in the list, from 1.</summary>
    IEnumerable<IEnumerable<long>>? GuideBoard(CharacterGuide g) => ModuleSystem.Grid(data.Equipment, g.CharacterId,
        [.. g.Pieces.Select((x, i) => new PlayerModule(x.Id, (uint)i + 1, [], [], Row: x.Row, Column: x.Column))])?.Rows.Select(row => row.Select(slot => slot.State > 0 ? slot.Serial : (long)slot.State));

    int MaxBreakthrough(string characterId)
    {
        if (!data.Progression.Characters.TryGetValue(characterId, out var info)) return 0;
        int max = 0;
        for (int stage = 0; data.Progression.Breakthroughs.ContainsKey($"{info.BreakthroughPack}_{stage}"); stage++) max = stage;
        return max;
    }
    int MaxAwaken(string characterId) => data.Progression.Characters.GetValueOrDefault(characterId)?.MaxAwaken ?? 0;

    readonly Lazy<IReadOnlyList<Mission>> _missions = new(() => MissionBook.Build(data));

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
        characters = (p.Characters ?? []).Select(c => new { id = c.CharacterId, name = CharacterName(c.CharacterId), level = c.Level, breakthrough = c.BreakthroughLevel, awaken = c.AwakenLevel,
            effects = c.EffectSlots().Take(Math.Clamp(c.AwakenLevel, 0, PlayerCharacter.EffectCount)).Where(e => e > 0),
            abilities = data.Progression.Abilities.Where(a => a.Key.Character == c.CharacterId).ToDictionary(a => a.Key.Ability, a => new
            {
                level = c.AbilityLevel(a.Key.Ability), max = ProgressionSystem.MaxAbility(a.Value),
            }),
            stats = Stats(p, c), modules = Modules(ModuleSystem.Fitted(p, c.CharacterId)), board = Board(p, c.CharacterId) }),
        items = (p.Items ?? []).Where(i => !IsFashion(i.ItemId) && !IsVehicleItem(i.ItemId)).Select(i => new { id = i.ItemId, name = Name(i.ItemId), amount = i.Amount }),
        fashions = (p.Items ?? []).Where(i => IsFashion(i.ItemId)).Select(i => new { id = i.ItemId, name = Name(i.ItemId), characterId = FashionCharacter(i.ItemId) }),
        vehicles = (p.Items ?? []).Where(i => IsVehicleItem(i.ItemId)).Select(i => new
        {
            id = i.ItemId, name = Name(i.ItemId), vehicleId = data.Progression.Vehicles.GetValueOrDefault(i.ItemId)?.VehicleId ?? "",
        }),
        forks = (p.Forks ?? []).Select(f => new { id = f.ForkId, name = Name(f.ForkId), serial = f.Serial, level = f.Level, star = f.Star, breakthrough = f.Breakthrough, owner = f.CharacterId }),
        modules = Modules(p.Modules ?? []),
        teams = (p.Formations is { Count: > 0 } teams ? teams : [new PlayerFormation("", [.. p.Formation ?? []])]).Select(f => new { name = f.Name, characters = f.Characters }), activeTeam = p.ActiveFormation,
        bonds = LikeabilitySystem.Roles(data, p).Select(r => (Role: r, Levels: data.Likeability.Roles[r.RoleId].Levels)).Select(b => new
        {
            id = b.Role.RoleId, characterId = (p.Characters ?? []).FirstOrDefault(c => data.Likeability.RoleOf(c.CharacterId)?.Id == b.Role.RoleId)?.CharacterId ?? b.Role.RoleId,
            level = b.Role.Level, maxLevel = b.Levels.Count, value = b.Role.Value, need = b.Role.Level < b.Levels.Count ? b.Levels[b.Role.Level].Needed : 0,
            blocked = b.Role.Level < b.Levels.Count && b.Role.Value >= b.Levels[b.Role.Level].Needed,
        }),
        quests = (p.Quests ?? []).Select(q => new { id = q.QuestId, name = data.World.MissionNames.GetValueOrDefault(data.World.Quests.GetValueOrDefault(q.QuestId)?.Mission ?? "", ""), tracked = q.QuestId.Equals(p.TrackedQuest, StringComparison.OrdinalIgnoreCase) }),
        missions = _missions.Value.Select(m => (m.Id, State: MissionBook.State(m, p))).Where(m => m.State.Length > 0).ToDictionary(m => m.Id, m => m.State), teleports = p.Teleports?.Count(t => t.Unlocked != 0) ?? 0,
    };

    /// <summary>What the game shows on the sheet of a character: its level, weapon, modules and furniture of the home.</summary>
    object? Stats(PlayerProfile p, PlayerCharacter c)
    {
        if (data.GetCharacterStats(c.CharacterId, c.Level, c.BreakthroughLevel) is not { } own) return null;
        var total = AttributeSystem.Total(data, c.CharacterId, own, p.Forks?.FirstOrDefault(f => f.CharacterId == c.CharacterId), ModuleSystem.Fitted(p, c.CharacterId), [.. HomeSystem.Attributes(data, p), .. TycoonSystem.Attributes(data, p)]);
        return new { hp = Math.Round(total.Hp), atk = Math.Round(total.Atk), def = Math.Round(total.Def), added = total.Added };
    }

    IEnumerable<object> Modules(IEnumerable<PlayerModule> modules) => modules
        .Where(m => data.Equipment.Modules.ContainsKey(m.ItemId)).Select(m => (Module: m, Info: data.Equipment.Modules[m.ItemId])).OrderByDescending(m => m.Info.Core).ThenByDescending(m => m.Info.Cells.Count)
        .Select(m => new
        {
            id = m.Module.ItemId, serial = m.Module.Serial, owner = m.Module.CharacterId, core = m.Info.Core, level = m.Module.Level, maxLevel = m.Info.MaxLevel,
            main = m.Module.Base.Select(name => new { name, value = data.Equipment.BaseValue(name, m.Info, m.Module.Level) ?? 0 }),
            extra = m.Module.Random.Take(ModuleSystem.OpenAttributes(m.Info, m.Module.Level)).Select(a => new { name = a.Name, value = a.Value }),
        });

    /// <summary>Rows of the board: -1 is no cell, 0 a free one, otherwise the serial of the module on it.</summary>
    IEnumerable<IEnumerable<long>>? Board(PlayerProfile p, string characterId) => ModuleSystem.Grid(data.Equipment, characterId, ModuleSystem.Fitted(p, characterId))?.Rows
        .Select(row => row.Select(slot => slot.State > 0 ? slot.Serial : (long)slot.State));

    public async ValueTask DisposeAsync() { if (_app is not null) await _app.DisposeAsync(); }
}
