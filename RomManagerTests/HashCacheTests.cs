using AwesomeAssertions;
using RomManagerShared.Utils;

namespace RomManagerTests;

public sealed class HashCacheTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hashcache").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public async Task GetOrCompute_ReusesUntilTheFileChanges()
    {
        var file = Path.Combine(_dir, "disc.iso");
        File.WriteAllText(file, "abc");
        var store = Path.Combine(_dir, "hashes.json");
        int calls = 0;
        Task<(string, string, long)> Compute(string f) { calls++; return Task.FromResult(("sha" + calls, "crc", new FileInfo(f).Length)); }

        using (var first = new HashCache(store))
            (await first.GetOrComputeAsync(file, Compute)).Sha1.Should().Be("sha1");
        using (var second = new HashCache(store))
            (await second.GetOrComputeAsync(file, Compute)).Sha1.Should().Be("sha1"); // from disk
        calls.Should().Be(1);

        File.WriteAllText(file, "abcd");
        using var third = new HashCache(store);
        (await third.GetOrComputeAsync(file, Compute)).Sha1.Should().Be("sha2");
    }

    [Fact]
    public async Task NewHashes_AreWrittenInOneBatch_OnFlush()
    {
        var store = Path.Combine(_dir, "hashes.json");
        using var cache = new HashCache(store);
        foreach (var name in new[] { "a.iso", "b.iso", "c.iso" })
        {
            var file = Path.Combine(_dir, name);
            File.WriteAllText(file, name);
            await cache.GetOrComputeAsync(file, f => Task.FromResult(("sha-" + Path.GetFileName(f), "crc", 1L)));
        }
        File.Exists(store).Should().BeFalse("saving waits for more hashes");

        cache.Flush();

        using var reloaded = new HashCache(store);
        var hit = await reloaded.GetOrComputeAsync(Path.Combine(_dir, "b.iso"), _ => throw new InvalidOperationException("not cached"));
        hit.Sha1.Should().Be("sha-b.iso");
    }
}
