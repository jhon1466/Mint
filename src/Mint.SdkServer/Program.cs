using Microsoft.AspNetCore.StaticFiles;
using System.Text.Json;
using System.Text.Json.Nodes;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var contentTypes = new FileExtensionContentTypeProvider();

app.MapGet("/health", () => Results.Json(new { status = "ok" }));

app.MapGet("/serverlister/{profile}/{**tail}", ServeServerListAsync);
app.MapGet("/clientRes/OB-NTE-ServerList/serverlist_hhOS.json", (HttpContext context) =>
{
    var profile = app.Configuration["ServerList:Profile"] ?? "pro";
    return ServeServerList(profile, context);
});

app.MapGet("/gameResource/{**assetPath}", (string? assetPath) =>
{
    if (string.IsNullOrWhiteSpace(assetPath))
        return Results.NotFound();

    var configuredRoot = app.Configuration["ResourcesRoot"] ?? "Resources";
    var root = Path.GetFullPath(configuredRoot, app.Environment.ContentRootPath);
    var candidate = Path.GetFullPath(Path.Combine(root, assetPath.Replace('/', Path.DirectorySeparatorChar)));
    var relative = Path.GetRelativePath(root, candidate);
    if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        return Results.BadRequest(new { error = "Resource path escapes the configured root." });
    if (!File.Exists(candidate))
        return Results.NotFound();

    if (!contentTypes.TryGetContentType(candidate, out var contentType))
        contentType = "application/octet-stream";
    return Results.File(candidate, contentType, enableRangeProcessing: false);
});

app.MapGet("/", () => Results.Json(new
{
    service = "Mint.SdkServer",
    health = "/health",
    serverListRoute = "/clientRes/OB-NTE-ServerList/serverlist_hhOS.json",
    resourceRoute = "/gameResource/{path}"
}));

app.Run();

IResult ServeServerListAsync(string profile, HttpContext context) => ServeServerList(profile, context);

IResult ServeServerList(string profile, HttpContext context)
{
    var section = app.Configuration.GetSection($"ServerLists:{profile}");
    if (!section.Exists())
        return Results.NotFound(new { error = "No server-list profile is configured." });

    int GetInt(string key, int fallback) => int.TryParse(section[key], out var value) ? value : fallback;
    var id = GetInt("DistrictId", 0);
    var port = GetInt("Port", 0);
    var host = section["IP"];
    var sessionName = section["SessionName"];
    if (id <= 0 || port is < 1 or > 65535 || string.IsNullOrWhiteSpace(host) ||
        string.IsNullOrWhiteSpace(sessionName) || !System.Net.IPAddress.TryParse(host, out _))
        return Results.Problem("Configured district requires a positive DistrictId, valid IP/Port and SessionName.", statusCode: StatusCodes.Status500InternalServerError);

    var messages = section.GetSection("Messages").GetChildren()
        .Where(child => !string.IsNullOrWhiteSpace(child.Key) && child.Value is not null)
        .ToDictionary(child => child.Key, child => child.Value!, StringComparer.OrdinalIgnoreCase);
    var dayTime = string.Join(';', messages.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
        .Select(pair => $"{pair.Key}={pair.Value}"));

    // Field names and types follow the observed district-list protocol; every value is Mint configuration.
    var district = new Dictionary<string, object?>
    {
        ["IP"] = host,
        ["Port"] = port,
        ["MinorBuildId"] = GetInt("MinorBuildId", 0),
        ["MaxPlayers"] = GetInt("MaxPlayers", 100),
        ["ClusterId"] = section["ClusterId"] ?? "mint",
        ["MapName"] = section["MapName"] ?? "MintWorld",
        ["AllowDownloadChars"] = GetInt("AllowDownloadChars", 0),
        ["NumPlayers"] = GetInt("NumPlayers", 0),
        ["LastUpdated"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        ["BuildId"] = GetInt("BuildId", 0),
        ["DayTime"] = dayTime,
        ["PerserveDetail"] = null,
        ["GameMode"] = section["GameMode"] ?? "3",
        ["DistrictId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["TestMode"] = GetInt("TestMode", 0),
        ["SessionName"] = sessionName,
        ["ExtendData"] = section["ExtendData"] ?? "",
        ["Recommand"] = GetInt("Recommand", 0),
        ["QueuePlayers"] = GetInt("QueuePlayers", 0),
        ["ServerRegion"] = section["ServerRegion"] ?? "Mint"
    };

    context.Response.Headers.CacheControl = "no-store";
    return Results.Json(new[] { district }, contentType: "application/json; charset=utf-8");
}
