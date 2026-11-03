using Microsoft.Extensions.Logging;
using RomManagerShared.Configuration;
using RomManagerShared.Utils;

namespace RomManagerShared.Logging;

/// <summary>
/// Where log entries end up: the log file (serialised: parsers log in parallel), the last 500 entries for the
/// log panel, <see cref="LogAdded"/>, and the "not recognised" reason of the file being parsed (<see cref="ParseDiagnostics"/>).
/// </summary>
public static class LogSink
{
    private static readonly List<string> Recent = [];
    private static readonly object FileLock = new();

    /// <summary>Fired on the logging thread for every entry.</summary>
    public static event Action<string>? LogAdded;

    /// <summary>Tests point the log somewhere private.</summary>
    internal static string? FilePathOverride { get; set; }

    /// <summary>config.json's ErrorLogs, or a per-user fallback when the config has none.</summary>
    public static string FilePath
    {
        get
        {
            if (FilePathOverride is { } path) return path;
            try
            {
                var configured = RomManagerConfiguration.GetErrorLogPath();
                if (!string.IsNullOrWhiteSpace(configured)) return configured;
            }
            catch { /* fall through */ }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "GeneralRomManager", "Logs", "errors.log");
        }
    }

    public static IReadOnlyList<string> GetRecent()
    {
        lock (Recent) return [.. Recent];
    }

    public static void Write(LogLevel level, string category, string message, Exception? exception = null)
    {
        ParseDiagnostics.Add(message);
        var tag = level switch
        {
            LogLevel.Warning => "WARN ",
            LogLevel.Error or LogLevel.Critical => "ERROR ",
            _ => "",
        };
        var entry = $"[{DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)}] {tag}[{category}] {message}" + (exception is null ? "" : Environment.NewLine + exception);
        lock (Recent)
        {
            Recent.Add(entry);
            if (Recent.Count > 500) Recent.RemoveAt(0);
        }
        LogAdded?.Invoke(entry);
        try
        {
            var path = FilePath;
            lock (FileLock)
            {
                var writer = WriterFor(path);
                writer.WriteLine(entry);
                _written += entry.Length + Environment.NewLine.Length;
                _dirty = true;
                // Warnings and errors reach the disk at once (the app may be about to crash); the rest within a second.
                if (level >= LogLevel.Warning) FlushLocked();
                if (_written > MaxFileBytes) Rotate(path);
            }
        }
        catch { /* logging must never crash the app */ }
    }

    /// <summary>A log file larger than this is renamed to <c>&lt;name&gt;.1.log</c> and a new one started.</summary>
    public static long MaxFileBytes { get; set; } = 10L * 1024 * 1024;

    /// <summary>How many rotated files are kept (<c>.1</c> is the newest).</summary>
    public const int KeptFiles = 3;

    private static StreamWriter? _writer;
    private static string? _writerPath;
    private static long _written;
    private static bool _dirty;
    private static Timer? _flushTimer;

    /// <summary>Writes buffered entries to the log file (also done every second and when the app exits).</summary>
    public static void Flush()
    {
        lock (FileLock)
        {
            try { FlushLocked(); }
            catch { /* logging must never crash the app */ }
        }
    }

    private static void FlushLocked()
    {
        if (!_dirty || _writer is null) return;
        _writer.Flush();
        _dirty = false;
    }

    // One buffered writer, re-opened when the path changes. Shared for reading and deleting: the log panel and
    // other instances can open the file.
    private static StreamWriter WriterFor(string path)
    {
        if (_writer is not null && string.Equals(_writerPath, path, StringComparison.Ordinal))
            return _writer;
        CloseLocked();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false), 16 * 1024) { AutoFlush = false };
        _writerPath = path;
        _written = stream.Length;
        if (_flushTimer is null)
        {
            _flushTimer = new Timer(_ => Flush(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Close();
        }
        return _writer;
    }

    /// <summary>Flushes and closes the log file (it is opened again by the next entry).</summary>
    public static void Close()
    {
        lock (FileLock)
        {
            try { CloseLocked(); }
            catch { /* logging must never crash the app */ }
        }
    }

    private static void CloseLocked()
    {
        if (_writer is null) return;
        var writer = _writer;
        _writer = null;
        _writerPath = null;
        _dirty = false;
        writer.Dispose();
    }

    // errors.log → errors.1.log → errors.2.log …; the oldest beyond KeptFiles is deleted.
    private static void Rotate(string path)
    {
        CloseLocked();
        string Numbered(int n) => Path.Combine(Path.GetDirectoryName(path) ?? "", $"{Path.GetFileNameWithoutExtension(path)}.{n}{Path.GetExtension(path)}");
        try
        {
            if (File.Exists(Numbered(KeptFiles))) File.Delete(Numbered(KeptFiles));
            for (int n = KeptFiles - 1; n >= 1; n--)
                if (File.Exists(Numbered(n))) File.Move(Numbered(n), Numbered(n + 1));
            File.Move(path, Numbered(1));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another instance holds it: keep appending, try again later.
        }
        _written = 0;
    }
}
