using System.Text.Json;
using RomManagerShared.Configuration;

namespace RomManagerShared.Utils;

/// <summary>
/// Remembers SHA-1/CRC32 of large files by path, size and modification time, so disc images are hashed
/// once even when DATs change and their console is re-scanned. Stored as JSON in the cache folder. New entries
/// are written in batches (at most every <see cref="SaveDelay"/>), on <see cref="Flush"/>/<see cref="Dispose"/>
/// and when the process exits.
/// </summary>
public sealed class HashCache : IDisposable
{
    public sealed record Entry(long Size, long MTimeTicks, string Sha1, string Crc);

    /// <summary>How long after a new hash the file is written (more hashes in that time share the write).</summary>
    public static TimeSpan SaveDelay { get; set; } = TimeSpan.FromSeconds(2);

    private readonly string _path;
    private readonly object _lock = new();
    private readonly Timer _saveTimer;
    private Dictionary<string, Entry>? _entries;
    private bool _dirty, _disposed;

    private static HashCache? _default;

    public HashCache(string path)
    {
        _path = path;
        _saveTimer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    /// <summary><c>&lt;Cache&gt;/hashes.json</c>; null when no cache folder is configured.</summary>
    public static HashCache? Default
    {
        get
        {
            if (_default is not null) return _default;
            var cache = RomManagerConfiguration.GetCachePath();
            return string.IsNullOrEmpty(cache) ? null : _default = new HashCache(Path.Combine(cache, "hashes.json"));
        }
    }

    /// <summary>Writes the default cache's pending entries (call on app exit; also done on process exit).</summary>
    public static void FlushDefault() => _default?.Flush();

    public async Task<(string Sha1, string Crc, long Size)> GetOrComputeAsync(string file,
        Func<string, Task<(string Sha1, string Crc, long Size)>> compute)
    {
        var info = new FileInfo(file);
        var key = Path.GetFullPath(file);
        lock (_lock)
        {
            if (Load().TryGetValue(key, out var hit) && hit.Size == info.Length && hit.MTimeTicks == info.LastWriteTimeUtc.Ticks)
                return (hit.Sha1, hit.Crc, hit.Size);
        }
        var result = await compute(file);
        lock (_lock)
        {
            Load()[key] = new Entry(info.Length, info.LastWriteTimeUtc.Ticks, result.Sha1, result.Crc);
            if (!_dirty && !_disposed) _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
            _dirty = true;
        }
        return result;
    }

    /// <summary>Writes pending entries now.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (!_dirty || _entries is null) return;
            Save();
            _dirty = false;
        }
    }

    public void Dispose()
    {
        Flush();
        lock (_lock) _disposed = true;
        _saveTimer.Dispose();
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
    }

    private void OnProcessExit(object? sender, EventArgs e) => Flush();

    private Dictionary<string, Entry> Load()
    {
        if (_entries is not null) return _entries;
        Dictionary<string, Entry> loaded;
        try
        {
            loaded = File.Exists(_path)
                ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_path)) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Warn($"[HashCache] {_path}: {ex.Message}");
            loaded = [];
        }
        // Keyed the way the OS compares paths: on Linux, a.iso and A.iso are two files.
        _entries = new Dictionary<string, Entry>(FileUtils.PathComparer);
        foreach (var (key, value) in loaded) _entries.TryAdd(key, value);
        return _entries;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_entries));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Warn($"[HashCache] save failed: {ex.Message}"); }
    }
}
