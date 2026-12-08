using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WebMCPSServer;

// Chromium owns the TLS connection, cookies and streaming requests. The proxy
// permits only Google hosts on public IPs, including after browser redirects.
internal sealed class GoogleBrowserProxy : IAsyncDisposable
{
    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "www.google.com", "accounts.google.com", "consent.google.com",
        "www.gstatic.com", "ssl.gstatic.com", "fonts.gstatic.com"
    };

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    internal GoogleBrowserProxy()
    {
        _listener.Start(32);
        Address = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _loop = RunAsync(_stop.Token);
    }

    internal string Address { get; }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var tunnels = new List<Task>();
        try
        {
            for (var index = 0; index < 128; index++)
            {
                var client = await _listener.AcceptTcpClientAsync(cancellationToken);
                tunnels.Add(RelayAsync(client, cancellationToken));
            }
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested
            && error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            await Task.WhenAll(tunnels);
        }
    }

    private static async Task RelayAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            handshake.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var browser = client.GetStream();
                var target = await ReadTargetAsync(browser, handshake.Token);
                if (target is null)
                {
                    await browser.WriteAsync("HTTP/1.1 403 Forbidden\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray(),
                        handshake.Token);
                    return;
                }

                await using var upstream = await PublicHttp.ConnectPublicAsync(target, 443, handshake.Token);
                await browser.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), handshake.Token);
                using var relay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var upload = browser.CopyToAsync(upstream, relay.Token);
                var download = upstream.CopyToAsync(browser, relay.Token);
                await Task.WhenAny(upload, download);
                await relay.CancelAsync();
                await Task.WhenAll(upload, download);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException
                or PublicHttp.BlockedAddressException or ObjectDisposedException)
            {
            }
        }
    }

    private static async Task<string?> ReadTargetAsync(Stream browser, CancellationToken cancellationToken)
    {
        var bytes = new byte[8192];
        var read = 0;
        while (read < bytes.Length)
        {
            var count = await browser.ReadAsync(bytes.AsMemory(read), cancellationToken);
            if (count == 0)
                return null;
            read += count;
            var header = Encoding.ASCII.GetString(bytes, 0, read);
            if (!header.Contains("\r\n\r\n", StringComparison.Ordinal))
                continue;
            var parts = header[..header.IndexOf("\r\n", StringComparison.Ordinal)].Split(' ');
            if (parts.Length != 3 || parts[0] != "CONNECT" || !parts[1].EndsWith(":443", StringComparison.Ordinal))
                return null;
            var host = parts[1][..^4];
            return Hosts.Contains(host) ? host : null;
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _stop.Dispose();
    }
}
