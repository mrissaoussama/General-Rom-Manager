using RomManagerShared.Base;

namespace RomManagerTests;

/// <summary>
/// Waiting in tests: generous timeouts that fail the test when they run out, instead of loops that give up silently
/// and let the assertions after them fail for the wrong reason (or pass by luck).
/// </summary>
internal static class TestWait
{
    public static readonly TimeSpan Default = TimeSpan.FromSeconds(30);

    /// <summary>Waits for <paramref name="task"/>; fails the test when it takes longer than <paramref name="timeout"/>.</summary>
    public static async Task For(Task task, TimeSpan? timeout = null, string? what = null)
    {
        try { await task.WaitAsync(timeout ?? Default, TestContext.Current.CancellationToken); }
        catch (TimeoutException) { Assert.Fail($"Timed out after {(timeout ?? Default).TotalSeconds} s waiting for {what ?? "a task"}"); }
    }

    /// <summary>Waits until the queued operation finished (completed, failed, cancelled or undone).</summary>
    public static async Task<QueuedOperation> Finished(QueuedOperation op, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? Default);
        while (!op.IsFinished)
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out after {(timeout ?? Default).TotalSeconds} s waiting for '{op.Name}' (state {op.State})");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        return op;
    }
}
