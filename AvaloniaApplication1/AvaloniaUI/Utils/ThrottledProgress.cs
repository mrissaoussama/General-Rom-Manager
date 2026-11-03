using System.Diagnostics;

namespace AvaloniaUI.Utils;

/// <summary>
/// Progress for the UI that posts at most every <paramref name="interval"/> (default 100 ms, ~10 Hz) with the latest
/// value, instead of one dispatcher job per report (a scan reports every file).
/// </summary>
public sealed class ThrottledProgress<T>(Action<T> apply, TimeSpan? interval = null) : IProgress<T>
{
    private readonly long _intervalTicks = (long)((interval ?? TimeSpan.FromMilliseconds(100)).TotalSeconds * Stopwatch.Frequency);
    private readonly Lock _lock = new();
    private long _last = long.MinValue / 2;
    private bool _posted;
    private T _latest = default!;

    public void Report(T value)
    {
        lock (_lock)
        {
            _latest = value;
            var now = Stopwatch.GetTimestamp();
            if (_posted || now - _last < _intervalTicks) return;
            _last = now;
            _posted = true;
        }
        Dispatcher.UIThread.Post(Flush);
    }

    private void Flush()
    {
        T value;
        lock (_lock)
        {
            value = _latest;
            _posted = false;
        }
        apply(value);
    }
}
