namespace RelayMessenger.Client.Services;

/// <summary>
/// Coalesces refresh requests so a burst of changes (a catch-up replay of thousands of packets) re-renders a view a
/// few times a second instead of once per packet. The first request runs on the next tick; requests while one is
/// pending are merged into it; after a refresh the next one waits until <c>interval</c> has passed.
/// </summary>
public sealed class RefreshThrottle : IDisposable
{
    private readonly Func<Task> _refresh;
    private readonly Func<TimeSpan> _interval;
    private readonly object _gate = new();
    private bool _scheduled;
    private bool _disposed;
    private long? _lastRunTicks;

    public RefreshThrottle(Func<Task> refresh, TimeSpan? interval = null) : this(refresh, () => interval ?? TimeSpan.FromMilliseconds(150)) { }

    public RefreshThrottle(Func<Task> refresh, Func<TimeSpan> interval)
    {
        _refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
        _interval = interval;
    }

    /// <summary>Asks for a refresh; cheap to call for every change.</summary>
    public void Request()
    {
        lock (_gate)
        {
            if (_scheduled || _disposed) return;
            _scheduled = true;
        }
        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        try
        {
            var waitMs = _lastRunTicks is { } last ? last + (long)_interval().TotalMilliseconds - Environment.TickCount64 : 0;
            if (waitMs > 0) await Task.Delay(TimeSpan.FromMilliseconds(waitMs)).ConfigureAwait(false);
            else await Task.Yield();
        }
        finally
        {
            // Always cleared, so a failure can never leave the throttle waiting for a refresh that never comes.
            lock (_gate) { _scheduled = false; }
        }
        lock (_gate) { if (_disposed) return; }
        _lastRunTicks = Environment.TickCount64;
        try { await _refresh().ConfigureAwait(false); }
        catch (ObjectDisposedException) { } // the component went away meanwhile
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; }
    }
}
