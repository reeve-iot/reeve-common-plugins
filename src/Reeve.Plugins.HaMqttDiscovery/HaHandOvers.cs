namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed class HaHandOvers
{
    private readonly Dictionary<string, HandOver> _underWay = new(StringComparer.OrdinalIgnoreCase);

    private sealed class HandOver
    {
        public bool ChangedSince { get; set; }

        public bool EverLeftToHolder { get; set; }
    }

    public bool TryBeginOrLeaveToHolder(string deviceSourceId)
    {
        lock (_underWay)
        {
            if (_underWay.TryAdd(deviceSourceId, new HandOver())) return true;
            var handOver = _underWay[deviceSourceId];
            handOver.ChangedSince = true;
            handOver.EverLeftToHolder = true;
            return false;
        }
    }

    public bool TryEnd(string deviceSourceId)
    {
        lock (_underWay)
        {
            var handOver = _underWay[deviceSourceId];
            if (!handOver.ChangedSince)
            {
                _underWay.Remove(deviceSourceId);
                return true;
            }
            handOver.ChangedSince = false;
            return false;
        }
    }

    public bool AbandonAndTellWhetherOthersRelyOnIt(string deviceSourceId)
    {
        lock (_underWay)
            return _underWay.Remove(deviceSourceId, out var handOver) && handOver.EverLeftToHolder;
    }
}
