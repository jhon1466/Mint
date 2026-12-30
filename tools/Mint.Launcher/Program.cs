// Mint.Launcher: starts the official NTE launcher pointed at Mint WITHOUT modifying any game file.
// While running, the Windows hosts file maps the CDN hosts and the SDK account-config host to
// 127.0.0.1; Mint answers only the server list and forwards other HTTPS requests to their real host.
// The temporary hosts lines are removed on exit. Requires administrator (hosts file and port 443).
//   Mint.Launcher [--game "E:\Neverness To Everness\NTEGlobalLauncher.exe"] [--sdk http://127.0.0.1:18080] [--no-launch] [--cleanup]
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using Mint.Launcher;

string Arg(string name, string def) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : def;
void Log(string s) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}");

bool test = args.Contains("--test"); // local test: no hosts change, no game launch
if (!test && !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
{
    Log("ERROR: run as administrator (needed for the hosts file and port 443).");
    return 1;
}
if (args.Contains("--cleanup"))
{
    HostsFile.RemoveAll();
    Log("Mint hosts lines removed.");
    return 0;
}

var game = Arg("--game", @"C:\Program Files\Neverness To Everness\NTEGlobalLauncher.exe");
var sdk = Arg("--sdk", "http://127.0.0.1:18080");
// HTGame's libcurl cannot reliably resolve the SDK account-config host on this machine.
// Pin it through the same local TLS frontend; its upstream connection uses the IP resolved
// below before hosts is changed, so this does not loop back or alter the response.
string[] hosts = ["ntecdn1.perfectworld.com", "ntecdn2.perfectworld.com", "plist-yhglo.perfectworld.com"];

// Resolve the real upstream addresses BEFORE touching the hosts file.
if (!test) HostsFile.RemoveAll();
var realIps = new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase);
foreach (var h in hosts)
    realIps[h] = (await Dns.GetHostAddressesAsync(h)).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
foreach (var (h, ips) in realIps) Log($"real {h} = {string.Join(", ", ips.Select(i => i.ToString()))}");

var frontend = new CdnFrontend(sdk, realIps, new CertificateAuthority(Arg("--ca", Path.Combine(AppContext.BaseDirectory, "mint-ca.pfx"))), Log);
frontend.Start();
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
if (!test) AppDomain.CurrentDomain.ProcessExit += (_, _) => HostsFile.RemoveAll();

try
{
    if (!test)
    {
        HostsFile.Add(hosts);
        Log("hosts: CDN server-list hosts -> 127.0.0.1 (removed automatically on exit)");
    }
    if (!test && !args.Contains("--no-launch"))
    {
        Process.Start(new ProcessStartInfo(game) { WorkingDirectory = Path.GetDirectoryName(game)!, UseShellExecute = true });
        Log($"started {game}");
    }
    await frontend.RunAsync(cts.Token);
}
catch (OperationCanceledException) { }
finally
{
    if (!test)
    {
        HostsFile.RemoveAll();
        Log("hosts restored");
    }
}
return 0;
