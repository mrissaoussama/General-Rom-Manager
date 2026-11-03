using System.Collections.Specialized;
using System.ComponentModel;

namespace AvaloniaUI.ViewModels;

/// <summary>
/// The rows of a page. Bulk changes (a scan's result, a batch of deletions) raise one Reset instead of one event
/// per row, so the view, the filter sets and the pages listening to it refresh once.
/// </summary>
public sealed class RomCollection : ObservableCollection<RomViewModel>
{
    public RomCollection() { }

    public RomCollection(IEnumerable<RomViewModel> rows) : base(rows) { }

    /// <summary>Replaces every row with <paramref name="rows"/> (one Reset).</summary>
    public void ReplaceAll(IEnumerable<RomViewModel> rows)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var row in rows) Items.Add(row);
        RaiseReset();
    }

    /// <summary>Removes <paramref name="rows"/> (one Reset); returns how many were removed.</summary>
    public int RemoveRange(IEnumerable<RomViewModel> rows)
    {
        var gone = rows.ToHashSet(ReferenceEqualityComparer.Instance);
        if (gone.Count == 0) return 0;
        CheckReentrancy();
        var kept = Items.Where(r => !gone.Contains(r)).ToList();
        var removed = Items.Count - kept.Count;
        if (removed == 0) return 0;
        Items.Clear();
        foreach (var row in kept) Items.Add(row);
        RaiseReset();
        return removed;
    }

    private void RaiseReset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
