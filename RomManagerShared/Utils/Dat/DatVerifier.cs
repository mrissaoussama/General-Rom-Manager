using RomManagerShared.Base;

namespace RomManagerShared.Utils.Dat;

/// <summary>How a file's own hashes compare with the console's DATs.</summary>
public enum DatVerdict
{
    /// <summary>The file has no computed hashes yet.</summary>
    NotHashed,
    /// <summary>A DAT lists exactly this file (a good dump).</summary>
    Verified,
    /// <summary>No DAT lists this file: a bad or modified dump, a hack, or a title the DAT lacks.</summary>
    NotInDat,
}

/// <summary>
/// The verdict for a rom. For a .cue/.gdi set, <see cref="Misses"/> names the track files no DAT lists (or that are
/// missing or not hashed), and <see cref="Match"/> is the DAT entry of its first track.
/// </summary>
public sealed record DatCheck(Rom Rom, DatVerdict Verdict, DatEntry? Match)
{
    public IReadOnlyList<string> Misses { get; init; } = [];
}

/// <summary>Checks roms against DATs by the hashes computed from their files ("Local" hashes).</summary>
public static class DatVerifier
{
    public static DatCheck Verify(Rom rom, IReadOnlyList<DatIndex> indexes)
    {
        var local = rom.Hashes?.Where(h => h.Description == "Local").ToList() ?? [];
        // A .cue/.gdi set: Redump lists each track, the sheet text is not dumped data.
        if (rom.Path is not null && Disc.DiscSheet.IsSheet(rom.Path) && RomUtils.GetCompanionFiles(rom) is { Count: > 0 } tracks)
            return VerifyTracks(rom, tracks, local, indexes);

        string? Hash(HashTypeEnum type) => local.LastOrDefault(h => h.Type == type)?.Value?.ToLowerInvariant();
        var (sha1, crc) = (Hash(HashTypeEnum.SHA1), Hash(HashTypeEnum.CRC32));
        if (sha1 is null && crc is null) return new(rom, DatVerdict.NotHashed, null);
        // A split game (Game.iso.0 + parts) was hashed as one file: compare the size of all its parts.
        var size = rom.Path is { } path && File.Exists(path) ? SplitFile.TotalLength(path) : rom.Size ?? 0;
        return Find(indexes, sha1, crc, size) is { } match
            ? new(rom, DatVerdict.Verified, match)
            : new(rom, DatVerdict.NotInDat, null);
    }

    // Every track must be in a DAT, and all in the same game: tracks of two different discs are no good dump.
    private static DatCheck VerifyTracks(Rom rom, IReadOnlyList<string> tracks, List<RomHash> local, IReadOnlyList<DatIndex> indexes)
    {
        var misses = new List<string>();
        var matches = new List<(string Track, DatEntry Entry)>();
        var hashedAny = false;
        foreach (var track in tracks)
        {
            var (stem, ext) = (Path.GetFileNameWithoutExtension(track), Path.GetExtension(track).TrimStart('.'));
            var mine = local.Where(h => h.Filename == stem && h.Extension == ext).ToList();
            string? Hash(HashTypeEnum type) => mine.LastOrDefault(h => h.Type == type)?.Value?.ToLowerInvariant();
            var (sha1, crc) = (Hash(HashTypeEnum.SHA1), Hash(HashTypeEnum.CRC32));
            hashedAny |= sha1 is not null || crc is not null;
            if ((sha1 is null && crc is null) || !File.Exists(track)
                || Find(indexes, sha1, crc, new FileInfo(track).Length) is not { } match)
                misses.Add(Path.GetFileName(track));
            else
                matches.Add((track, match));
        }
        if (!hashedAny) return new(rom, DatVerdict.NotHashed, null);
        var first = matches.Count > 0 ? matches[0].Entry : null;
        // A track that a DAT lists under another game does not belong to this set.
        misses.AddRange(matches.Where(m => m.Entry.Game != first!.Game).Select(m => Path.GetFileName(m.Track)));
        return misses.Count == 0
            ? new(rom, DatVerdict.Verified, first)
            : new(rom, DatVerdict.NotInDat, first) { Misses = misses };
    }

    private static DatEntry? Find(IReadOnlyList<DatIndex> indexes, string? sha1, string? crc, long size)
    {
        foreach (var index in indexes)
            if (index.Find(sha1, crc, size) is { } match)
                return match;
        return null;
    }
}
