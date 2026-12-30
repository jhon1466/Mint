using System.Diagnostics;

namespace Mint.Launcher;

/// <summary>
/// Adds/removes Mint's lines in the Windows hosts file (requires administrator). Lines carry a
/// "# Mint" marker so they can always be removed, including stale ones from a crashed run.
/// </summary>
public static class HostsFile
{
    const string Marker = "# Mint";
    static readonly string PathName = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");

    public static void Add(IEnumerable<string> hosts)
    {
        RemoveAll();
        var lines = hosts.Select(h => $"127.0.0.1 {h} {Marker}");
        var text = File.ReadAllText(PathName);
        if (text.Length > 0 && !text.EndsWith('\n')) text += Environment.NewLine;
        File.WriteAllText(PathName, text + string.Join(Environment.NewLine, lines) + Environment.NewLine);
        FlushDns();
    }

    public static void RemoveAll()
    {
        var lines = File.ReadAllLines(PathName);
        var kept = lines.Where(l => !l.TrimEnd().EndsWith(Marker)).ToArray();
        if (kept.Length != lines.Length) File.WriteAllLines(PathName, kept);
        FlushDns();
    }

    static void FlushDns() => Process.Start(new ProcessStartInfo("ipconfig", "/flushdns") { CreateNoWindow = true, UseShellExecute = false })?.WaitForExit();
}
