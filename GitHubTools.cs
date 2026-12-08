using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WebMCPSServer;

[McpServerToolType]
internal sealed class GitHubTools(GitHubApi github)
{
    [McpServerTool(Name = "github_search_repositories", ReadOnly = true, UseStructuredContent = true)]
    [Description("Search GitHub repositories with query qualifiers such as org: and language:.")]
    public Task<GitHubSearchResult> SearchRepositories(string query, int maxResults = 10, CancellationToken cancellationToken = default)
        => Search("repositories", query, maxResults, cancellationToken);

    [McpServerTool(Name = "github_search_code", ReadOnly = true, UseStructuredContent = true)]
    [Description("Search GitHub code. Use repo:OWNER/REPO or path: to narrow results. Requires a configured GitHub token.")]
    public Task<GitHubSearchResult> SearchCode(string query, int maxResults = 10, CancellationToken cancellationToken = default)
        => Search("code", query, maxResults, cancellationToken);

    [McpServerTool(Name = "github_search_issues", ReadOnly = true, UseStructuredContent = true)]
    [Description("Search GitHub issues and pull requests. Use is:issue or is:pr and repo:OWNER/REPO to narrow results.")]
    public Task<GitHubSearchResult> SearchIssues(string query, int maxResults = 10, CancellationToken cancellationToken = default)
        => Search("issues", query, maxResults, cancellationToken);

    [McpServerTool(Name = "github_list_directory", ReadOnly = true, UseStructuredContent = true)]
    [Description("List entries under a GitHub repository path. The default empty path lists the root; reference is an optional branch, tag or commit.")]
    public Task<GitHubDirectory> ListDirectory(string owner, string repo, string path = "", string? reference = null,
        int maxEntries = 100, CancellationToken cancellationToken = default)
        => ToolRun.WithDeadline(20, cancellationToken,
            token => github.ListAsync(owner, repo, path, reference, Math.Clamp(maxEntries, 1, 200), token));

    [McpServerTool(Name = "github_get_file", ReadOnly = true, UseStructuredContent = true)]
    [Description("Read a GitHub UTF-8 repository file. Reference is an optional branch, tag or commit.")]
    public Task<GitHubFile> GetFile(string owner, string repo, string path, string? reference = null,
        int maxChars = 20_000, CancellationToken cancellationToken = default)
        => ToolRun.WithDeadline(20, cancellationToken,
            token => github.FileAsync(owner, repo, path, reference, Math.Clamp(maxChars, 1, 50_000), token));

    private Task<GitHubSearchResult> Search(string kind, string query, int maxResults, CancellationToken cancellationToken)
        => ToolRun.WithDeadline(20, cancellationToken,
            token => github.SearchAsync(kind, query, Math.Clamp(maxResults, 1, 20), token));
}
