using System.Collections.Concurrent;
using Reeve.Ble.Decoding;

namespace Reeve.Plugins.ESPHome;

internal sealed class BleSensorTable
{
    internal static readonly TimeSpan DefaultIdleTtl = TimeSpan.FromHours(1);
    internal const int DefaultCapacity = 512;

    private sealed class Entry(long lastSeen)
    {
        public readonly BleTelemetryAccumulator Accumulator = new();
        public long LastSeen = lastSeen;
    }

    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly TimeProvider time;
    private readonly long idleTtl;
    private readonly int capacity;
    private long nextSweep;

    public BleSensorTable(TimeProvider? time = null, TimeSpan? idleTtl = null, int capacity = DefaultCapacity)
    {
        this.time = time ?? TimeProvider.System;
        this.idleTtl = ToTimestampUnits(idleTtl ?? DefaultIdleTtl);
        this.capacity = capacity;
        nextSweep = this.time.GetTimestamp() + this.idleTtl / 4;
    }

    public int Count => entries.Count;

    public (MergedState Merged, bool IsNew)? Merge(string address, DeviceData data)
    {
        var now = time.GetTimestamp();
        var isNew = false;
        if (!entries.TryGetValue(address, out var entry))
        {
            if (data.Capabilities.Length == 0)
            {
                return null;
            }

            var created = new Entry(now);
            entry = entries.GetOrAdd(address, created);
            isNew = ReferenceEquals(entry, created);
        }

        Volatile.Write(ref entry.LastSeen, now);
        var merged = entry.Accumulator.Merge(address, data);

        if (isNew && entries.Count > capacity)
        {
            Trim(now);
        }
        else if (now >= Volatile.Read(ref nextSweep))
        {
            Volatile.Write(ref nextSweep, now + idleTtl / 4);
            EvictIdle(now);
        }

        return (merged, isNew);
    }

    private long ToTimestampUnits(TimeSpan span) => (long)(span.TotalSeconds * time.TimestampFrequency);

    private void EvictIdle(long now)
    {
        foreach (var kv in entries)
        {
            if (now - Volatile.Read(ref kv.Value.LastSeen) > idleTtl)
            {
                entries.TryRemove(kv);
            }
        }
    }

    private void Trim(long now)
    {
        EvictIdle(now);
        var excess = entries.Count - capacity;
        if (excess <= 0)
        {
            return;
        }

        foreach (var kv in entries.OrderBy(kv => Volatile.Read(ref kv.Value.LastSeen)).Take(excess).ToList())
        {
            entries.TryRemove(kv);
        }
    }
}
