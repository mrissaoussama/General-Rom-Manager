using System.IO.Compression;

namespace RomManagerShared.Utils;
/// <summary>One file a console module needs (title database, version list) and where it comes from.</summary>
public class DownloadMethodInfo
{
    public string DownloadName { get; set; } = "";
    public string[] Url { get; set; } = [];
    public string[] FilePaths { get; set; } = [];
}

/// <summary>Generic HTTP downloads. Console modules say what they need through <c>IDownloadableResources</c>.</summary>
public class FileDownloader
{
    /// <summary>How long to wait for the response headers.</summary>
    public static TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(100);

    /// <summary>How long a download may go without receiving any data before it is abandoned.</summary>
    public static TimeSpan ReadIdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

    // One client for the whole app (sockets are pooled). The timeouts are applied per request instead.
    private static readonly HttpClient _sharedClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Downloads <paramref name="fileUrl"/> unless <paramref name="localFileName"/> exists (or <paramref name="overwrite"/>).
    /// True when the file is there afterwards (already, or downloaded).
    /// </summary>
    public static Task<bool> DownloadIfMissing(string fileUrl, string localFileName, bool overwrite = false, CancellationToken ct = default) =>
        File.Exists(localFileName) && !overwrite ? Task.FromResult(true) : StartFileDownload(fileUrl, localFileName, null, ct);

    /// <summary>
    /// Downloads <paramref name="fileUrl"/> to <paramref name="localFileName"/> (and unpacks a .zip into
    /// <paramref name="extractPath"/>). The data goes to <c>&lt;file&gt;.part</c> first and replaces the file only once
    /// complete, so a failed download never leaves a truncated file. Failures are logged and return false;
    /// cancellation throws.
    /// </summary>
    public static async Task<bool> StartFileDownload(string fileUrl, string localFileName, string? extractPath = null, CancellationToken ct = default)
    {
        try
        {
            await DownloadAsync(fileUrl, localFileName, ct);
            if (extractPath is not null && localFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(extractPath);
                ZipFile.ExtractToDirectory(localFileName, extractPath, overwriteFiles: true);
            }
            AppLog.Info($"Downloaded: {localFileName}");
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                       or InvalidDataException or OperationCanceledException or TimeoutException
                                       or NotSupportedException or InvalidOperationException or UriFormatException)
        {
            AppLog.Warn($"Error downloading {fileUrl}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Downloads <paramref name="fileUrl"/> to <paramref name="localFileName"/> through a <c>.part</c> file, with the
    /// request and read-idle timeouts. Throws on failure (<see cref="TimeoutException"/> for a timeout).
    /// </summary>
    public static async Task DownloadAsync(string fileUrl, string localFileName, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(localFileName));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var part = localFileName + ".part";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            HttpResponseMessage response;
            try
            {
                response = await _sharedClient.GetAsync(fileUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"No response from {fileUrl} within {RequestTimeout.TotalSeconds:0} s");
            }
            using (response)
            {
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    while (true)
                    {
                        timeout.CancelAfter(ReadIdleTimeout); // restarted for every read
                        int read;
                        try { read = await stream.ReadAsync(buffer, timeout.Token); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new TimeoutException($"No data from {fileUrl} for {ReadIdleTimeout.TotalSeconds:0} s");
                        }
                        if (read == 0) break;
                        await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                }
                if (response.Content.Headers.ContentLength is { } expected && new FileInfo(part).Length != expected)
                    throw new IOException($"Download of {fileUrl} is incomplete");
            }
            File.Move(part, localFileName, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(part)) File.Delete(part); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The page at <paramref name="url"/> as text; empty (and logged) when it cannot be fetched.</summary>
    public static async Task<string> DownloadHtmlContent(string url, CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            return await _sharedClient.GetStringAsync(url, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or UriFormatException)
        {
            AppLog.Warn($"Error downloading HTML content: {ex.Message}");
        }
        return string.Empty;
    }
}
