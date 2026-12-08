using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using static WebMCPSServer.WebSearch;

namespace WebMCPSServer;

internal sealed record GitHubHit(string Name, string Url, string Snippet, string? Path);
internal sealed record GitHubSearchResult(string Kind, int TotalCount, IReadOnlyList<GitHubHit> Results);
internal sealed record GitHubEntry(string Name, string Path, string Type, long Size, string Url);
internal sealed record GitHubDirectory(string Owner, string Repo, string Path, string? Ref, bool Truncated, IReadOnlyList<GitHubEntry> Entries);
internal sealed record GitHubFile(string Owner, string Repo, string Path, string? Ref, string Text, bool Truncated);

internal sealed class GitHubApi(PublicHttp http, WebMcpSettings settings)
{
    private const int FileLimit = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal async Task<GitHubSearchResult> SearchAsync(string kind, string query, int limit, CancellationToken cancellationToken)
    {
        query = query.Trim();
        if (query.Length is 0 or > 400)
            throw new McpException("GitHub query must contain 1–400 characters.");
        if (kind == "code" && string.IsNullOrWhiteSpace(settings.GitHubToken))
            throw new McpException("Configure WebMcp__GitHubToken for GitHub code search.");

        using var response = await SendAsync($"search/{kind}?q={Uri.EscapeDataString(query)}&per_page={limit}",
            "application/vnd.github+json", cancellationToken);
        using var json = JsonDocument.Parse(await PublicHttp.ReadBytesAsync(response.Content, PublicHttp.MaxPageBytes, cancellationToken));
        var hits = json.RootElement.GetProperty("items").EnumerateArray().Take(limit).Select(item => new GitHubHit(
            kind switch
            {
                "code" => String(item, "name"),
                "issues" => String(item, "title"),
                _ => String(item, "full_name")
            },
            String(item, "html_url"),
            PageReader.Clip(String(item, kind == "issues" ? "body" : "description"), 800),
            kind == "code" ? String(item, "path") : null)).ToArray();
        return new GitHubSearchResult(kind, json.RootElement.GetProperty("total_count").GetInt32(), hits);
    }

    internal async Task<GitHubDirectory> ListAsync(string owner, string repo, string path, string? reference, int limit,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(ContentPath(owner, repo, path, reference), "application/vnd.github+json", cancellationToken);
        using var json = JsonDocument.Parse(await PublicHttp.ReadBytesAsync(response.Content, PublicHttp.MaxPageBytes, cancellationToken));
        if (json.RootElement.ValueKind != JsonValueKind.Array)
            throw new McpException("This GitHub path is a file. Use github_get_file.");
        var entries = json.RootElement.EnumerateArray().Take(limit).Select(item => new GitHubEntry(
            String(item, "name"), String(item, "path"), String(item, "type"),
            Field(item, "size").TryGetInt64(out var size) ? size : 0, String(item, "html_url"))).ToArray();
        return new GitHubDirectory(owner, repo, path, reference, json.RootElement.GetArrayLength() > limit, entries);
    }

    internal async Task<GitHubFile> FileAsync(string owner, string repo, string path, string? reference, int maxChars,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new McpException("Provide a repository-relative file path.");
        using var response = await SendAsync(ContentPath(owner, repo, path, reference), "application/vnd.github+json", cancellationToken);
        using var json = JsonDocument.Parse(await PublicHttp.ReadBytesAsync(response.Content, 2 * FileLimit, cancellationToken));
        if (String(json.RootElement, "type") != "file")
            throw new McpException("This GitHub path does not identify a regular file. Use github_list_directory for directories.");
        if (String(json.RootElement, "encoding") != "base64")
            throw new McpException("This file exceeds the GitHub text preview limit. Use web_download_url with a public raw URL.");

        var bytes = Convert.FromBase64String(String(json.RootElement, "content"));
        if (bytes.Length > FileLimit || bytes.Contains((byte)0))
            throw new McpException("Preview supports UTF-8 text files up to 1 MiB. Use web_download_url with a public raw URL for other files.");
        try
        {
            var text = StrictUtf8.GetString(bytes).TrimStart('\ufeff');
            return new GitHubFile(owner, repo, path, reference, PageReader.Clip(text, maxChars), text.Length > maxChars);
        }
        catch (DecoderFallbackException)
        {
            throw new McpException("This file is not UTF-8 text.");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string path, string accept, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://api.github.com/" + path));
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrWhiteSpace(settings.GitHubToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.GitHubToken);
        var response = await http.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
            return response;

        using (response)
        {
            if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0"))
                throw new McpException("GitHub API rate limit exhausted.");
            PublicHttp.RequireSuccess(response, "GitHub API");
        }
        throw new InvalidOperationException("Unexpected GitHub response.");
    }

    private static string ContentPath(string owner, string repo, string path, string? reference)
    {
        if (!ValidName(owner) || !ValidName(repo) || path.Length > 1024 || reference?.Length > 256)
            throw new McpException("Invalid GitHub owner, repository, path or reference.");
        var segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment is "." or ".." || segment.Contains('\\')))
            throw new McpException("Use a repository-relative path without dot segments.");
        var suffix = string.Join('/', segments.Select(Uri.EscapeDataString));
        var query = string.IsNullOrWhiteSpace(reference) ? "" : "?ref=" + Uri.EscapeDataString(reference);
        return $"repos/{owner}/{repo}/contents/{suffix}{query}";
    }

    private static bool ValidName(string name) =>
        name.Length is > 0 and <= 100 && name is not ("." or "..") &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
