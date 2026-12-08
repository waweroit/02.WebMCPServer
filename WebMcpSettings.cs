namespace WebMCPSServer;

internal sealed class WebMcpSettings
{
    public string Transport { get; set; } = "http";
    public string HttpUrl { get; set; } = "http://127.0.0.1:5057";
    public string? AccessToken { get; set; }
    public string DownloadDirectory { get; set; } = "downloads";
    public int MaxDownloadMiB { get; set; } = 32;
    public int MaxStoredMiB { get; set; } = 256;
    public bool BrowserEnabled { get; set; }
    public string? BrowserExecutablePath { get; set; }
    public string? GoogleAiModeProfileDirectory { get; set; }
    public string? SerperApiKey { get; set; }
    public string? BraveApiKey { get; set; }
    public string? GitHubToken { get; set; }
}
