using System.ComponentModel;

namespace AvaloniaUI.ViewModels;

/// <summary>
/// Keeps a PropertyChanged handler on exactly the items of a collection. Resets (Clear) carry no OldItems, so a plain
/// "+= on NewItems, -= on OldItems" leaks a subscription per item each time the collection is rebuilt.
/// </summary>
public sealed class ItemSubscriptions<T> where T : class, INotifyPropertyChanged
{
    private readonly ObservableCollection<T> _source;
    private readonly PropertyChangedEventHandler _handler;
    private readonly HashSet<T> _subscribed = new(ReferenceEqualityComparer.Instance);

    public ItemSubscriptions(ObservableCollection<T> source, PropertyChangedEventHandler handler, Action? collectionChanged = null)
    {
        _source = source;
        _handler = handler;
        source.CollectionChanged += (_, _) =>
        {
            Sync();
            collectionChanged?.Invoke();
        };
        Sync();
    }

    /// <summary>Items currently subscribed to (for tests).</summary>
    public int Count => _subscribed.Count;

    private void Sync()
    {
        var current = _source.ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var gone in _subscribed.Where(i => !current.Contains(i)).ToList())
        {
            gone.PropertyChanged -= _handler;
            _subscribed.Remove(gone);
        }
        foreach (var item in _source)
            if (_subscribed.Add(item))
                item.PropertyChanged += _handler;
    }
}
