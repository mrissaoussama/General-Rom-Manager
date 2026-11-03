using RomManagerShared.Utils;

namespace RomManagerShared.Base;

/// <summary>The lifecycle state of a queued operation.</summary>
public enum OperationState
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled,
    Undone,
}

/// <summary>
/// Describes one discrete unit of work that can be queued, executed,
/// cancelled, and optionally undone.
/// </summary>
public sealed class QueuedOperation
{
    private static int _nextId;

    public int Id { get; } = Interlocked.Increment(ref _nextId);
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string Category { get; init; } = "General";

    /// <summary>The async work to perform. Receives the CancellationToken and a progress callback (0–100).</summary>
    public required Func<CancellationToken, IProgress<double>, Task> ExecuteAsync { get; init; }

    /// <summary>Optional undo logic. If set, the operation is considered undoable (the work itself may set it).</summary>
    public Func<CancellationToken, Task>? UndoAsync { get; set; }

    public OperationState State { get; internal set; } = OperationState.Pending;
    public double ProgressPercent { get; internal set; }
    public string? ErrorMessage { get; internal set; }

    /// <summary>Set by the work itself when it finished but part of it failed ("2 of 10 failed: …").</summary>
    public string? Warning { get; set; }
    public DateTime? StartedAt { get; internal set; }
    public DateTime? CompletedAt { get; internal set; }

    /// <summary>
    /// Set by the work when it changed something <see cref="UndoAsync"/> can put back, so a failed or cancelled
    /// operation stays undoable. Also set when an undo fails, so it can be retried.
    /// </summary>
    public bool HasUndoableChanges { get; set; }

    internal CancellationTokenSource Cts { get; set; } = new();

    // Guards state changes between the runner, Cancel and Undo.
    internal object StateLock { get; } = new();

    // An undo is waiting for a slot or running.
    internal bool UndoQueued { get; set; }

    public bool CanCancel => State is OperationState.Pending or OperationState.Running;

    /// <summary>
    /// A completed operation with an undo, or a failed/cancelled one that changed something before it stopped
    /// (or whose undo failed and can be tried again).
    /// </summary>
    public bool CanUndo => UndoAsync is not null && !UndoQueued
        && (State == OperationState.Completed
            || (State is OperationState.Failed or OperationState.Cancelled && HasUndoableChanges));
    public bool IsFinished => State is OperationState.Completed or OperationState.Failed
                                                                 or OperationState.Cancelled
                                                                 or OperationState.Undone;
}

/// <summary>
/// A concurrency-limited operation queue. Operations run sequentially by
/// default (maxConcurrent=1) or N-at-a-time. Supports cancel, undo, and
/// state snapshots.
/// </summary>
public sealed class OperationQueue
{
    private readonly SemaphoreSlim _semaphore;
    private readonly List<QueuedOperation> _operations = [];
    private readonly object _lock = new();

    /// <summary>Fired whenever any operation changes state.</summary>
    public event Action<QueuedOperation>? OperationStateChanged;

    /// <summary>Fired with the operations dropped by <see cref="ClearFinished"/>.</summary>
    public event Action<IReadOnlyList<QueuedOperation>>? OperationsCleared;

    public OperationQueue(int maxConcurrent = 1)
    {
        _semaphore = new SemaphoreSlim(maxConcurrent, maxConcurrent);
    }

    /// <summary>Thread-safe snapshot of all operations.</summary>
    public IReadOnlyList<QueuedOperation> Operations
    {
        get { lock (_lock) return _operations.ToList(); }
    }

    /// <summary>Enqueue an operation and begin processing it when a slot opens.</summary>
    public QueuedOperation Enqueue(QueuedOperation op)
    {
        lock (_lock) _operations.Add(op);
        OperationStateChanged?.Invoke(op);
        _ = RunAsync(op);
        return op;
    }

    /// <summary>Adds an operation that already finished (e.g. restored from the journal) without running it.</summary>
    public QueuedOperation AddCompleted(QueuedOperation op, DateTime completedAt)
    {
        op.State = OperationState.Completed;
        op.ProgressPercent = 100;
        op.CompletedAt = completedAt;
        lock (_lock) _operations.Add(op);
        OperationStateChanged?.Invoke(op);
        return op;
    }

    /// <summary>Shorthand to enqueue a simple named action.</summary>
    public QueuedOperation Enqueue(string name, Func<CancellationToken, IProgress<double>, Task> execute,
        Func<CancellationToken, Task>? undo = null, string category = "General")
    {
        return Enqueue(new QueuedOperation
        {
            Name = name,
            ExecuteAsync = execute,
            UndoAsync = undo,
            Category = category,
        });
    }

