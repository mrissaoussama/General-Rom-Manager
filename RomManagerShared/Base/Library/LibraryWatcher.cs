using RomManagerShared.Utils;

namespace RomManagerShared.Base.Library;

/// <summary>
/// Watches a ROM folder and raises <see cref="Changed"/> once activity settles. Network shares can drop
/// events, so folders on network drives are also polled: a cheap listing (count, total size, newest
/// write time) is compared every <c>pollInterval</c>. The incremental scan stays the source of truth.
/// When the watcher fails (buffer overflow, the drive or share went away), it is re-created, retrying with a
/// growing delay while the folder is missing.
/// </summary>
public sealed class LibraryWatcher : IDisposable
{
    private readonly object _lock = new();
    private FileSystemWatcher? _watcher;
    private readonly HashSet<string> _extensions;
    private readonly Func<string, IReadOnlyCollection<string>, IEnumerable<string>?>? _subfoldersToList;
    private readonly Timer _debounce;
    private readonly Timer _restart;
    private readonly TimeSpan _delay;
    private (int Count, long Size, long Newest)? _lastSnapshot;
    private Timer? _poll;
    private TimeSpan _retryDelay = MinRetryDelay;
    private DateTime _createdUtc;
    private int _quickFailures;
    private bool _disposed;

    // A watcher that fails this soon after it started failed for a reason that is still there (Windows out of
    // resources for change notifications: too many folders watched on a share); after MaxQuickFailures of those
    // in a row the folder is only polled.
    private static readonly TimeSpan HealthyAfter = TimeSpan.FromSeconds(30);
    private const int MaxQuickFailures = 3;

    private static readonly TimeSpan MinRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(2);

    public string Root { get; }
    public event Action? Changed;

    public bool IsPolling
    {
        get { lock (_lock) return _poll is not null; }
    }

    /// <summary>True when the watcher kept failing and the folder is only polled.</summary>
    public bool GaveUpWatching { get; private set; }

    /// <summary>True while a file system watcher is active (false while waiting for a missing folder to come back).</summary>
    public bool IsWatching
    {
        get { lock (_lock) return _watcher is not null; }
    }

    /// <param name="pollInterval">Poll interval; default 2 minutes on network drives, off elsewhere.
    /// Pass <see cref="TimeSpan.Zero"/> to disable or a value to force polling.</param>
    /// <param name="subfoldersToList">The parsers' folder pruning (<see cref="IRomParserExecutor.SubfoldersToList"/>):
    /// a poll lists what a scan would, not every data file of every game.</param>
    public LibraryWatcher(string root, IEnumerable<string> extensions, TimeSpan? delay = null, TimeSpan? pollInterval = null,
        Func<string, IReadOnlyCollection<string>, IEnumerable<string>?>? subfoldersToList = null)
    {
        Root = root;
        _subfoldersToList = subfoldersToList;
        _delay = delay ?? TimeSpan.FromSeconds(3);
        _extensions = new HashSet<string>(extensions.Select(e => e.TrimStart('.')), StringComparer.OrdinalIgnoreCase);
        _debounce = new Timer(_ => Raise(), null, Timeout.Infinite, Timeout.Infinite);
        _restart = new Timer(_ => Restart(), null, Timeout.Infinite, Timeout.Infinite);
        _watcher = CreateWatcher(); // throws for a missing folder, as before

        var interval = pollInterval ?? (IsNetworkPath(root) ? TimeSpan.FromMinutes(2) : TimeSpan.Zero);
        if (interval > TimeSpan.Zero)
        {
            // The first tick takes the baseline listing off the caller's thread (a share can be slow).
            _poll = new Timer(_ => Poll(), null, TimeSpan.Zero, interval);
        }
    }

