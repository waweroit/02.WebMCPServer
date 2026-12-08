using System.Diagnostics;
using System.Text.Json;
using GoogleAiMode;
using Microsoft.Playwright;
using ModelContextProtocol;

namespace WebMCPSServer;

internal sealed class BrowserReader(WebMcpSettings settings, PublicHttp http, ILogger<BrowserReader> logger) : IDisposable
{
    private readonly SemaphoreSlim _slot = new(1, 1);
    private const int MaxRequests = 60;
    private const int ByteBudget = 12 * 1024 * 1024;
    private const int MaxResourceBytes = 2 * 1024 * 1024;
    private static readonly string[] ForwardedHeaders =
    [
        "Content-Security-Policy", "X-Content-Type-Options", "Access-Control-Allow-Origin",
        "Access-Control-Allow-Headers", "Access-Control-Allow-Methods", "Cross-Origin-Resource-Policy",
        "Cross-Origin-Opener-Policy", "Cross-Origin-Embedder-Policy", "Referrer-Policy"
    ];

    internal async Task<AiModeResult> SearchGoogleAiModeAsync(string query, string language, string country,
        int timeoutSeconds, CancellationToken cancellationToken)
    {
        var url = GoogleAiModePage.CreateUrl(query, language, country);
        cancellationToken.ThrowIfCancellationRequested();
        RequireBrowser();
        var elapsed = Stopwatch.StartNew();
        await _slot.WaitAsync(cancellationToken);
        DirectoryInfo? workspace = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var proxy = new GoogleBrowserProxy();
            using var playwright = await Playwright.CreateAsync();
            cancellationToken.ThrowIfCancellationRequested();
            workspace = Directory.CreateTempSubdirectory("WebMcp.GoogleAiMode.");
            // Keep persistent user data outside the disposable per-call artifacts directory.
            // Never share this profile with the generic web renderer or another server instance.
            var profileDirectory = string.IsNullOrWhiteSpace(settings.GoogleAiModeProfileDirectory)
                ? Path.Combine(workspace.FullName, "profile")
                : Path.GetFullPath(settings.GoogleAiModeProfileDirectory);
            Directory.CreateDirectory(profileDirectory);
            await using var context = await playwright.Chromium.LaunchPersistentContextAsync(profileDirectory, new()
            {
                Headless = true,
                ChromiumSandbox = OperatingSystem.IsLinux(),
                ExecutablePath = settings.BrowserExecutablePath,
                Timeout = RemainingMs(),
                Args = ChromiumArgs(proxy.Address),
                ArtifactsDir = workspace.CreateSubdirectory("artifacts").FullName,
                Locale = language,
                ServiceWorkers = ServiceWorkerPolicy.Block,
                AcceptDownloads = false
            });
            cancellationToken.ThrowIfCancellationRequested();
            await context.RouteWebSocketAsync("**/*", socket => socket.CloseAsync()).WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync().WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await page.GotoAsync(url.AbsoluteUri, new()
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = RemainingMs(15_000)
            }).WaitAsync(cancellationToken);

