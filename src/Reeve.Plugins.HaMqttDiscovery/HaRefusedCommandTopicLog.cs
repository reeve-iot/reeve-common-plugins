using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed class HaRefusedCommandTopicLog(Guid instanceId, ILogger logger)
{
    /// <summary>
    /// The most distinct refusals kept for the diagnostics, newest last; a refusal seen again moves to the end
    /// instead of taking a second place.
    /// </summary>
    public const int MaxRecent = 32;

    private readonly Lock _lock = new();
    private readonly List<string> _recent = [];
    private long _count;

    public void Record(string componentType, string objectId, string deviceSourceId, HaRefusedCommandTopic refused)
    {
        logger.LogWarning("[HaDiscovery:{Id}] {ComponentType}/{ObjectId} of {DeviceId}: the {Key} {Topic} is not used, because {Reason}; the command it carries is not offered.",
            instanceId, HaLogText.Safe(componentType), HaLogText.Safe(objectId), HaLogText.Safe(deviceSourceId),
            refused.Key, HaLogText.Safe(refused.Topic), refused.Reason);
        var entry = $"{HaLogText.Safe(deviceSourceId)} {HaLogText.Safe(componentType)}/{HaLogText.Safe(objectId)} {refused.Key} {HaLogText.Safe(refused.Topic)}: {refused.Reason}";
        lock (_lock)
        {
            _count++;
            _recent.Remove(entry);
            _recent.Add(entry);
            if (_recent.Count > MaxRecent)
                _recent.RemoveAt(0);
        }
    }

    public void CopyTo(IDictionary<string, object?> data)
    {
        lock (_lock)
        {
            data["refusedCommandTopicCount"] = _count;
            data["recentRefusedCommandTopics"] = _recent.ToArray();
        }
    }
}
