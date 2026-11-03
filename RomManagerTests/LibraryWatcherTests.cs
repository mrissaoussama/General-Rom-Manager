using AwesomeAssertions;
using RomManagerShared.Base.Library;

namespace RomManagerTests;

public sealed class LibraryWatcherTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_root, true);

    // Positive waits: generous, and the test fails when they run out.
    private static Task WaitFiredAsync(TaskCompletionSource tcs) => TestWait.For(tcs.Task, TimeSpan.FromSeconds(20), "the Changed event");

    // Negative waits ("nothing happens") can only watch for a while: several debounce periods.
    private static async Task<bool> FiresWithinAsync(TaskCompletionSource tcs, TimeSpan window) =>
        await Task.WhenAny(tcs.Task, Task.Delay(window, TestContext.Current.CancellationToken)) == tcs.Task;

    [Fact]
    public async Task Changed_FiresOnceForBurstOfMatchingFiles()
    {
        var debounce = TimeSpan.FromMilliseconds(300);
        int count = 0;
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new LibraryWatcher(_root, ["nsp"], debounce);
        watcher.Changed += () =>
        {
            if (Interlocked.Increment(ref count) == 1) fired.TrySetResult();
            else second.TrySetResult();
        };

        for (int i = 0; i < 5; i++)
            File.WriteAllText(Path.Combine(_root, $"{i}.nsp"), "x");

        await WaitFiredAsync(fired);
        (await FiresWithinAsync(second, debounce * 4)).Should().BeFalse("one burst of changes is reported once");
        count.Should().Be(1);
    }

    [Fact]
    public async Task Changed_IgnoresUnrelatedExtensions()
    {
        var debounce = TimeSpan.FromMilliseconds(200);
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new LibraryWatcher(_root, ["nsp"], debounce);
        watcher.Changed += () => fired.TrySetResult();

        File.WriteAllText(Path.Combine(_root, "notes.txt"), "x");

        (await FiresWithinAsync(fired, debounce * 5)).Should().BeFalse();

        // The watcher is alive: a matching file is still reported.
        File.WriteAllText(Path.Combine(_root, "game.nsp"), "x");
        await WaitFiredAsync(fired);
    }

    [Fact]
    public void Polling_IsOnlyOnForNetworkPathsUnlessForced()
    {
        using var local = new LibraryWatcher(_root, ["nsp"]);
        using var forced = new LibraryWatcher(_root, ["nsp"], pollInterval: TimeSpan.FromMinutes(5));

        local.IsPolling.Should().BeFalse();
        forced.IsPolling.Should().BeTrue();
        LibraryWatcher.IsNetworkPath(_root).Should().BeFalse();
        if (OperatingSystem.IsWindows())
            LibraryWatcher.IsNetworkPath(@"\\server\share\roms").Should().BeTrue();
    }
}