    /// <summary>Cancel a specific operation.</summary>
    /// <remarks>
    /// A pending operation is cancelled at once. A running one is asked to stop; it becomes Cancelled when its work
    /// does (or Completed/Failed if it finished first), so a finished state is never overwritten.
    /// </remarks>
    public void Cancel(QueuedOperation op)
    {
        lock (op.StateLock)
        {
            if (!op.CanCancel || op.UndoQueued) return;
            try { op.Cts.Cancel(); }
            catch (ObjectDisposedException) { return; } // finished meanwhile
            if (op.State != OperationState.Pending) return;
            op.State = OperationState.Cancelled;
            op.CompletedAt = DateTime.Now;
        }
        OperationStateChanged?.Invoke(op);
    }

    /// <summary>Cancel all pending/running operations.</summary>
    public void CancelAll()
    {
        lock (_lock)
        {
            foreach (var op in _operations.Where(o => o.CanCancel))
                Cancel(op);
        }
    }

    /// <summary>
    /// Undo an operation (if <see cref="QueuedOperation.CanUndo"/>). Runs in a queue slot, so it never overlaps
    /// other work on the same files. A failed undo leaves the operation Failed and undoable, to try again.
    /// </summary>
    public async Task UndoAsync(QueuedOperation op)
    {
        lock (op.StateLock)
        {
            if (!op.CanUndo) return;
            op.UndoQueued = true;
        }
        await _semaphore.WaitAsync();
        try
        {
            lock (op.StateLock) op.State = OperationState.Running;
            OperationStateChanged?.Invoke(op);
            await op.UndoAsync!(CancellationToken.None);
            lock (op.StateLock)
            {
                op.State = OperationState.Undone;
                op.ErrorMessage = null;
                op.HasUndoableChanges = false;
            }
        }
        catch (Exception ex)
        {
            lock (op.StateLock)
            {
                op.ErrorMessage = $"Undo failed: {ex.Message}";
                op.State = OperationState.Failed;
                op.HasUndoableChanges = true;
            }
            AppLog.Warn($"[OperationQueue] Undo failed for '{op.Name}': {ex.Message}");
        }
        finally
        {
            op.UndoQueued = false;
            _semaphore.Release();
            OperationStateChanged?.Invoke(op);
        }
    }

    /// <summary>Remove all finished operations from the list.</summary>
    public void ClearFinished()
    {
        List<QueuedOperation> removed;
        lock (_lock)
        {
            removed = _operations.Where(o => o.IsFinished).ToList();
            _operations.RemoveAll(o => o.IsFinished);
        }
        if (removed.Count > 0) OperationsCleared?.Invoke(removed);
    }

    // ── Internal ──────────────────────────────────────────────────────────

    private async Task RunAsync(QueuedOperation op)
    {
        try
        {
            await _semaphore.WaitAsync(op.Cts.Token);
        }
        catch (OperationCanceledException)
        {
            lock (op.StateLock)
            {
                op.State = OperationState.Cancelled;
                op.CompletedAt ??= DateTime.Now;
                op.Cts.Dispose();
            }
            OperationStateChanged?.Invoke(op);
            return;
        }

        lock (op.StateLock)
        {
            // Cancelled between getting the slot and starting.
            if (op.State != OperationState.Pending)
            {
                op.Cts.Dispose();
                _semaphore.Release();
                return;
            }
            op.State = OperationState.Running;
            op.StartedAt = DateTime.Now;
        }

        OperationState final;
        string? error = null;
        try
        {
            OperationStateChanged?.Invoke(op);

            var progress = new Progress<double>(pct =>
            {
                op.ProgressPercent = pct;
                OperationStateChanged?.Invoke(op);
            });

            await op.ExecuteAsync(op.Cts.Token, progress);
            final = OperationState.Completed;
        }
        catch (OperationCanceledException)
        {
            final = OperationState.Cancelled;
        }
        catch (Exception ex)
        {
            final = OperationState.Failed;
            error = ex.Message;
            AppLog.Warn($"[OperationQueue] '{op.Name}' failed: {ex.Message}");
        }

        lock (op.StateLock)
        {
            op.State = final;
            if (final == OperationState.Completed) op.ProgressPercent = 100;
            if (error is not null) op.ErrorMessage = error;
            op.CompletedAt = DateTime.Now;
            op.Cts.Dispose();
        }
        _semaphore.Release();
        OperationStateChanged?.Invoke(op);
    }
}
