using System.Text.Json;
using ModelContextProtocol;

namespace WebMCPSServer;

internal sealed record DownloadResult(Guid Id, string Name, long Bytes, string? ContentType, string FinalUrl, string HttpPath);
internal sealed record DownloadChunk(Guid Id, long Offset, long TotalBytes, long NextOffset, bool EndOfFile, string Base64);

internal sealed class DownloadStore(WebMcpSettings settings, PublicHttp http) : IDisposable
{
    private readonly string _root = Path.GetFullPath(settings.DownloadDirectory);
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly long _limit = (long)Math.Clamp(settings.MaxDownloadMiB, 1, 128) * 1024 * 1024;
    private readonly long _quota = (long)Math.Clamp(settings.MaxStoredMiB, 1, 4096) * 1024 * 1024;

    internal async Task<DownloadResult> DownloadAsync(string url, CancellationToken cancellationToken)
    {
        var uri = PublicHttp.ParseUrl(url);
        await _writer.WaitAsync(cancellationToken);
        var id = Guid.NewGuid();
        var staging = Path.Combine(_root, id.ToString("N") + ".part");
        try
        {
            Directory.CreateDirectory(_root);
            var usedBytes = Directory.EnumerateDirectories(_root)
                .Select(path => new FileInfo(Path.Combine(path, "data")))
                .Where(file => file.Exists)
                .Sum(file => file.Length);
            var available = Math.Min(_limit, _quota - usedBytes);
            if (available <= 0)
                throw new McpException("Download storage is full.");

            var (finalUrl, response) = await http.GetAsync(uri, cancellationToken);
            using (response)
            {
                PublicHttp.RequireSuccess(response, "Download");
                var name = FileName(response, finalUrl);
                Directory.CreateDirectory(staging);
                long bytes;
                await using (var file = new FileStream(Path.Combine(staging, "data"), FileMode.CreateNew,
                                 FileAccess.Write, FileShare.None, 32 * 1024, FileOptions.Asynchronous))
                {
                    bytes = await PublicHttp.CopyLimitedAsync(response.Content, file, available, cancellationToken);
                }

                var result = new DownloadResult(id, name, bytes, response.Content.Headers.ContentType?.MediaType,
                    finalUrl.AbsoluteUri, $"/downloads/{id:N}");
                await File.WriteAllTextAsync(Path.Combine(staging, "metadata.json"), JsonSerializer.Serialize(result), cancellationToken);
                Directory.Move(staging, EntryPath(id));
                return result;
            }
        }
        catch (IOException)
        {
            throw new McpException("Download could not be saved. Check the storage volume and available space.");
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                _writer.Release();
            }
        }
    }

    internal async Task<DownloadChunk> ReadAsync(Guid id, long offset, int maxBytes, CancellationToken cancellationToken)
    {
        if (offset < 0)
            throw new McpException("Offset must be zero or a positive byte position.");
        try
        {
            await using var file = new FileStream(Path.Combine(EntryPath(id), "data"), FileMode.Open,
                FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
            if (offset > file.Length)
                throw new McpException("Offset is beyond the end of the download.");

            file.Position = offset;
            var buffer = new byte[maxBytes];
            var count = await file.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken);
            var nextOffset = offset + count;
            return new DownloadChunk(id, offset, file.Length, nextOffset, nextOffset == file.Length,
                Convert.ToBase64String(buffer, 0, count));
        }
        catch (IOException)
        {
            throw new McpException("Download not found or unavailable.");
        }
    }

    internal IResult OpenHttp(Guid id)
    {
        var path = EntryPath(id);
        try
        {
            var meta = JsonSerializer.Deserialize<DownloadResult>(File.ReadAllText(Path.Combine(path, "metadata.json")));
            var dataPath = Path.Combine(path, "data");
            if (meta is not null && File.Exists(dataPath))
                return Results.File(dataPath, "application/octet-stream", meta.Name, enableRangeProcessing: true);
        }
        catch (IOException) { }
        catch (JsonException) { }
        return Results.NotFound();
    }

    private string EntryPath(Guid id) => Path.Combine(_root, id.ToString("N"));

    private static string FileName(HttpResponseMessage response, Uri finalUrl)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        var value = disposition?.FileNameStar ?? disposition?.FileName ?? Uri.UnescapeDataString(finalUrl.Segments.Last());
        var name = new string(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ' ' ? c : '_')
            .Take(120).ToArray()).Trim(' ', '.');
        return name.Length == 0 ? "download" : name;
    }

    public void Dispose() => _writer.Dispose();
}
