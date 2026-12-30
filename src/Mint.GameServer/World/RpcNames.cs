using System.Text.Json;

namespace Mint.GameServer.World;

/// <summary>Names of the 1.6.0 network functions (Data/Configs/Mint/RpcNames.json), for the log only.</summary>
internal static class RpcNames
{
    static readonly Lazy<Dictionary<string, Dictionary<string, string>>> Names = new(() =>
    {
        string path = Path.Combine(Data.GameDataManager.ResolveConfigDirectory(), "Mint", "RpcNames.json");
        try { return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(path)) ?? []; }
        catch (Exception ex) when (ex is IOException or JsonException) { return []; }
    });

    /// <param name="channel">3 = PlayerController, 4 = PlayerState, 5 = pawn.</param>
    public static string Describe(int channel, int function) =>
        Names.Value.GetValueOrDefault(channel.ToString())?.GetValueOrDefault(function.ToString()) is { } name
            ? $"fn={function} {name}" : $"fn={function}";
}
