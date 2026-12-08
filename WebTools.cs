using System.ComponentModel;
using System.Text.Json;
using GoogleAiMode;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace WebMCPSServer;

internal sealed record ServerDetails(string Server, string Version, string Transport, bool JavaScriptRendering, bool GoogleApi,
    bool BraveApi, bool GitHubAuthenticated, bool GoogleAiModeBrowser);
internal sealed record ParallelSearch(IReadOnlyList<SearchHit> Results, IReadOnlyList<SearchReport> Providers);
internal sealed record PageAttempt(string Url, PageResult? Page, string? Error);
internal sealed record ResearchResult(ParallelSearch Search, IReadOnlyList<PageAttempt> Pages);

[McpServerToolType]
internal sealed class WebTools(WebMcpSettings settings, PageReader pages, WebSearch search, DownloadStore downloads, BrowserReader browser)
{
    [McpServerTool(Name = "ServerInfo", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Show the WebMCPSServer version, transport and enabled providers.")]
    public ServerDetails ServerInfo() => new("WebMCPSServer", "1.0.0", settings.Transport, settings.BrowserEnabled,
        !string.IsNullOrWhiteSpace(settings.SerperApiKey), !string.IsNullOrWhiteSpace(settings.BraveApiKey),
        !string.IsNullOrWhiteSpace(settings.GitHubToken), settings.BrowserEnabled);

    [McpServerTool(Name = "web_open_url", ReadOnly = true, UseStructuredContent = true)]
    [Description("Read public HTML, JSON or text and optionally return links. Enable renderJavaScript for client-rendered pages.")]
    public Task<PageResult> OpenUrl(string url, int maxTextChars = 12_000, bool includeLinks = true,
        bool renderJavaScript = false, int timeoutSeconds = 25, CancellationToken cancellationToken = default)
        => ToolRun.WithDeadline(timeoutSeconds, cancellationToken, token => pages.OpenAsync(url,
            Math.Clamp(maxTextChars, 1, 50_000), includeLinks ? 50 : 0, renderJavaScript, token));

    [McpServerTool(Name = "web_extract_links", ReadOnly = true, UseStructuredContent = true)]
    [Description("List absolute links from a public page, optionally after rendering JavaScript.")]
    public Task<PageResult> ExtractLinks(string url, int maxLinks = 50, bool renderJavaScript = false,
        int timeoutSeconds = 25, CancellationToken cancellationToken = default)
        => ToolRun.WithDeadline(timeoutSeconds, cancellationToken, token => pages.OpenAsync(url, 0,
            Math.Clamp(maxLinks, 1, 150), renderJavaScript, token));

    [McpServerTool(Name = "web_crawl_url", ReadOnly = true, UseStructuredContent = true)]
    [Description("Read a small set of same-host pages starting from a public URL. Uses HTTP only.")]
    public Task<IReadOnlyList<PageAttempt>> CrawlUrl(string startUrl, int maxPages = 5, int maxDepth = 1,
        int maxTextCharsPerPage = 3000, int timeoutSeconds = 35, CancellationToken cancellationToken = default)
        => ToolRun.WithDeadline(timeoutSeconds, cancellationToken, async token =>
        {
            var first = await pages.OpenAsync(startUrl, Math.Clamp(maxTextCharsPerPage, 1, 8000), 50, false, token);
            var origin = new Uri(first.FinalUrl);
            List<PageAttempt> results = [new(first.Url, first, null)];
            HashSet<string> visited = new(StringComparer.Ordinal) { first.Url, first.FinalUrl };
            Queue<(PageResult Page, int Depth)> queue = new();
            queue.Enqueue((first, 0));
            var pageLimit = Math.Clamp(maxPages, 1, 12);
            var depthLimit = Math.Clamp(maxDepth, 0, 3);

            while (queue.TryDequeue(out var current) && results.Count < pageLimit)
            {
                if (current.Depth >= depthLimit)
                    continue;
                foreach (var link in current.Page.Links)
                {
                    if (results.Count == pageLimit)
                        break;
                    if (!new Uri(link.Url).IdnHost.Equals(origin.IdnHost, StringComparison.OrdinalIgnoreCase) || !visited.Add(link.Url))
                        continue;
                    var attempt = await TryPageAsync(link.Url, Math.Clamp(maxTextCharsPerPage, 1, 8000), token, origin.IdnHost);
                    results.Add(attempt);
                    if (attempt.Page is { } page)
                    {
                        visited.Add(page.FinalUrl);
                        queue.Enqueue((page, current.Depth + 1));
                    }
                }
            }
            return (IReadOnlyList<PageAttempt>)results;
        });

    [McpServerTool(Name = "web_download_url", Destructive = false, UseStructuredContent = true)]
    [Description("Download a public file to the server's download volume. Returns an ID and HTTP download path.")]
    public Task<DownloadResult> DownloadUrl(string url, int timeoutSeconds = 40, CancellationToken cancellationToken = default)
        => ToolRun.WithDeadline(timeoutSeconds, cancellationToken, token => downloads.DownloadAsync(url, token));

    [McpServerTool(Name = "web_read_download", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read a bounded base64 byte range from a saved download. Continue at nextOffset until endOfFile.")]
    public Task<DownloadChunk> ReadDownload(Guid id, long offset = 0, int maxBytes = 8192, CancellationToken cancellationToken = default)
        => ToolRun.WithDeadline(10, cancellationToken, token => downloads.ReadAsync(id, offset, Math.Clamp(maxBytes, 1, 32_768), token));

    [McpServerTool(Name = "web_search_google", ReadOnly = true, UseStructuredContent = true)]
    [Description("Search Google, using Serper when configured or the public HTML response otherwise.")]
    public Task<SearchReport> SearchGoogle(string query, int maxResults = 8, string language = "pl",
        string country = "pl", int timeoutSeconds = 18, CancellationToken cancellationToken = default)
        => RunSearch("google", query, maxResults, language, country, timeoutSeconds, cancellationToken);

    [McpServerTool(Name = "web_search_google_ai_mode", ReadOnly = true, UseStructuredContent = true)]
    [Description(GoogleAiModePage.Description)]
    public Task<AiModeResult> SearchGoogleAiMode(
        [Description(GoogleAiModePage.QueryDescription)] string query,
        [Description(GoogleAiModePage.LanguageDescription)] string language = "pl",
        [Description(GoogleAiModePage.CountryDescription)] string country = "pl",
        [Description("Request timeout in seconds (1–90).")] int timeoutSeconds = 45,
        CancellationToken cancellationToken = default)
        => ToolRun.WithDeadline(timeoutSeconds, cancellationToken,
            token => browser.SearchGoogleAiModeAsync(query, language, country, Math.Clamp(timeoutSeconds, 1, 90), token));

    [McpServerTool(Name = "web_search_duck_duck_go", ReadOnly = true, UseStructuredContent = true)]
    [Description("Search DuckDuckGo's public HTML results without an API key.")]
    public Task<SearchReport> SearchDuckDuckGo(string query, int maxResults = 8, string language = "pl",
        string country = "pl", int timeoutSeconds = 18, CancellationToken cancellationToken = default)
        => RunSearch("duckduckgo", query, maxResults, language, country, timeoutSeconds, cancellationToken);

    [McpServerTool(Name = "web_search_brave", ReadOnly = true, UseStructuredContent = true)]
    [Description("Search using the configured Brave Search API key.")]
    public Task<SearchReport> SearchBrave(string query, int maxResults = 8, string language = "pl",
        string country = "pl", int timeoutSeconds = 18, CancellationToken cancellationToken = default)
        => RunSearch("brave", query, maxResults, language, country, timeoutSeconds, cancellationToken);

    [McpServerTool(Name = "web_search_parallel", ReadOnly = true, UseStructuredContent = true)]
    [Description("Search Google and DuckDuckGo, plus Brave when configured. Returns unique URLs and per-provider errors.")]
    public Task<ParallelSearch> SearchParallel(string query, int maxResultsPerEngine = 6, string language = "pl",
        string country = "pl", int timeoutSeconds = 20, CancellationToken cancellationToken = default)
        => ToolRun.WithDeadline(timeoutSeconds, cancellationToken,
            token => ParallelAsync(query, Math.Clamp(maxResultsPerEngine, 1, 20), language, country, token));

    [McpServerTool(Name = "web_research_parallel", ReadOnly = true, UseStructuredContent = true)]
    [Description("Search configured providers and read the highest-ranked distinct result pages using HTTP.")]
    public Task<ResearchResult> ResearchParallel(string query, int openTopCombined = 3, int maxTextCharsPerPage = 5000,
        string language = "pl", string country = "pl", int timeoutSeconds = 45, CancellationToken cancellationToken = default)
        => ToolRun.WithDeadline(timeoutSeconds, cancellationToken, async token =>
        {
            var found = await ParallelAsync(query, 8, language, country, token);
            var selected = found.Results.Take(Math.Clamp(openTopCombined, 1, 5));
            var opened = await Task.WhenAll(selected.Select(hit =>
                TryPageAsync(hit.Url, Math.Clamp(maxTextCharsPerPage, 1, 12_000), token)));
            return new ResearchResult(found, opened);
        });

    private Task<SearchReport> RunSearch(string engine, string query, int limit, string language, string country,
        int timeoutSeconds, CancellationToken cancellationToken)
        => ToolRun.WithDeadline(timeoutSeconds, cancellationToken,
            token => search.SearchAsync(engine, query, Math.Clamp(limit, 1, 20), language, country, token));

    private async Task<ParallelSearch> ParallelAsync(string query, int limit, string language, string country, CancellationToken token)
    {
        string[] engines = string.IsNullOrWhiteSpace(settings.BraveApiKey) ? ["google", "duckduckgo"] : ["google", "duckduckgo", "brave"];
        var reports = await Task.WhenAll(engines.Select(async engine =>
        {
            try
            {
                return await ToolRun.WithDeadline(12, token, ct => search.SearchAsync(engine, query, limit, language, country, ct));
            }
            catch (McpException error)
            {
                return new SearchReport(engine, engine, [], error.Message);
            }
        }));
        // Interleave ranks so a single provider does not occupy all research slots.
        var results = reports.SelectMany(report => report.Results.Select((hit, rank) => (hit, rank)))
            .OrderBy(item => item.rank).Select(item => item.hit).DistinctBy(hit => hit.Url, StringComparer.Ordinal).ToArray();
        return new ParallelSearch(results, reports);
    }

    private async Task<PageAttempt> TryPageAsync(string url, int maxChars, CancellationToken token, string? stayOnHost = null)
    {
        try
        {
            var page = await ToolRun.WithDeadline(12, token, ct => pages.OpenAsync(url, maxChars, 50, false, ct, stayOnHost));
            return new PageAttempt(url, page, null);
        }
        catch (McpException error)
        {
            return new PageAttempt(url, null, error.Message);
        }
    }
}

internal static class ToolRun
{
    internal static async Task<T> WithDeadline<T>(int seconds, CancellationToken cancellationToken, Func<CancellationToken, Task<T>> action)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 90)));
        try
        {
            return await action(deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpException("The operation reached its time limit.");
        }
        catch (IOException)
        {
            throw new McpException("The connection or file stream ended before the operation completed.");
        }
        catch (JsonException)
        {
            throw new McpException("The provider returned an invalid response.");
        }
    }
}
