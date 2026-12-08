using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ModelContextProtocol;

namespace WebMCPSServer;

internal sealed class PublicHttp : IDisposable
{
    private const int MaxRedirects = 5;
    internal const int MaxPageBytes = 4 * 1024 * 1024;
    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        MaxConnectionsPerServer = 8,
        MaxResponseHeadersLength = 32,
        ConnectCallback = ConnectPublicAsync
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    internal static Uri ParseUrl(string url)
    {
        if (url.Length > 4096 || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0 || uri.IsLoopback
            || (uri.HostNameType == UriHostNameType.Dns && !uri.IdnHost.TrimEnd('.').Contains('.'))
            || (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var address) && !IsPublic(address)))
        {
            throw new McpException("Expected a public HTTP or HTTPS URL on its default port, without credentials.");
        }
        return uri;
    }

    internal async Task<(Uri Url, HttpResponseMessage Response)> GetAsync(
        Uri url, CancellationToken cancellationToken, string? stayOnHost = null,
        Action<HttpRequestMessage>? configure = null)
    {
        for (var hop = 0; ; hop++)
        {
            if (stayOnHost is not null && !string.Equals(stayOnHost, url.IdnHost, StringComparison.OrdinalIgnoreCase))
                throw new McpException("The redirect left the crawl's starting host.");

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            configure?.Invoke(request);
            var response = await SendAsync(request, cancellationToken);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)
                || response.Headers.Location is not { } location)
            {
                return (url, response);
            }

            response.Dispose();
            if (hop == MaxRedirects)
                throw new McpException("Too many redirects.");
            url = ParseUrl(new Uri(url, location).AbsoluteUri);
        }
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ParseUrl(request.RequestUri!.AbsoluteUri);
        request.Headers.UserAgent.ParseAdd("WebMCPSServer/1.0");
        try
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException error) when (error.InnerException is BlockedAddressException)
        {
            throw new McpException("The hostname resolves to a non-public network address.");
        }
        catch (HttpRequestException)
        {
            throw new McpException("Connection to the upstream server failed.");
        }
    }

    internal static async Task<long> CopyLimitedAsync(
        HttpContent content, Stream destination, long limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > limit)
            throw new McpException($"Response exceeds the {limit}-byte limit.");

        await using var source = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            long total = 0;
            int count;
            while ((count = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                total += count;
                if (total > limit)
                    throw new McpException($"Response exceeds the {limit}-byte limit.");
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }
            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static async Task<byte[]> ReadBytesAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await CopyLimitedAsync(content, buffer, limit, cancellationToken);
        return buffer.ToArray();
    }

    internal static async Task<string> ReadTextAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var bytes = await ReadBytesAsync(content, MaxPageBytes, cancellationToken);
        Encoding encoding = Encoding.UTF8;
        if (content.Headers.ContentType?.CharSet is { } charset)
        {
            try { encoding = Encoding.GetEncoding(charset.Trim('"')); }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
        }
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false), encoding, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    internal static void RequireSuccess(HttpResponseMessage response, string source)
    {
        if (!response.IsSuccessStatusCode)
            throw new McpException($"{source} returned HTTP {(int)response.StatusCode}.");
    }

    private static ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
        => ConnectPublicAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, cancellationToken);

    internal static async ValueTask<Stream> ConnectPublicAsync(string host, int port, CancellationToken cancellationToken)
    {
        var addresses = IPAddress.TryParse(host.Trim('[', ']'), out var address)
            ? [address]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);
        if (addresses.Length == 0 || addresses.Any(candidate => !IsPublic(candidate)))
            throw new BlockedAddressException();

        SocketException? lastError = null;
        foreach (var candidate in addresses)
        {
            var socket = new Socket(candidate.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(candidate, port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException error)
            {
                socket.Dispose();
                lastError = error;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw lastError!;
    }

    private static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 16)
        {
            return (bytes[0] & 0xE0) == 0x20
                && !(bytes[0] == 0x20 && bytes[1] == 0x01 &&
                     (bytes[2] <= 1 || (bytes[2] == 0x0D && bytes[3] == 0xB8)))
                && !(bytes[0] == 0x20 && bytes[1] == 0x02)
                && !(bytes[0] == 0x3F && bytes[1] == 0xFF && bytes[2] < 16);
        }

        return bytes[0] switch
        {
            0 or 10 or 127 or >= 224 => false,
            100 when bytes[1] is >= 64 and <= 127 => false,
            169 when bytes[1] == 254 => false,
            172 when bytes[1] is >= 16 and <= 31 => false,
            192 when (bytes[1] == 0 && bytes[2] is 0 or 2) ||
                     (bytes[1] == 88 && bytes[2] == 99) || bytes[1] == 168 => false,
            198 when bytes[1] is 18 or 19 || (bytes[1] == 51 && bytes[2] == 100) => false,
            203 when bytes[1] == 0 && bytes[2] == 113 => false,
            168 when bytes[1] == 63 && bytes[2] == 129 && bytes[3] == 16 => false,
            _ => true
        };
    }

    public void Dispose() => _client.Dispose();

    internal sealed class BlockedAddressException : Exception;
}
