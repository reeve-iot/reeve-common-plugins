using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.Shared;

internal sealed partial class ConnectionLeaseRetry<TTarget>
{
    private const int MinimumIntervalMilliseconds = 10;

    private readonly Func<string, TTarget, CancellationToken, Task<bool>> tryConnect;
    private readonly ILogger logger;
    private readonly string label;
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> pending = new();

    internal TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(10);

    public ConnectionLeaseRetry(Func<string, TTarget, CancellationToken, Task<bool>> tryConnect, ILogger logger, string label)
    {
        this.tryConnect = tryConnect;
        this.logger = logger;
        this.label = label;
    }

    public bool TryUpdate(string id, TTarget target)
    {
        lock (gate)
        {
            if (!pending.TryGetValue(id, out var entry)) return false;
            entry.Target = target;
            return true;
        }
    }

    public void Schedule(string id, TTarget target, CancellationToken ct)
    {
        lock (gate)
        {
            if (pending.TryGetValue(id, out var existing))
            {
                existing.Target = target;
                existing.Again = true;
                return;
            }

            var entry = new Entry(target);
            pending[id] = entry;
            LogNoLeaseYet(logger, label, id, Interval);
            entry.Loop = Task.Run(() => RunAsync(id, entry, ct), CancellationToken.None);
        }
    }

    public async Task StopAsync()
    {
        Task[] loops;
        lock (gate) loops = pending.Values.Select(e => e.Loop).Where(t => t is not null).ToArray()!;
        await Task.WhenAll(loops);
    }

    private async Task RunAsync(string id, Entry entry, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var wait = Interval.TotalMilliseconds < MinimumIntervalMilliseconds ? TimeSpan.FromMilliseconds(MinimumIntervalMilliseconds) : Interval;
                await Task.Delay(wait + TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * wait.TotalMilliseconds / 2), ct);

                bool connected;
                try
                {
                    TTarget target;
                    lock (gate) target = entry.Target;
                    connected = await tryConnect(id, target, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "[{Label}] Connecting {Id} failed; retrying.", label, id);
                    connected = false;
                }

                if (!connected) continue;
                lock (gate)
                {
                    if (!entry.Again)
                    {
                        pending.Remove(id);
                        return;
                    }

                    entry.Again = false;
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (gate)
            {
                if (pending.TryGetValue(id, out var current) && ReferenceEquals(current, entry)) pending.Remove(id);
            }
        }
    }

    private sealed class Entry(TTarget target)
    {
        public TTarget Target { get; set; } = target;
        public bool Again { get; set; }
        public Task? Loop { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[{Label}] Device {Id} has no lease yet; retrying every {Interval}.")]
    private static partial void LogNoLeaseYet(ILogger logger, string label, string id, TimeSpan interval);
}
