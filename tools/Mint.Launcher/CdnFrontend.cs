using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace Mint.Launcher;

/// <summary>
/// HTTPS server on 127.0.0.1:443 for the CDN hosts redirected by <see cref="HostsFile"/>. The server-list
/// request is answered by Mint SdkServer; any other request is forwarded to the real CDN using IPs
/// resolved before the hosts file was changed (so forwarding never loops back to Mint).
/// </summary>
public sealed class CdnFrontend(string sdkBaseUrl, IReadOnlyDictionary<string, IPAddress[]> realIps, CertificateAuthority ca, Action<string> log)
{
    readonly HttpClient _upstream = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
        ConnectCallback = async (ctx, ct) =>
        {
            var ips = realIps.TryGetValue(ctx.DnsEndPoint.Host, out var known) ? known : await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(ips, ctx.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        },
    });
    TcpListener? _listener;

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, 443);
        _listener.Start();
        log($"HTTPS frontend on 127.0.0.1:443 for {string.Join(", ", realIps.Keys)}");
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var client = await _listener!.AcceptTcpClientAsync(ct);
            _ = Task.Run(() => HandleAsync(client, ct), ct);
        }
    }

    async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            // libcurl in HTGame does not trust Mint's local CA for this SDK host.
            // Inspect only the ClientHello SNI without consuming it, then pass TLS
            // through to the real endpoint so the client validates its real cert.
            string? requestedHost = await PeekServerNameAsync(client.Client, ct);
            if (string.Equals(requestedHost, "plist-yhglo.perfectworld.com", StringComparison.OrdinalIgnoreCase))
            {
                await TunnelAsync(client, requestedHost!, ct);
                return;
            }

            await using var tls = new SslStream(client.GetStream(), false);
            string host = "?";
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificateSelectionCallback = (_, sni) => ca.For(host = sni ?? "localhost"),
                }, ct);
            }
            catch (Exception ex)
            {
                // The main unknown: whether the game verifies certificates against its own trust store.
                log($"TLS REJECTED by client for {host}: {ex.Message}");
                return;
            }
            log($"TLS accepted by client for {host}");
            try { await ServeAsync(tls, host, ct); }
            catch (Exception ex) when (ex is IOException or HttpRequestException) { log($"{host}: {ex.Message}"); }
        }
    }

    async Task TunnelAsync(TcpClient client, string host, CancellationToken ct)
    {
        if (!realIps.TryGetValue(host, out var ips) || ips.Length == 0)
            throw new IOException($"No real upstream IP for {host}");
        using var upstream = new TcpClient();
        try
        {
            await upstream.ConnectAsync(ips[0], 443, ct);
            log($"TLS tunnel {host} -> {ips[0]}:443 (origin certificate)");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var downstream = client.GetStream();
            var upstreamStream = upstream.GetStream();
            var toOrigin = downstream.CopyToAsync(upstreamStream, linked.Token);
            var toClient = upstreamStream.CopyToAsync(downstream, linked.Token);
            await Task.WhenAny(toOrigin, toClient);
            linked.Cancel();
            try { await Task.WhenAll(toOrigin, toClient); }
            catch (OperationCanceledException) { }
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            log($"TLS tunnel {host}: {ex.Message}");
        }
    }

    // Peek a single TLS ClientHello record. A peek leaves every byte untouched for
    // either SslStream or the raw TCP tunnel. Unknown/fragmented hellos use Mint TLS.
    static async Task<string?> PeekServerNameAsync(Socket socket, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var buffer = new byte[16 * 1024 + 5];
        try
        {
            while (true)
            {
                int count = await socket.ReceiveAsync(buffer, SocketFlags.Peek, timeout.Token);
                if (count < 5) { await Task.Delay(10, timeout.Token); continue; }
                if (buffer[0] != 22) return null; // TLS handshake record
                int recordLength = (buffer[3] << 8) | buffer[4];
                if (recordLength < 4 || recordLength + 5 > buffer.Length) return null;
                if (count < recordLength + 5) { await Task.Delay(10, timeout.Token); continue; }
                return ReadClientHelloServerName(buffer.AsSpan(5, recordLength));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    static string? ReadClientHelloServerName(ReadOnlySpan<byte> record)
    {
        if (record.Length < 4 || record[0] != 1) return null;
        int helloLength = (record[1] << 16) | (record[2] << 8) | record[3];
        if (helloLength + 4 > record.Length) return null;
        var hello = record.Slice(4, helloLength);
        int p = 2 + 32; // version and random
        if (p >= hello.Length) return null;
        p += 1 + hello[p]; // session id
        if (p + 2 > hello.Length) return null;
        p += 2 + ((hello[p] << 8) | hello[p + 1]); // cipher suites
        if (p >= hello.Length) return null;
        p += 1 + hello[p]; // compression methods
        if (p + 2 > hello.Length) return null;
        int extensionsEnd = p + 2 + ((hello[p] << 8) | hello[p + 1]);
        p += 2;
        if (extensionsEnd > hello.Length) return null;
        while (p + 4 <= extensionsEnd)
        {
            int type = (hello[p] << 8) | hello[p + 1];
            int length = (hello[p + 2] << 8) | hello[p + 3];
            p += 4;
            if (p + length > extensionsEnd) return null;
            if (type == 0 && length >= 5)
            {
                int nameListLength = (hello[p] << 8) | hello[p + 1];
                int nameStart = p + 2;
                if (nameListLength + 2 > length || hello[nameStart] != 0) return null;
                int nameLength = (hello[nameStart + 1] << 8) | hello[nameStart + 2];
                if (nameLength + 3 > nameListLength) return null;
                return Encoding.ASCII.GetString(hello.Slice(nameStart + 3, nameLength));
            }
            p += length;
        }
        return null;
    }

    async Task ServeAsync(SslStream tls, string host, CancellationToken ct)
    {
        while (await ReadHeadAsync(tls, ct) is { } head)
        {
            var lines = head.Split("\r\n");
            var parts = lines[0].Split(' ');
            string method = parts[0], path = parts[1];
            int bodyLength = lines.Select(l => l.Split(':', 2)).Where(kv => kv.Length == 2 && kv[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                .Select(kv => int.Parse(kv[1].Trim())).FirstOrDefault();
            var body = new byte[bodyLength];
            if (bodyLength > 0) await tls.ReadExactlyAsync(body, ct);

            HttpResponseMessage resp;
            if (path.Contains("OB-NTE-ServerList", StringComparison.OrdinalIgnoreCase))
            {
                log($"SERVER LIST {method} https://{host}{path} -> Mint SdkServer");
                resp = await _upstream.GetAsync(sdkBaseUrl.TrimEnd('/') + path, ct);
            }
            else
            {
                log($"forward {method} https://{host}{path}");
                var req = new HttpRequestMessage(new HttpMethod(method), $"https://{host}{path}");
                if (bodyLength > 0) req.Content = new ByteArrayContent(body);
                foreach (var l in lines.Skip(1))
                {
                    var kv = l.Split(':', 2);
                    if (kv.Length != 2 || kv[0] is "Host" or "Content-Length" or "Connection") continue;
                    if (!req.Headers.TryAddWithoutValidation(kv[0], kv[1].Trim())) req.Content?.Headers.TryAddWithoutValidation(kv[0], kv[1].Trim());
                }
                resp = await _upstream.SendAsync(req, ct);
            }

            var content = await resp.Content.ReadAsByteArrayAsync(ct);
            var sb = new StringBuilder($"HTTP/1.1 {(int)resp.StatusCode} {resp.ReasonPhrase}\r\n");
            foreach (var h in resp.Headers.Concat(resp.Content.Headers))
                if (h.Key is not ("Transfer-Encoding" or "Content-Length" or "Connection"))
                    sb.Append($"{h.Key}: {string.Join(", ", h.Value)}\r\n");
            sb.Append($"Content-Length: {content.Length}\r\nConnection: keep-alive\r\n\r\n");
            await tls.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);
            await tls.WriteAsync(content, ct);
            await tls.FlushAsync(ct);
        }
    }

    /// <summary>Reads an HTTP head (up to the blank line) byte by byte; null at EOF.</summary>
    static async Task<string?> ReadHeadAsync(Stream s, CancellationToken ct)
    {
        var buf = new List<byte>(512);
        var one = new byte[1];
        while (true)
        {
            int n = await s.ReadAsync(one, ct);
            if (n == 0) return buf.Count == 0 ? null : throw new IOException("EOF inside HTTP head");
            buf.Add(one[0]);
            int c = buf.Count;
            if (c >= 4 && buf[c - 4] == '\r' && buf[c - 3] == '\n' && buf[c - 2] == '\r' && buf[c - 1] == '\n')
                return Encoding.ASCII.GetString(buf.ToArray(), 0, c - 4);
            if (c > 64 * 1024) throw new IOException("HTTP head too large");
        }
    }
}
