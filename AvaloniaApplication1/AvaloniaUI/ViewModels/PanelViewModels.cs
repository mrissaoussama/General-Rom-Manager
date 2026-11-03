using System.Collections.Concurrent;

namespace AvaloniaUI.ViewModels;

/// <summary>Live tail of the application log.</summary>
public sealed partial class LogViewModel : ViewModelBase
{
    private const int MaxLines = 500;
    private readonly ConcurrentQueue<string> _incoming = new();
    private int _flushPosted;

    public ObservableCollection<string> Lines { get; } = [];

    /// <summary>Raised on the UI thread after a batch of lines was appended (the view scrolls once per batch).</summary>
    public event Action? LinesAppended;

    public LogViewModel()
    {
        Reload();
        // Bursts (a scan logs a line per file) are appended in batches, at most ~10 times a second.
        FileUtils.LogAdded += entry =>
        {
            _incoming.Enqueue(entry);
            if (Interlocked.Exchange(ref _flushPosted, 1) == 0)
                _ = FlushSoonAsync();
        };
    }

    private async Task FlushSoonAsync()
    {
        await Task.Delay(100).ConfigureAwait(false);
        Dispatcher.UIThread.Post(Flush);
    }

    private void Flush()
    {
        Interlocked.Exchange(ref _flushPosted, 0);
        var any = false;
        while (_incoming.TryDequeue(out var entry))
        {
            Lines.Add(entry);
            any = true;
        }
        while (Lines.Count > MaxLines) Lines.RemoveAt(0);
        if (any) LinesAppended?.Invoke();
    }

    [RelayCommand]
    private void Reload()
    {
        Lines.Clear();
        foreach (var line in FileUtils.GetRecentLogs()) Lines.Add(line);
    }

    [RelayCommand]
    private void OpenFile() => Shell.OpenWithDefaultApp(FileUtils.LogFilePath);

    [RelayCommand]
    private Task Copy() => Shell.CopyAsync(string.Join(Environment.NewLine, Lines));
}

/// <summary>Row in the operations panel; <see cref="Refresh"/> re-reads the wrapped operation.</summary>
public sealed partial class OperationItemViewModel(QueuedOperation op) : ViewModelBase
{
    public QueuedOperation Operation { get; } = op;
    public string Text => $"[{Operation.Category}] {Operation.Name}"
        + (string.IsNullOrEmpty(Operation.ErrorMessage) ? "" : $" — {Operation.ErrorMessage}")
        + (HasWarning ? $" — {Operation.Warning}" : "");
    public bool HasWarning => Operation.State == OperationState.Completed && !string.IsNullOrEmpty(Operation.Warning);
    public string State => HasWarning ? Strings.Operations_PartlyDone : StateLabel(Operation.State);
    public bool IsRunning => Operation.State == OperationState.Running;
    public double Progress => Operation.ProgressPercent;
    public bool CanCancel => Operation.CanCancel;
    public bool CanUndo => Operation.CanUndo;

    public static string StateLabel(OperationState state) => state switch
    {
        OperationState.Pending => Strings.Operations_Pending,
        OperationState.Running => Strings.Operations_Running,
        OperationState.Completed => Strings.Operations_Completed,
        OperationState.Failed => Strings.Operations_Failed,
        OperationState.Cancelled => Strings.Operations_Cancelled,
        OperationState.Undone => Strings.Operations_Undone,
        _ => state.ToString(),
    };

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed partial class OperationsViewModel : ViewModelBase
{
    private readonly OperationQueue _queue;
    private readonly Dictionary<int, OperationItemViewModel> _byId = [];
    // Operations changed since the last refresh; progress reports come many times a second.
    private readonly ConcurrentDictionary<int, QueuedOperation> _changed = new();
    private int _flushPosted;

    public ObservableCollection<OperationItemViewModel> Items { get; } = [];
    public bool IsEmpty => Items.Count == 0;

    public OperationsViewModel(OperationQueue queue)
    {
        _queue = queue;
        _queue.OperationStateChanged += OnStateChanged;
        Items.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsEmpty));
    }

    private void OnStateChanged(QueuedOperation op)
    {
        _changed[op.Id] = op;
        if (Interlocked.Exchange(ref _flushPosted, 1) == 1) return;
        // Queued and finished operations show at once; running ones (progress reports) are coalesced (~10 Hz).
        if (op.State != OperationState.Running) Dispatcher.UIThread.Post(Flush);
        else _ = FlushSoonAsync();
    }

    private async Task FlushSoonAsync()
    {
        await Task.Delay(100).ConfigureAwait(false);
        Dispatcher.UIThread.Post(Flush);
    }

    private void Flush()
    {
        Interlocked.Exchange(ref _flushPosted, 0);
        foreach (var id in _changed.Keys.ToList())
        {
            if (!_changed.TryRemove(id, out var op)) continue;
            if (_byId.TryGetValue(id, out var item)) item.Refresh();
            else
            {
                item = new OperationItemViewModel(op);
                _byId[id] = item;
                Items.Add(item);
            }
        }
    }

    [RelayCommand]
    private void Cancel(OperationItemViewModel item)
    {
        _queue.Cancel(item.Operation);
        item.Refresh();
    }

    [RelayCommand]
    private Task Undo(OperationItemViewModel item) => GuardAsync(async () =>
    {
        await _queue.UndoAsync(item.Operation);
        item.Refresh();
    }, nameof(Undo));

    [RelayCommand]
    private void CancelAll()
    {
        _queue.CancelAll();
        foreach (var item in Items) item.Refresh();
    }

    [RelayCommand]
    private void ClearFinished()
    {
        _queue.ClearFinished();
        var live = _queue.Operations.Select(o => o.Id).ToHashSet();
        foreach (var item in Items.Where(i => !live.Contains(i.Operation.Id)).ToList())
        {
            Items.Remove(item);
            _byId.Remove(item.Operation.Id);
        }
    }
}
