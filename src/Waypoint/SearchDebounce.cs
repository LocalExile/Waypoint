namespace Waypoint;

/// <summary>
/// Runs a window's list refresh once typing has paused, not at every key: a search over thousands of modifiers is redone
/// for the last text only. Asking again for the same refresh before the delay is over moves it back; refreshes asked for
/// together all run, once each, in the order asked. They run through <c>post</c>, on the window's thread.
/// </summary>
sealed class SearchDebounce(Action<Action> post, int delayMilliseconds = 150) : IDisposable
{
    readonly object _gate = new();
    readonly List<Action> _pending = [];
    Timer? _timer;
    bool _disposed;

    public void Request(Action refresh)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (!_pending.Contains(refresh)) _pending.Add(refresh);
            _timer ??= new Timer(_ => Fire());
            _timer.Change(delayMilliseconds, Timeout.Infinite);
        }
    }

    void Fire()
    {
        Action[] run;
        lock (_gate)
        {
            if (_disposed || _pending.Count == 0) return;
            run = [.. _pending];
            _pending.Clear();
        }
        post(() =>
        {
            foreach (var refresh in run)
            {
                lock (_gate) if (_disposed) return;
                refresh();
            }
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _pending.Clear();
            _timer?.Dispose();
        }
    }
}