    private FileSystemWatcher CreateWatcher()
    {
        var watcher = new FileSystemWatcher(Root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        _createdUtc = DateTime.UtcNow;
        watcher.Created += OnEvent;
        watcher.Deleted += OnEvent;
        watcher.Changed += OnEvent;
        watcher.Renamed += (s, e) => { OnEvent(s, e); Touch(e.OldFullPath); };
        watcher.Error += OnError;
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    // Buffer overflow or the folder went away: rescan to be safe, and start a new watcher.
    private void OnError(object sender, ErrorEventArgs e) => HandleError(sender, e.GetException());

    /// <summary>Tests: what happens when the watcher reports an error.</summary>
    internal void SimulateError(Exception ex)
    {
        object? current;
        lock (_lock) current = _watcher;
        if (current is not null) HandleError(current, ex);
    }

    private void HandleError(object sender, Exception ex)
    {
        lock (_lock)
        {
            if (_disposed || _watcher is null || !ReferenceEquals(sender, _watcher)) return;
            _watcher.Dispose();
            _watcher = null;
            var quick = DateTime.UtcNow - _createdUtc < HealthyAfter;
            _quickFailures = quick ? _quickFailures + 1 : 0;
            if (_quickFailures >= MaxQuickFailures)
            {
                // Watching again would fail again at once: poll instead (a network folder already is).
                GaveUpWatching = true;
                AppLog.Warn($"[Watcher] {Root}: {ex.Message}; failed {_quickFailures} times in a row, polling every {FallbackPoll.TotalMinutes:0} minutes instead.");
                _poll ??= new Timer(_ => Poll(), null, FallbackPoll, FallbackPoll);
            }
            else
            {
                AppLog.Warn($"[Watcher] {Root}: {ex.Message}; watching again.");
                // Right away after a one-off error (buffer overflow); later and later when it keeps happening.
                if (_quickFailures <= 1) _retryDelay = MinRetryDelay;
                TryChange(_restart, _quickFailures <= 1 ? TimeSpan.Zero : _retryDelay);
                if (_quickFailures > 1) _retryDelay = TimeSpan.FromTicks(Math.Min(_retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
            }
        }
        Kick();
    }

    private static readonly TimeSpan FallbackPoll = TimeSpan.FromMinutes(5);

    private void Restart()
    {
        lock (_lock)
        {
            if (_disposed || _watcher is not null) return;
            try
            {
                _watcher = CreateWatcher();
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // The folder is still missing (drive unplugged, share down): try again later, less and less often.
                TryChange(_restart, _retryDelay);
                _retryDelay = TimeSpan.FromTicks(Math.Min(_retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
                return;
            }
        }
        Kick(); // the folder is back: whatever changed meanwhile gets scanned
    }

    public static bool IsNetworkPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            var root = Path.GetPathRoot(full);
            return !string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch { return false; }
    }

    private (int Count, long Size, long Newest)? Snapshot()
    {
        try
        {
            int count = 0;
            long size = 0, newest = 0;
            // The ROM extensions only, folders listed in parallel and pruned like a scan: a share is slow to walk.
            var extensions = _extensions;
            foreach (var file in Utils.FileUtils.GetFileInfosWithExtensions(Root, extensions, ScanOptions.DefaultParallelism, _subfoldersToList))
            {
                if (!IsRelevantFile(file.FullName)) continue;
                count++;
                size += file.Length;
                newest = Math.Max(newest, file.LastWriteTimeUtc.Ticks);
            }
            return (count, size, newest);
        }
        catch { return null; } // share offline: try again next time
    }

    private int _polling;

    private void Poll()
    {
        // A listing slower than the interval must not overlap the next one.
        if (Interlocked.Exchange(ref _polling, 1) == 1) return;
        try { PollOnce(); }
        finally { Volatile.Write(ref _polling, 0); }
    }

    private void PollOnce()
    {
        if (Volatile.Read(ref _disposed)) return;
        var now = Snapshot();
        if (now is null || now == _lastSnapshot) return;
        var changed = _lastSnapshot is not null;
        _lastSnapshot = now;
        if (changed) Kick();
    }

    private void OnEvent(object sender, FileSystemEventArgs e) => Touch(e.FullPath);

    private void Touch(string path)
    {
        // Folder events (e.g. a whole game folder moved) have no extension; treat them as relevant.
        if (Path.GetExtension(path).Length == 0 || IsRelevantFile(path))
            Kick();
    }

    // A file of a watched extension, or a part of a split game of one (Game.iso.1, Game.xc1).
    private bool IsRelevantFile(string path) =>
        _extensions.Contains(Path.GetExtension(path).TrimStart('.'))
        || (SplitFile.LogicalExtension(path) is { } logical && _extensions.Contains(logical));

    private void Kick() => TryChange(_debounce, _delay);

    private void Raise()
    {
        if (!Volatile.Read(ref _disposed)) Changed?.Invoke();
    }

    // A timer callback can race with Dispose: changing a disposed timer is a no-op.
    private static void TryChange(Timer timer, TimeSpan due)
    {
        try { timer.Change(due, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            Volatile.Write(ref _disposed, true);
            _watcher?.Dispose();
            _watcher = null;
        }
        _poll?.Dispose();
        _restart.Dispose();
        _debounce.Dispose();
    }
}
