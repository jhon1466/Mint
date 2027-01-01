using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Only for the offline checks: with MINT_RPC_AUDIT set to a folder, every RPC that is built is written down, to be read again
/// with the declaration that the game has for it.
/// </summary>
internal static class RpcAudit
{
    static readonly string? Folder = Environment.GetEnvironmentVariable("MINT_RPC_AUDIT");
    static readonly HashSet<string> Seen = [];

    public static bool Note(int channel, int function, Action<RpcWriter> args)
    {
        if (string.IsNullOrEmpty(Folder)) return true;
        try
        {
            var bits = new BitWriter();
            args(new RpcWriter(bits));
            string line = $"{channel} {function} {bits.Position} {Convert.ToHexString(bits.ToRawBytes())}";
            lock (Seen)
                if (Seen.Add(line)) File.AppendAllText(Path.Combine(Folder, $"{Environment.ProcessId}.txt"), line + "\n");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { } // the message itself will tell when it is really sent
        return true;
    }
}