            var budget = TimeSpan.FromSeconds(timeoutSeconds - 1) - elapsed.Elapsed;
            var script = $"query => JSON.stringify(({GoogleAiModePage.SnapshotScript})(query))";
            return await GoogleAiModePage.ReadAsync(query, url, budget > TimeSpan.Zero ? budget : TimeSpan.Zero,
                async token =>
                {
                    var json = await page.EvaluateAsync<string>(script, query).WaitAsync(token);
                    return JsonSerializer.Deserialize<AiModeSnapshot>(json)
                        ?? throw new McpException("Chromium could not read the Google AI Mode page.");
                }, cancellationToken);
        }
        catch (Exception error) when (error is PlaywrightException or System.ComponentModel.Win32Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogDebug(error, "Playwright failed while opening Google AI Mode.");
            throw new McpException("Chromium could not open Google AI Mode. Verify browser installation and network access.");
        }
        finally
        {
            try
            {
                if (workspace is not null)
                    await DeleteBrowserWorkspaceAsync(workspace);
            }
            finally
            {
                _slot.Release();
            }
        }

        float RemainingMs(int cap = 12_000) => Math.Clamp(timeoutSeconds * 1000 - elapsed.ElapsedMilliseconds, 1, cap);
    }

    internal async Task<PageResult> OpenAsync(Uri url, int maxTextChars, int maxLinks, CancellationToken cancellationToken)
    {
        RequireBrowser();

        await _slot.WaitAsync(cancellationToken);
        try
        {
            // Resolve the initial document before navigation. Playwright routing does not
            // intercept every browser-managed redirect, and the renderer has no direct egress.
            var (documentUrl, initialResponse) = await http.GetAsync(url, cancellationToken);
            RouteFulfillOptions initialDocument;
            using (initialResponse)
            {
                PublicHttp.RequireSuccess(initialResponse, "Page");
                initialDocument = await PrepareResponseAsync(initialResponse, cancellationToken);
            }

            using var playwright = await Playwright.CreateAsync();
            await using var browser = await LaunchAsync(playwright);
            await using var context = await browser.NewContextAsync(new()
            {
                ServiceWorkers = ServiceWorkerPolicy.Block,
                AcceptDownloads = false
            });
            var requestCount = 0;
            var initialPending = 1;
            long totalBytes = initialDocument.BodyBytes!.Length;
            await context.RouteWebSocketAsync("**/*", socket => socket.CloseAsync());
            await context.RouteAsync("**/*", async route =>
            {
                if (Interlocked.Increment(ref requestCount) > MaxRequests
                    || Interlocked.Read(ref totalBytes) >= ByteBudget
                    || route.Request.Method is not ("GET" or "OPTIONS")
                    || route.Request.ResourceType is "image" or "media" or "font")
                {
                    await AbortAsync(route);
                    return;
                }

                try
                {
                    var target = PublicHttp.ParseUrl(route.Request.Url);
                    if (route.Request.IsNavigationRequest && target.Equals(documentUrl)
                        && Interlocked.Exchange(ref initialPending, 0) == 1)
                    {
                        await route.FulfillAsync(initialDocument);
                        return;
                    }

                    void ForwardRequestHeaders(HttpRequestMessage request)
                    {
                        foreach (var header in route.Request.Headers)
                        {
                            if (header.Key is "origin" or "accept" or "access-control-request-headers" or "access-control-request-method")
                                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                        }
                    }

                    Uri finalUrl = target;
                    HttpResponseMessage upstream;
                    if (route.Request.Method == "GET")
                    {
                        (finalUrl, upstream) = await http.GetAsync(target, cancellationToken, configure: ForwardRequestHeaders);
                    }
                    else
                    {
                        using var preflight = new HttpRequestMessage(HttpMethod.Options, target);
                        ForwardRequestHeaders(preflight);
                        upstream = await http.SendAsync(preflight, cancellationToken);
                    }

                    using (upstream)
                    {
                        // Chrome associates a fulfilled response with the request's original
                        // origin. Do not serve cross-origin redirected content under that origin.
                        if (!finalUrl.GetLeftPart(UriPartial.Authority).Equals(target.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
                            || (route.Request.IsNavigationRequest && !finalUrl.Equals(target)))
                        {
                            await AbortAsync(route);
                            return;
                        }
                        var data = await PrepareResponseAsync(upstream, cancellationToken);
                        if (Interlocked.Add(ref totalBytes, data.BodyBytes!.Length) > ByteBudget)
                            await AbortAsync(route);
                        else
                            await route.FulfillAsync(data);
                    }
                }
                catch (Exception error) when (error is McpException or PlaywrightException or IOException or OperationCanceledException)
                {
                    await AbortAsync(route);
                }
            });

            var page = await context.NewPageAsync();
            var response = await page.GotoAsync(documentUrl.AbsoluteUri, new()
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 15_000
            }).WaitAsync(cancellationToken);
            if (response is null || response.Status >= 400)
                throw new McpException($"Chromium navigation returned HTTP {response?.Status.ToString() ?? "unknown"}.");

            try { await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new() { Timeout = 3_000 }).WaitAsync(cancellationToken); }
            catch (TimeoutException) { }

            var finalUrl = PublicHttp.ParseUrl(page.Url);
            var snapshot = await page.EvaluateAsync<BrowserSnapshot>("""
                ({ textLimit, linkLimit }) => {
                    const main = document.querySelector('main, [role=main], article') || document.body;
                    const seen = new Set();
                    const links = [];
                    for (const a of document.querySelectorAll('a[href]')) {
                        if (links.length >= linkLimit) break;
                        if (!/^https?:/.test(a.href) || a.href.length > 4096) continue;
                        const url = a.href.split('#')[0];
                        if (seen.has(url)) continue;
                        seen.add(url);
                        links.push({ Url: url, Text: (a.innerText || '').trim().slice(0, 300) });
                    }
                    return { Title: document.title.slice(0, 500), Text: (main?.innerText || '').trim().slice(0, textLimit), Links: links };
                }
                """, new { textLimit = maxTextChars == 0 ? 0 : maxTextChars + 1, linkLimit = maxLinks }).WaitAsync(cancellationToken);
            var links = snapshot.Links
                .Select(link => (Url: PageReader.LinkUrl(finalUrl, link.Url), link.Text))
                .Where(link => link.Url is not null)
                .Select(link => new WebLink(link.Url!.AbsoluteUri, link.Text))
                .ToArray();
            return PageReader.CreateResult(url, finalUrl, response.Status, "text/html",
                snapshot.Title, snapshot.Text, maxTextChars, links, "chromium");
        }
        catch (Exception error) when (error is PlaywrightException or System.ComponentModel.Win32Exception)
        {
            logger.LogDebug(error, "Playwright failed during page rendering.");
            throw new McpException("Chromium could not render the page. Verify browser installation and sandbox support, or retry with HTTP mode.");
        }
        finally
        {
            _slot.Release();
        }
    }

    private Task<IBrowser> LaunchAsync(IPlaywright playwright) => playwright.Chromium.LaunchAsync(new()
    {
        Headless = true,
        ChromiumSandbox = OperatingSystem.IsLinux(),
        ExecutablePath = settings.BrowserExecutablePath,
        Timeout = 12_000,
        Args = ChromiumArgs()
    });

    private static string[] ChromiumArgs(string? proxy = null) =>
    [
        $"--proxy-server={proxy ?? "http://127.0.0.1:1"}",
        "--proxy-bypass-list=<-loopback>",
        proxy is null ? "--host-resolver-rules=MAP * ~NOTFOUND" : "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1",
        "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
        "--disable-quic"
    ];

    private async Task DeleteBrowserWorkspaceAsync(DirectoryInfo workspace)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                workspace.Delete(recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt == 4)
                {
                    logger.LogWarning(error, "Could not remove the temporary Google AI Mode browser workspace.");
                    return;
                }
                await Task.Delay(150);
            }
        }
    }

    private void RequireBrowser()
    {
        if (!settings.BrowserEnabled)
            throw new McpException("JavaScript rendering is disabled. Start the server with WebMcp__BrowserEnabled=true and Chromium installed.");
    }

    private static async Task<RouteFulfillOptions> PrepareResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in ForwardedHeaders)
        {
            if (response.Headers.TryGetValues(header, out var values)
                || response.Content.Headers.TryGetValues(header, out values))
                headers[header] = string.Join(", ", values);
        }
        return new RouteFulfillOptions
        {
            Status = (int)response.StatusCode,
            ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream",
            Headers = headers,
            BodyBytes = await PublicHttp.ReadBytesAsync(response.Content, MaxResourceBytes, cancellationToken)
        };
    }

    private static async Task AbortAsync(IRoute route)
    {
        try { await route.AbortAsync(); }
        catch (PlaywrightException) { }
    }

    public void Dispose() => _slot.Dispose();

    private sealed class BrowserSnapshot
    {
        public string Title { get; set; } = "";
        public string Text { get; set; } = "";
        public BrowserLink[] Links { get; set; } = [];
    }

    private sealed class BrowserLink
    {
        public string Url { get; set; } = "";
        public string Text { get; set; } = "";
    }
}
