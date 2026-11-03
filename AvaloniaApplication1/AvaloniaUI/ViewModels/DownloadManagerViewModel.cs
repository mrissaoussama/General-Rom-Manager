using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net.Http;
using AvaloniaUI.Utils;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;


namespace AvaloniaUI.ViewModels;

// ---------------------------------------------------------------------------
// Single download entry observable from the UI. Only the UI thread changes it.
// ---------------------------------------------------------------------------
public partial class DownloadEntryViewModel : ObservableObject
{
    [ObservableProperty] private string _fileName = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressText))]
    private double _progressPercent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressText))]
    private long _bytesReceived;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressText))]
    private long _totalBytes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeedText))]
    private double _speedKbps;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPause), nameof(CanResume), nameof(CanRetry), nameof(CanCancel), nameof(StatusText), nameof(IsActive))]
    private DownloadStatus _status = DownloadStatus.Queued;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _errorMessage = string.Empty;

    public bool HasError => ErrorMessage.Length > 0;

    // ── Pause support ─────────────────────────────────────────────────────
    private volatile bool _pauseRequested;
    public bool IsPauseRequested => _pauseRequested;

    // ── Retry support ─────────────────────────────────────────────────────
    /// <summary>Set by DownloadManagerViewModel so the entry can restart itself.</summary>
    public Func<Task>? RetryCallback { get; set; }
    public string? SourceUrl { get; set; }
    public string? DestinationPath { get; set; }

    public CancellationTokenSource Cts { get; private set; } = new();

    /// <summary>Human-readable progress, e.g. "12.3 MB / 45.0 MB".</summary>
    public string ProgressText =>
        TotalBytes > 0
            ? $"{FileUtils.FormatFileSize(BytesReceived)} / {FileUtils.FormatFileSize(TotalBytes)}"
            : FileUtils.FormatFileSize(BytesReceived);

    /// <summary>Human-readable speed, e.g. "1.5 MB/s".</summary>
    public string SpeedText =>
        SpeedKbps >= 1024
            ? string.Format(Strings.DownloadManager_MBS, SpeedKbps / 1024.0)
            : string.Format(Strings.DownloadManager_KBS, SpeedKbps);

    /// <summary>The status as shown in the Downloads panel.</summary>
    public string StatusText => Status switch
    {
        DownloadStatus.Queued => Strings.Download_Queued,
        DownloadStatus.Downloading => Strings.Download_Downloading,
        DownloadStatus.Paused => Strings.Download_Paused,
        DownloadStatus.Completed => Strings.Download_Completed,
        DownloadStatus.Failed => Strings.Download_Failed,
        DownloadStatus.Cancelled => Strings.Download_Cancelled,
        _ => Status.ToString(),
    };

    /// <summary>Queued, downloading or paused (not finished).</summary>
    public bool IsActive => Status is DownloadStatus.Queued or DownloadStatus.Downloading or DownloadStatus.Paused;
    /// <summary>Whether the Pause button should be visible.</summary>
    public bool CanPause => Status is DownloadStatus.Downloading or DownloadStatus.Queued;
    /// <summary>Whether the Resume button should be visible.</summary>
    public bool CanResume => Status == DownloadStatus.Paused;
    /// <summary>Whether the Retry button should be visible.</summary>
    public bool CanRetry => Status is DownloadStatus.Failed or DownloadStatus.Cancelled;
    /// <summary>Whether the Cancel button should be visible.</summary>
    public bool CanCancel => IsActive;

    [RelayCommand]
    public void Cancel()
    {
        try { Cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    [RelayCommand]
    public void Pause()
    {
        if (Status is not (DownloadStatus.Downloading or DownloadStatus.Queued)) return;
        _pauseRequested = true;
        Status = DownloadStatus.Paused;
    }

    [RelayCommand]
    public void Resume()
    {
        if (Status != DownloadStatus.Paused) return;
        _pauseRequested = false;
        Status = DownloadStatus.Downloading;
    }

    [RelayCommand]
    public async Task Retry()
    {
        if (RetryCallback is null || Status is not (DownloadStatus.Failed or DownloadStatus.Cancelled)) return;
        // Reset state
        Cts = new CancellationTokenSource();
        _pauseRequested = false;
        BytesReceived  = 0;
        ProgressPercent = 0;
        SpeedKbps = 0;
        ErrorMessage = string.Empty;
        Status = DownloadStatus.Queued;
        await RetryCallback();
    }
}

public enum DownloadStatus
{
    Queued,
    Downloading,
    Paused,
    Completed,
    Failed,
    Cancelled,
}

// ---------------------------------------------------------------------------
// Aggregate view-model used as the DataContext of the download panel
// ---------------------------------------------------------------------------
public partial class DownloadManagerViewModel : ObservableObject
{
    /// <summary>No data for this long while downloading: the download fails instead of hanging.</summary>
    public static TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public ObservableCollection<DownloadEntryViewModel> Downloads { get; } = new();

    [ObservableProperty] private bool _isPanelExpanded = Settings.Instance.IsDownloadPanelExpanded;

    partial void OnIsPanelExpandedChanged(bool value)
    {
        Settings.Instance.IsDownloadPanelExpanded = value;
        Settings.Instance.Save();
    }

    /// <summary>Total count of entries that are still in progress.</summary>
    public int ActiveCount =>
        Downloads.Count(d => d.Status is DownloadStatus.Downloading or DownloadStatus.Queued);

    /// <summary>
    /// Adds a new entry and returns it so the caller can update progress.
    /// </summary>
    public DownloadEntryViewModel Enqueue(string fileName, long totalBytes = 0)
    {
        var entry = new DownloadEntryViewModel
        {
            FileName = fileName,
            TotalBytes = totalBytes,
            Status = DownloadStatus.Queued,
        };
        Downloads.Add(entry);
        OnPropertyChanged(nameof(ActiveCount));
        return entry;
    }

    [RelayCommand]
    private void ClearCompleted()
    {
        var done = Downloads
            .Where(d => d.Status is DownloadStatus.Completed
                                 or DownloadStatus.Failed
                                 or DownloadStatus.Cancelled)
            .ToList();

        foreach (var d in done) Downloads.Remove(d);
        OnPropertyChanged(nameof(ActiveCount));
    }

    [RelayCommand]
    private void PauseAll()
    {
        foreach (var d in Downloads
            .Where(d => d.Status is DownloadStatus.Downloading or DownloadStatus.Queued))
            d.PauseCommand.Execute(null);
    }

    [RelayCommand]
    private void ResumeAll()
    {
        foreach (var d in Downloads.Where(d => d.Status == DownloadStatus.Paused))
            d.ResumeCommand.Execute(null);
    }

    /// <summary>Cancels every download that has not finished.</summary>
    public void CancelAll()
    {
        foreach (var d in Downloads.Where(d => d.IsActive).ToList()) d.Cancel();
    }

    [RelayCommand]
    private void TogglePanel() => IsPanelExpanded = !IsPanelExpanded;

    // ── HTTP download ─────────────────────────────────────────────────────

    private static readonly HttpClient _http;
    static DownloadManagerViewModel()
    {
        var handler = new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All };
        // Per-request timeouts (headers, then idle reads) below: a large file may legitimately take long overall.
        _http = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("RomManager/1.0");
        _http.DefaultRequestHeaders.Accept.ParseAdd("*/*");
    }

    /// <summary>
    /// Returns true if a download for the given destination is already queued or in progress.
    /// </summary>
    public bool IsAlreadyQueued(string destinationPath)
        => Downloads.Any(d => string.Equals(d.DestinationPath, destinationPath, StringComparison.OrdinalIgnoreCase) && d.IsActive);

    /// <summary>
    /// Enqueues and immediately starts downloading <paramref name="url"/> to
    /// <paramref name="destinationPath"/>.  Progress is reflected on the
    /// returned <see cref="DownloadEntryViewModel"/>.
    /// </summary>
    public Task<DownloadEntryViewModel> DownloadAsync(
        string url,
        string destinationPath,
        string? displayName = null)
    {
        // Prevent duplicate downloads to the same destination
        if (IsAlreadyQueued(destinationPath))
            return Task.FromResult(Downloads.First(d => string.Equals(d.DestinationPath, destinationPath, StringComparison.OrdinalIgnoreCase)));

        string fileName;
        try { fileName = displayName ?? Path.GetFileName(new Uri(url).LocalPath); }
        catch { fileName = displayName ?? Path.GetFileName(destinationPath); }

        var entry = Enqueue(fileName);
        entry.SourceUrl = url;
        entry.DestinationPath = destinationPath;
        // Allow the entry to restart itself
        entry.RetryCallback = () => RequeueDownloadAsync(entry);

        _ = Task.Run(() => RunDownloadAsync(entry, url, destinationPath));
        return Task.FromResult(entry);
    }

    private Task RequeueDownloadAsync(DownloadEntryViewModel entry)
    {
        if (entry.SourceUrl is null || entry.DestinationPath is null) return Task.CompletedTask;
        OnPropertyChanged(nameof(ActiveCount));
        _ = Task.Run(() => RunDownloadAsync(entry, entry.SourceUrl, entry.DestinationPath));
        return Task.CompletedTask;
    }

    // Entries are bound to the UI: every change goes through the UI thread.
    private static Task OnUi(Action change)
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(change).GetTask();
        change();
        return Task.CompletedTask;
    }

    /// <summary>Downloads to "&lt;destination&gt;.part" and moves it into place when complete.</summary>
    internal async Task RunDownloadAsync(DownloadEntryViewModel entry, string url, string destPath)
    {
        var ct = entry.Cts.Token;
        var part = destPath + ".part";
        var timedOut = false;
        try
        {
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(destPath))
                throw new ArgumentException("URL or destination path is empty.");

            await OnUi(() => entry.Status = DownloadStatus.Downloading);

            // Each step gets its own deadline; the user's Cancel still cancels everything.
            using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
            step.CancelAfter(IdleTimeout);
            HttpResponseMessage response;
            try { response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, step.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { timedOut = true; throw; }
            using var responseOwner = response;
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? 0L;
            await OnUi(() => entry.TotalBytes = totalBytes);

            var dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            long received = 0L;
            await using (var stream = await response.Content.ReadAsStreamAsync(ct))
            await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer    = new byte[81_920]; // 80 KB chunks
                var sw        = Stopwatch.StartNew();
                long lastBytes = 0L;
                var lastTick   = sw.Elapsed;

                while (true)
                {
                    step.CancelAfter(IdleTimeout);
                    int read;
                    try { read = await stream.ReadAsync(buffer, step.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { timedOut = true; throw; }
                    if (read <= 0) break;
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    received += read;

                    // Paused: wait until resumed or cancelled (no idle timeout while paused).
                    while (entry.IsPauseRequested && !ct.IsCancellationRequested)
                    {
                        step.CancelAfter(Timeout.InfiniteTimeSpan);
                        await Task.Delay(200, ct);
                    }
                    ct.ThrowIfCancellationRequested();

                    // Throttle UI updates to ~10 Hz
                    var now = sw.Elapsed;
                    if ((now - lastTick).TotalMilliseconds >= 100)
                    {
                        var deltaSec  = (now - lastTick).TotalSeconds;
                        var deltaBytes = received - lastBytes;
                        var kbps       = deltaSec > 0 ? deltaBytes / deltaSec / 1024.0 : 0;
                        lastTick  = now;
                        lastBytes = received;

                        var snap = (received, totalBytes, kbps);
                        _ = OnUi(() =>
                        {
                            entry.BytesReceived   = snap.received;
                            entry.ProgressPercent = snap.totalBytes > 0 ? snap.received * 100.0 / snap.totalBytes : 0;
                            entry.SpeedKbps = snap.kbps;
                        });
                    }
                }
            }
            if (totalBytes > 0 && received < totalBytes)
                throw new IOException(string.Format(Strings.Download_Incomplete, received, totalBytes));

            File.Move(part, destPath, overwrite: true);
            await OnUi(() =>
            {
                entry.BytesReceived    = received;
                entry.ProgressPercent  = 100;
                entry.Status           = DownloadStatus.Completed;
                OnPropertyChanged(nameof(ActiveCount));
            });
        }
        catch (OperationCanceledException) when (!timedOut)
        {
            DeletePart(part);
            await OnUi(() =>
            {
                entry.Status = DownloadStatus.Cancelled;
                OnPropertyChanged(nameof(ActiveCount));
            });
        }
        catch (Exception ex)
        {
            DeletePart(part);
            var message = timedOut ? string.Format(Strings.Download_TimedOut, IdleTimeout.TotalSeconds) : ex.Message;
            AppLog.Warn($"[Download] {entry.FileName} failed: {message}");
            await OnUi(() =>
            {
                entry.ErrorMessage = message;
                entry.Status       = DownloadStatus.Failed;
                OnPropertyChanged(nameof(ActiveCount));
            });
        }
    }

    private static void DeletePart(string part)
    {
        try { if (File.Exists(part)) File.Delete(part); }
        catch (Exception ex) { AppLog.Warn($"[Download] Cannot remove {part}: {ex.Message}"); }
    }
}
