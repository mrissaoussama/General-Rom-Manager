using Microsoft.EntityFrameworkCore;

namespace RomManagerShared.Base.Database;

public class RomHashRepository
{
    private readonly AppDbContext _context;
    private readonly DbSet<RomHash> RomHashes;

    public RomHashRepository(AppDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        RomHashes = context.RomHashes;
    }

    /// <summary>
    /// Stores the hashes not already there (same file name, extension and value), with one query and one save.
    /// Returns how many were added.
    /// </summary>
    public async Task<int> AddIfNewRange(IEnumerable<RomHash> romHashes, CancellationToken ct = default)
    {
        var incoming = romHashes
            .Where(h => !string.IsNullOrEmpty(h.Value))
            .DistinctBy(h => (h.Filename, h.Extension, h.Value))
            .ToList();
        if (incoming.Count == 0) return 0;

        var values = incoming.Select(h => h.Value).Distinct().ToList();
        var existing = new HashSet<(string?, string?, string)>();
        // SQLite caps the number of parameters per statement: query in chunks.
        foreach (var chunk in values.Chunk(500))
        {
            var rows = await RomHashes.AsNoTracking()
                .Where(h => chunk.Contains(h.Value))
                .Select(h => new { h.Filename, h.Extension, h.Value })
                .ToListAsync(ct);
            foreach (var row in rows) existing.Add((row.Filename, row.Extension, row.Value));
        }

        var added = incoming.Where(h => !existing.Contains((h.Filename, h.Extension, h.Value))).ToList();
        if (added.Count == 0) return 0;
        await RomHashes.AddRangeAsync(added, ct);
        await _context.SaveChangesAsync(ct);
        return added.Count;
    }
}
