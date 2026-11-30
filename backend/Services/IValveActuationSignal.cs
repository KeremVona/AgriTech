namespace AgriTech.Api.Services;

/// <summary>
/// Lightweight non-blocking wakeup signal used to notify ValveActuatorWorker immediately whenever
/// a new PENDING irrigation_event is created (via automated MAD threshold trip or manual override).
/// </summary>
public interface IValveActuationSignal : IDisposable
{
    /// <summary>
    /// Wakes up the valve actuator background worker immediately (coalesced, non-blocking).
    /// </summary>
    void NotifyPendingWork();

    /// <summary>
    /// Waits asynchronously until either a wakeup signal arrives, the timeout elapses, or cancellation is requested.
    /// </summary>
    Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed class ValveActuationSignal : IValveActuationSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);
    private int _disposed;

    public void NotifyPendingWork()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            if (_signal.CurrentCount == 0)
            {
                _signal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        try
        {
            return await _signal.WaitAsync(timeout, cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _signal.Dispose();
    }
}
