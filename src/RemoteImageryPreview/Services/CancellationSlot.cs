namespace RemoteImageryPreview.Services;

/// <summary>
/// Thread-safe owner for a single replaceable CancellationTokenSource linked to a parent lifetime token.
/// Guarantees that completing/disposing a CTS atomically clears the active slot only when it is still current,
/// eliminating ObjectDisposedException races on subsequent Cancel/Replace/Dispose calls.
/// </summary>
public sealed class CancellationSlot : IDisposable
{
    private readonly object _sync = new();
    private readonly CancellationToken _parentToken;
    private CancellationTokenSource? _current;
    private bool _disposed;

    public CancellationSlot(CancellationToken parentToken)
    {
        _parentToken = parentToken;
    }

    public CancellationTokenSource? Replace()
    {
        CancellationTokenSource? previous;
        CancellationTokenSource next;
        lock (_sync)
        {
            if (_disposed)
            {
                return null;
            }

            previous = _current;
            try
            {
                next = CancellationTokenSource.CreateLinkedTokenSource(_parentToken);
            }
            catch (ObjectDisposedException)
            {
                _disposed = true;
                _current = null;
                return null;
            }

            _current = next;
        }

        SafeCancel(previous);
        return next;
    }

    public void CancelCurrent()
    {
        CancellationTokenSource? current;
        lock (_sync)
        {
            current = _current;
        }

        SafeCancel(current);
    }

    public bool CompleteAndDispose(CancellationTokenSource cts)
    {
        ArgumentNullException.ThrowIfNull(cts);

        bool wasCurrent;
        lock (_sync)
        {
            wasCurrent = ReferenceEquals(_current, cts);
            if (wasCurrent)
            {
                _current = null;
            }
        }

        cts.Dispose();
        return wasCurrent;
    }

    public void Dispose()
    {
        CancellationTokenSource? current;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            current = _current;
            _current = null;
        }

        SafeCancel(current);
    }

    private static void SafeCancel(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // CTS completed and was disposed concurrently on another thread.
        }
    }
}

/// <summary>
/// Thread-safe debounced async trigger backed by CancellationSlot.
/// Repeated triggers cancel pending delays safely; completed triggers clear and dispose their CTS
/// without leaving dangling references.
/// </summary>
public sealed class DebouncedTrigger : IDisposable
{
    private readonly CancellationSlot _slot;
    private readonly TimeSpan _delay;
    private int _disposed;

    public DebouncedTrigger(TimeSpan delay, CancellationToken lifetimeToken)
    {
        if (delay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delay), "Debounce delay must be non-negative.");
        }

        _slot = new CancellationSlot(lifetimeToken);
        _delay = delay;
    }

    public Task ScheduleAsync(Func<CancellationToken, Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.CompletedTask;
        }

        CancellationTokenSource? cts = _slot.Replace();
        if (cts is null)
        {
            return Task.CompletedTask;
        }

        return Task.Run(async () =>
        {
            try
            {
                if (_delay > TimeSpan.Zero)
                {
                    await Task.Delay(_delay, cts.Token).ConfigureAwait(false);
                }

                if (!cts.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    await callback(cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _ = _slot.CompleteAndDispose(cts);
            }
        });
    }

    public void Cancel() => _slot.CancelCurrent();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _slot.Dispose();
        }
    }
}
