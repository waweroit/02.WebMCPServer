using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using ModelContextProtocol;
using SmartReader;

namespace WebMCPSServer;

internal sealed record WebLink(string Url, string Text);
internal sealed record PageResult(string Url, string FinalUrl, int Status, string? ContentType,
    string Title, string Text, bool Truncated, IReadOnlyList<WebLink> Links, string Mode);

internal sealed class PageReader(PublicHttp http, BrowserReader browser)
{
    internal async Task<PageResult> OpenAsync(string url, int maxTextChars, int maxLinks, bool renderJavaScript,
        CancellationToken cancellationToken, string? stayOnHost = null)
    {
        var uri = PublicHttp.ParseUrl(url);
        if (renderJavaScript)
            return await browser.OpenAsync(uri, maxTextChars, maxLinks, cancellationToken);

        var (finalUrl, response) = await http.GetAsync(uri, cancellationToken, stayOnHost);
        using (response)
        {
            PublicHttp.RequireSuccess(response, "Page");
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            var html = mediaType is "text/html" or "application/xhtml+xml" or null;
            if (!html && !IsText(mediaType!))
                throw new McpException("This URL returns a binary file. Use web_download_url to save it.");

            var body = await PublicHttp.ReadTextAsync(response.Content, cancellationToken);
            if (!html)
                return CreateResult(uri, finalUrl, (int)response.StatusCode, mediaType, "", body, maxTextChars, [], "http");

            var doc = await new HtmlParser().ParseDocumentAsync(body, cancellationToken);
            var baseUrl = LinkUrl(finalUrl, doc.QuerySelector("base[href]")?.GetAttribute("href")) ?? finalUrl;
            var links = doc.QuerySelectorAll("a[href]")
                .Select(anchor => (Url: LinkUrl(baseUrl, anchor.GetAttribute("href")), Text: Compact(anchor.TextContent, 300)))
                .Where(link => link.Url is not null)
                .DistinctBy(link => link.Url)
                .Take(maxLinks)
                .Select(link => new WebLink(link.Url!.AbsoluteUri, link.Text))
                .ToArray();

            string text = "";
            string title = doc.Title ?? "";
            if (maxTextChars > 0)
            {
                foreach (var node in doc.QuerySelectorAll("script, style, template, noscript, nav, footer, [hidden]"))
                    node.Remove();
                var main = doc.QuerySelector("main, [role=main]") ?? doc.QuerySelector("article") ?? doc.Body;
                text = StructuralText(main);
                try
                {
                    using var reader = new Reader(finalUrl.AbsoluteUri, body) { ContinueIfNotReadable = true };
                    var article = await reader.GetArticleAsync(cancellationToken);
                    if (article.Completed && article.IsReadable && article.TextContent?.Trim().Length >= 200)
                    {
                        text = article.TextContent.Trim();
                        title = article.Title ?? title;
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // The document has already been parsed, so the structural extraction remains available.
                }
            }

            return CreateResult(uri, finalUrl, (int)response.StatusCode, mediaType, title, text, maxTextChars, links, "http");
        }
    }

    internal static PageResult CreateResult(Uri url, Uri finalUrl, int status, string? contentType, string title,
        string text, int maxTextChars, IReadOnlyList<WebLink> links, string mode)
        => new(url.AbsoluteUri, finalUrl.AbsoluteUri, status, contentType, Compact(title, 500),
            Clip(text, maxTextChars), text.Length > maxTextChars, links, mode);

    internal static string Clip(string value, int limit)
    {
        if (value.Length <= limit)
            return value;
        if (limit > 0 && char.IsHighSurrogate(value[limit - 1]))
            limit--;
        return value[..limit];
    }

    internal static string Compact(string value, int limit)
        => Clip(Regex.Replace(value.Trim(), @"\s+", " "), limit);

    private static string StructuralText(IElement? element)
    {
        if (element is null)
            return "";
        foreach (var block in element.QuerySelectorAll("br, h1, h2, h3, h4, h5, h6, p, li, pre, blockquote, tr, section, div"))
            block.After(element.Owner!.CreateTextNode("\n"));

        return string.Join('\n', element.TextContent.Split('\n')
            .Select(line => Compact(line, int.MaxValue))
            .Where(line => line.Length > 0));
    }

    internal static Uri? LinkUrl(Uri baseUrl, string? href)
    {
        if (string.IsNullOrWhiteSpace(href) || href.StartsWith('#') || !Uri.TryCreate(baseUrl, href, out var uri)
            || uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort || uri.UserInfo.Length > 0
            || uri.AbsoluteUri.Length > 4096)
            return null;
        return uri.Fragment.Length == 0 ? uri : new UriBuilder(uri) { Fragment = "" }.Uri;
    }

    private static bool IsText(string mediaType)
        => mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
           || mediaType is "application/json" or "application/xml" or "application/javascript" or "application/x-yaml"
           || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)
           || mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase);
}
