using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol;

namespace WebMCPSServer;

internal sealed record SearchHit(string Url, string Title, string Snippet, string Engine);
internal sealed record SearchReport(string Engine, string Provider, IReadOnlyList<SearchHit> Results, string? Error = null);

internal sealed class WebSearch(PublicHttp http, WebMcpSettings settings)
{
    internal async Task<SearchReport> SearchAsync(string engine, string query, int limit, string language,
        string country, CancellationToken cancellationToken)
    {
        query = query.Trim();
        if (query.Length is 0 or > 400)
            throw new McpException("Search query must contain 1–400 characters.");
        var q = Uri.EscapeDataString(query);
        language = Locale(language, "language");
        country = Locale(country, "country");

        if (engine == "brave")
        {
            if (string.IsNullOrWhiteSpace(settings.BraveApiKey))
                throw new McpException("Configure WebMcp__BraveApiKey to use Brave Search.");
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.search.brave.com/res/v1/web/search?q={q}&count={limit}&country={country}&search_lang={language}&text_decorations=false");
            request.Headers.Add("X-Subscription-Token", settings.BraveApiKey);
            using var json = await ReadProviderAsync(request, "Brave", cancellationToken);
            return FromJson("brave", "brave-api", Field(Field(json.RootElement, "web"), "results"),
                "url", "description", limit);
        }

        if (engine == "google" && !string.IsNullOrWhiteSpace(settings.SerperApiKey))
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://google.serper.dev/search")
            {
                Content = JsonContent.Create(new { q = query, gl = country, hl = language, num = Math.Max(10, limit) })
            };
            request.Headers.Add("X-API-KEY", settings.SerperApiKey);
            using var json = await ReadProviderAsync(request, "Serper", cancellationToken);
            return FromJson("google", "serper", Field(json.RootElement, "organic"), "link", "snippet", limit);
        }

        var google = engine == "google";
        var url = google
            ? new Uri($"https://www.google.com/search?q={q}&hl={language}&gl={country}")
            : new Uri($"https://html.duckduckgo.com/html/?q={q}&kl={country}-{language}");
        var (finalUrl, response) = await http.GetAsync(url, cancellationToken);
        using (response)
        {
            var name = google ? "Google HTML (configure WebMcp__SerperApiKey if access is blocked)" : "DuckDuckGo HTML";
            PublicHttp.RequireSuccess(response, name);
            var html = await PublicHttp.ReadTextAsync(response.Content, cancellationToken);
            var doc = await new HtmlParser().ParseDocumentAsync(html, cancellationToken);
            if (doc.QuerySelector("#challenge-form, #captcha-form, #anomaly-modal, form[action*='anomaly.js']") is not null
                || finalUrl.IdnHost.StartsWith("consent.", StringComparison.OrdinalIgnoreCase)
                || finalUrl.AbsolutePath.StartsWith("/sorry", StringComparison.OrdinalIgnoreCase))
                throw new McpException($"{name} presented a consent page or automated-request challenge.");

            var hits = google
                ? doc.QuerySelectorAll("a h3").Select(heading =>
                  {
                      var anchor = heading.Closest("a")!;
                      return Hit(engine, SearchLink(finalUrl, anchor.GetAttribute("href"), true), heading.TextContent,
                          anchor.ParentElement?.QuerySelector("[data-sncf], .VwiC3b")?.TextContent ?? "");
                  })
                : doc.QuerySelectorAll("a.result__a").Select(anchor =>
                    Hit(engine, SearchLink(finalUrl, anchor.GetAttribute("href"), false), anchor.TextContent,
                        anchor.Closest(".result")?.QuerySelector(".result__snippet")?.TextContent ?? ""));
            var results = Collect(hits, limit);
            if (results.Length == 0 && doc.QuerySelector(".no-results, .result--no-result, #topstuff") is null)
                throw new McpException($"{name} returned no recognizable search results.");

            return new SearchReport(engine, engine + "-html", results);
        }
    }

    private async Task<JsonDocument> ReadProviderAsync(HttpRequestMessage request, string provider, CancellationToken cancellationToken)
    {
        using var response = await http.SendAsync(request, cancellationToken);
        PublicHttp.RequireSuccess(response, provider);
        var bytes = await PublicHttp.ReadBytesAsync(response.Content, PublicHttp.MaxPageBytes, cancellationToken);
        return JsonDocument.Parse(bytes);
    }

    private static SearchReport FromJson(string engine, string provider, JsonElement items,
        string urlField, string snippetField, int limit)
    {
        var hits = items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Select(item => Hit(engine, String(item, urlField), String(item, "title"), String(item, snippetField)))
            : [];
        return new SearchReport(engine, provider, Collect(hits, limit));
    }

    private static SearchHit[] Collect(IEnumerable<SearchHit?> hits, int limit) =>
        hits.OfType<SearchHit>().DistinctBy(hit => hit.Url, StringComparer.Ordinal).Take(limit).ToArray();

    private static SearchHit? Hit(string engine, string? url, string title, string snippet)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || PageReader.LinkUrl(uri, uri.AbsoluteUri) is null || string.IsNullOrWhiteSpace(title))
            return null;
        return new SearchHit(url, PageReader.Compact(title, 400), PageReader.Compact(WebUtility.HtmlDecode(snippet), 1000), engine);
    }

    private static string? SearchLink(Uri baseUrl, string? href, bool google)
    {
        var link = PageReader.LinkUrl(baseUrl, href);
        if (link is null)
            return null;
        var host = link.IdnHost;
        var internalLink = google
            ? host == "google.com" || host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase)
            : host == "duckduckgo.com" || host.EndsWith(".duckduckgo.com", StringComparison.OrdinalIgnoreCase);
        if (!internalLink)
            return link.AbsoluteUri;
        var fields = QueryHelpers.ParseQuery(link.Query);
        return google && link.AbsolutePath == "/url"
            ? fields["q"].FirstOrDefault() ?? fields["url"].FirstOrDefault()
            : !google && link.AbsolutePath.StartsWith("/l/", StringComparison.Ordinal) ? fields["uddg"].FirstOrDefault() : null;
    }

    private static string Locale(string value, string name)
    {
        if (value.Length != 2 || !value.All(char.IsAsciiLetter))
            throw new McpException($"Provide a two-letter {name} code.");
        return value.ToLowerInvariant();
    }

    internal static JsonElement Field(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) ? value : default;

    internal static string String(JsonElement element, string property)
        => Field(element, property) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "";
}
