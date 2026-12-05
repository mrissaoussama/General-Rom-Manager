using System.Text.RegularExpressions;

namespace RomManagerShared.Utils;

/// <summary>
/// Games split into parts to fit FAT32's 4 GB limit. Part 0 stands for the whole game (it is the rom's
/// <see cref="Base.Rom.Path"/>); the other parts are its companions and move, rename and delete with it. Layouts:
/// <list type="bullet">
/// <item><c>Game.iso.0</c>, <c>Game.iso.1</c> … (also <c>.00</c>/<c>.01</c>): numbered after the real extension.</item>
/// <item><c>Game.xc0</c>, <c>Game.xc1</c> / <c>Game.ns0</c> …: Switch XCI / NSP parts.</item>
/// <item><c>Game.wbfs</c>, <c>Game.wbf1</c> …: Wii WBFS parts.</item>
/// <item><c>Game.part1.rar</c>, <c>Game.part2.rar</c> … and <c>Game.rar</c>, <c>Game.r00</c> …: RAR volumes.</item>
/// <item><c>Game.nsp/00</c>, <c>Game.nsp/01</c> …: a folder named like the file, holding the parts (Switch). The rom
/// is a folder-format rom whose folder is <c>Game.nsp</c>.</item>
/// </list>
/// </summary>
public static partial class SplitFile
{
    [GeneratedRegex(@"^(?<stem>.+)\.(?<ext>[A-Za-z][A-Za-z0-9]{0,7})\.(?<n>\d{1,3})$")]
    private static partial Regex NumberedRegex();

    [GeneratedRegex(@"^(?<stem>.+)\.(?<ext>xc|ns)(?<n>\d{1,2})$", RegexOptions.IgnoreCase)]
    private static partial Regex SwitchRegex();

    [GeneratedRegex(@"^(?<stem>.+)\.wbf(?<n>[1-9])$", RegexOptions.IgnoreCase)]
    private static partial Regex WbfsPartRegex();

    [GeneratedRegex(@"^(?<stem>.+)\.part(?<n>\d{1,3})\.rar$", RegexOptions.IgnoreCase)]
    private static partial Regex RarPartRegex();

