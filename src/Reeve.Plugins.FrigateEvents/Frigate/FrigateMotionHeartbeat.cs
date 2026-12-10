namespace Reeve.Plugins.FrigateEvents.Frigate;

internal sealed class FrigateMotionHeartbeat(
    TimeProvider clock, TimeSpan every, Func<bool> linkUp, Action linkLost, Func<Task> beat) : IDisposable
{
    private ITimer? _timer;
    private readonly object _gate = new();
    private int _running;
    private int _ticking;
    private bool _disposed;

    public bool IsRunning => Volatile.Read(ref _running) != 0;

    public async Task StartAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_running != 0) return;
            Volatile.Write(ref _running, 1);
            _timer = clock.CreateTimer(tick => _ = TickAsync(), null, every, every);
        }

        try { await beat().ConfigureAwait(false); } catch (Exception) { }
    }

    private async Task TickAsync()
    {
        if (Interlocked.CompareExchange(ref _ticking, 1, 0) != 0) return;
        try
        {
            if (!IsRunning) return;
            if (!linkUp()) { Stop(); linkLost(); return; }

            try { await beat().ConfigureAwait(false); }
            catch (Exception) { }
        }
        catch (Exception) { }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    public void Stop()
    {
        lock (_gate)
        {
            Volatile.Write(ref _running, 0);
            Interlocked.Exchange(ref _timer, null)?.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        Stop();
    }
}