    [GeneratedRegex(@"^(?<stem>.+)\.r(?<n>\d{2,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex OldRarPartRegex();

    [GeneratedRegex(@"^\d{2}$")]
    private static partial Regex FolderPartRegex();

    /// <summary>
    /// The extension the game would have in one piece (lowercase, no dot) when <paramref name="path"/> names a part:
    /// "iso" for <c>Game.iso.1</c>, "xci" for <c>Game.xc0</c>, "wbfs" for <c>Game.wbf1</c>, "nsp" for <c>Game.nsp/00</c>.
    /// Null for other files (a plain <c>Game.wbfs</c> too: its own extension already says it).
    /// </summary>
    public static string? LogicalExtension(string path)
    {
        var name = Path.GetFileName(path);
        if (NumberedRegex().Match(name) is { Success: true } numbered) return numbered.Groups["ext"].Value.ToLowerInvariant();
        if (SwitchRegex().Match(name) is { Success: true } sw) return sw.Groups["ext"].Value.ToLowerInvariant() == "xc" ? "xci" : "nsp";
        if (WbfsPartRegex().IsMatch(name)) return "wbfs";
        if (RarPartRegex().IsMatch(name) || OldRarPartRegex().IsMatch(name)) return "rar";
        if (FolderExtension(path) is { } folder) return folder;
        return null;
    }

    /// <summary>The extension parsers should see for <paramref name="path"/>: the logical one for a part, else its own.</summary>
    public static string ExtensionOf(string path) =>
        LogicalExtension(path) ?? Path.GetExtension(path).TrimStart('.').ToLowerInvariant();

    /// <summary>
    /// The part's number (0 for the first), or -1 when <paramref name="path"/> is not a part. A plain <c>.wbfs</c> or
    /// <c>.rar</c> is part 0 (its next parts are <c>.wbf1</c> / <c>.r00</c>); <c>Game.part1.rar</c> is part 0 too.
    /// </summary>
    public static int PartIndex(string path)
    {
        var name = Path.GetFileName(path);
        if (NumberedRegex().Match(name) is { Success: true } numbered) return int.Parse(numbered.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
        if (SwitchRegex().Match(name) is { Success: true } sw) return int.Parse(sw.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
        if (WbfsPartRegex().Match(name) is { Success: true } wbfs) return wbfs.Groups["n"].Value[0] - '0';
        if (RarPartRegex().Match(name) is { Success: true } rar)
            return Math.Max(0, int.Parse(rar.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture) - 1);
        if (OldRarPartRegex().Match(name) is { Success: true } oldRar)
            return int.Parse(oldRar.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture) + 1;
        if (string.Equals(Path.GetExtension(name), ".wbfs", StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(Path.GetExtension(name), ".rar", StringComparison.OrdinalIgnoreCase)) return 0;
        if (FolderExtension(path) is not null) return int.Parse(name, System.Globalization.CultureInfo.InvariantCulture);
        return -1;
    }

    /// <summary>True for the first part of a split layout (the file that stands for the game).</summary>
    public static bool IsFirstPart(string path) => PartIndex(path) == 0;

    /// <summary>
    /// The first part of the game <paramref name="path"/> is a part of, by name (no file access): <c>Game.wbfs</c> for
    /// <c>Game.wbf3</c>, <c>Game.part1.rar</c> for <c>Game.part3.rar</c>, <c>Game.rar</c> for <c>Game.r02</c>. The path itself
    /// for a first part or a file that is not a part.
    /// </summary>
    public static string FirstPart(string path)
    {
        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileName(path);
        string? first = null;
        if (NumberedRegex().Match(name) is { Success: true } numbered)
            first = name[..numbered.Groups["n"].Index] + new string('0', numbered.Groups["n"].Length);
        else if (SwitchRegex().Match(name) is { Success: true } sw)
            first = name[..sw.Groups["n"].Index] + new string('0', sw.Groups["n"].Length);
        else if (WbfsPartRegex().Match(name) is { Success: true } wbfs)
            first = wbfs.Groups["stem"].Value + name[^5..^1] + "s";
        else if (RarPartRegex().Match(name) is { Success: true } rar)
            first = name[..rar.Groups["n"].Index] + 1.ToString(new string('0', rar.Groups["n"].Length), System.Globalization.CultureInfo.InvariantCulture)
                + name[(rar.Groups["n"].Index + rar.Groups["n"].Length)..];
        else if (OldRarPartRegex().Match(name) is { Success: true } oldRar)
            first = name[..oldRar.Groups["n"].Index] + "ar";
        else if (FolderExtension(path) is not null)
            first = "00";
        return first is null ? path : Path.Combine(dir, first);
    }

    /// <summary>True when <paramref name="path"/> is a part inside a split folder (<c>Game.nsp/00</c>).</summary>
    public static bool IsFolderPart(string path) => FolderExtension(path) is not null;

    // "nsp" for ".../Game.nsp/00": a two-digit file in a folder that has an extension.
    private static string? FolderExtension(string path)
    {
        if (!FolderPartRegex().IsMatch(Path.GetFileName(path))) return null;
        var folder = Path.GetFileName(Path.GetDirectoryName(path));
        var ext = Path.GetExtension(folder ?? "").TrimStart('.');
        return ext.Length is > 0 and <= 4 && ext.All(char.IsAsciiLetterOrDigit) && !ext.All(char.IsAsciiDigit) ? ext.ToLowerInvariant() : null;
    }

    /// <summary>
    /// The extension a split file's name ends with, dot included: ".iso.0" for <c>Game.iso.0</c>, ".xc0", ".wbfs".
    /// For other names <see cref="Path.GetExtension(string)"/>. Works on bare names (no file access).
    /// </summary>
    public static string FullExtension(string name)
    {
        var fileName = Path.GetFileName(name);
        if (NumberedRegex().Match(fileName) is { Success: true } numbered)
            return fileName[numbered.Groups["stem"].Length..];
        if (RarPartRegex().Match(fileName) is { Success: true } rar)
            return fileName[rar.Groups["stem"].Length..];
        return Path.GetExtension(fileName);
    }

    /// <summary>
    /// Every part of the game whose first part is <paramref name="path"/>, in order, part 0 included: the next numbers
    /// as long as they exist (same digit count). Just <paramref name="path"/> when it is not a first part or has no others.
    /// </summary>
    public static IReadOnlyList<string> Parts(string path)
    {
        if (PartIndex(path) != 0) return [path];
        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileName(path);
        Func<int, string>? partName = null;
        if (NumberedRegex().Match(name) is { Success: true } numbered)
        {
            var n = numbered.Groups["n"];
            partName = i => name[..n.Index] + i.ToString(new string('0', n.Length), System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (SwitchRegex().Match(name) is { Success: true } sw)
        {
            var n = sw.Groups["n"];
            partName = i => name[..n.Index] + i.ToString(new string('0', n.Length), System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (string.Equals(Path.GetExtension(name), ".wbfs", StringComparison.OrdinalIgnoreCase))
        {
            var stem = Path.GetFileNameWithoutExtension(name);
            partName = i => i == 0 ? name : $"{stem}.wbf{i}";
        }
        else if (RarPartRegex().Match(name) is { Success: true } rar)
        {
            var n = rar.Groups["n"];
            partName = i => name[..n.Index] + (i + 1).ToString(new string('0', n.Length), System.Globalization.CultureInfo.InvariantCulture) + name[(n.Index + n.Length)..];
        }
        else if (string.Equals(Path.GetExtension(name), ".rar", StringComparison.OrdinalIgnoreCase))
        {
            // Old-style volumes: Game.rar, Game.r00, Game.r01 …
            var stem = Path.GetFileNameWithoutExtension(name);
            var ext = Path.GetExtension(name);
            partName = i => $"{stem}{ext[..2]}{(i - 1).ToString("00", System.Globalization.CultureInfo.InvariantCulture)}";
        }
        else if (IsFolderPart(path))
            partName = i => i.ToString("00", System.Globalization.CultureInfo.InvariantCulture);
        if (partName is null) return [path];

        var parts = new List<string> { path };
        for (int i = 1; i < 100; i++)
        {
            var next = Path.Combine(dir, partName(i));
            if (!File.Exists(next)) break;
            parts.Add(next);
        }
        return parts;
    }

    /// <summary>True when <paramref name="path"/> is a first part with at least one more part on disk.</summary>
    public static bool HasMoreParts(string path) => PartIndex(path) == 0 && Parts(path).Count > 1;

    /// <summary>The size of the whole game: every part's length.</summary>
    public static long TotalLength(string path) => Parts(path).Sum(p => new FileInfo(p).Length);

    /// <summary>
    /// Reads the whole game: the parts one after the other for a split game, else the file itself (read-only, shared).
    /// </summary>
    public static Stream OpenRead(string path)
    {
        var parts = Parts(path);
        if (parts.Count == 1) return FileUtils.OpenRead(path);
        var streams = new List<FileStream>(parts.Count);
        try
        {
            foreach (var part in parts) streams.Add(FileUtils.OpenRead(part));
            return new ConcatenatedStream(streams);
        }
        catch
        {
            foreach (var s in streams) s.Dispose();
            throw;
        }
    }
}

/// <summary>Read-only, seekable view of several streams one after the other. Owns (disposes) them.</summary>
public sealed class ConcatenatedStream : Stream
{
    private readonly IReadOnlyList<Stream> _parts;
    private readonly long[] _starts;
    private long _position;

    public ConcatenatedStream(IReadOnlyList<Stream> parts)
    {
        if (parts.Count == 0) throw new ArgumentException("No parts", nameof(parts));
        _parts = parts;
        _starts = new long[parts.Count];
        long offset = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            if (!parts[i].CanSeek || !parts[i].CanRead) throw new ArgumentException("Parts must be readable and seekable", nameof(parts));
            _starts[i] = offset;
            offset += parts[i].Length;
        }
        Length = offset;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length { get; }

    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int total = 0;
        while (buffer.Length > 0 && _position < Length)
        {
            var i = PartAt(_position);
            var part = _parts[i];
            part.Position = _position - _starts[i];
            var read = part.Read(buffer[..(int)Math.Min(buffer.Length, part.Length - part.Position)]);
            if (read == 0) break;
            _position += read;
            total += read;
            buffer = buffer[read..];
        }
        return total;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int total = 0;
        while (buffer.Length > 0 && _position < Length)
        {
            var i = PartAt(_position);
            var part = _parts[i];
            part.Position = _position - _starts[i];
            var read = await part.ReadAsync(buffer[..(int)Math.Min(buffer.Length, part.Length - part.Position)], cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            _position += read;
            total += read;
            buffer = buffer[read..];
        }
        return total;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    // The last part whose start is at or before the position.
    private int PartAt(long position)
    {
        var i = Array.BinarySearch(_starts, position);
        if (i < 0) i = ~i - 1;
        // Empty parts share a start: take the last one that still has data at this position.
        while (i < _parts.Count - 1 && _starts[i + 1] == position) i++;
        return i;
    }

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        SeekOrigin.End => Length + offset,
        _ => throw new ArgumentOutOfRangeException(nameof(origin)),
    };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            foreach (var part in _parts) part.Dispose();
        base.Dispose(disposing);
    }
}
