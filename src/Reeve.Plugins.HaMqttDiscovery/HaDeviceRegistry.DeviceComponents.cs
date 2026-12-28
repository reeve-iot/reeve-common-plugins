namespace Reeve.Plugins.HaMqttDiscovery;

public sealed partial class HaDeviceRegistry
{
    private sealed record ComponentChange(IReadOnlyList<HaComponentConfig> Added, IReadOnlyList<HaComponentConfig> Dropped)
    {
        public bool IsEmpty => Added.Count == 0 && Dropped.Count == 0;
    }

    private sealed class DeviceComponents
    {
        private readonly List<HaComponentConfig> _held = [];

        public List<HaComponentConfig> InForce { get; } = [];

        public int Count => _held.Count;

        public bool Holds(HaComponentConfig described) => _held.Exists(item => AreFromTheSameTopic(item, described));

        public HaComponentConfig? Find(HaComponentConfig described) =>
            _held.Find(item => !item.IsTopicGivenUp && AreFromTheSameTopic(item, described));

        public ComponentChange Place(HaComponentConfig component)
        {
            _held.RemoveAll(item => AreFromTheSameTopic(item, component));
            _held.Add(component);
            return Resolve();
        }

        public ComponentChange Remove(HaComponentConfig held)
        {
            _held.Remove(held);
            return Resolve();
        }

        public ComponentChange GiveUpTopic(HaComponentConfig held)
        {
            held.IsTopicGivenUp = true;
            return Resolve();
        }

        public void Clear()
        {
            InForce.Clear();
            _held.Clear();
        }

        private ComponentChange Resolve()
        {
            var chosen = Choose();
            _held.RemoveAll(item => item.IsTopicGivenUp && !chosen.Contains(item));
            var before = InForce.ToHashSet();
            var added = _held.Where(item => chosen.Contains(item) && !before.Contains(item)).ToList();
            var dropped = InForce.Where(item => !chosen.Contains(item)).ToList();

            var unplaced = added.ToList();
            foreach (var item in dropped)
            {
                var index = InForce.IndexOf(item);
                var successor = unplaced.Find(candidate => AreFromTheSameTopic(candidate, item)) ?? unplaced.Find(candidate => AreTheSameComponent(candidate, item));
                if (successor is null)
                {
                    InForce.RemoveAt(index);
                    continue;
                }
                InForce[index] = successor;
                unplaced.Remove(successor);
            }
            InForce.AddRange(unplaced);
            return new ComponentChange(added, dropped);
        }

        private HashSet<HaComponentConfig> Choose()
        {
            var chosen = new HashSet<HaComponentConfig>();
            var claimed = new ClaimedIdentities();
            foreach (var candidate in Enumerable.Reverse(_held).OrderByDescending(Rank))
            {
                if (claimed.TryClaim(candidate)) chosen.Add(candidate);
            }
            return chosen;
        }

        private static int Rank(HaComponentConfig component)
        {
            if (component.IsTopicGivenUp) return 0;
            return HaDiscoveryTopic.IsOfDevice(component.DiscoveryTopic) ? 2 : 1;
        }

        private static bool AreFromTheSameTopic(HaComponentConfig left, HaComponentConfig right) =>
            string.Equals(left.DiscoveryTopic, right.DiscoveryTopic, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.ComponentType, right.ComponentType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.NodeId, right.NodeId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.ObjectId, right.ObjectId, StringComparison.OrdinalIgnoreCase);

        private static bool AreTheSameComponent(HaComponentConfig left, HaComponentConfig right)
        {
            var claimed = new ClaimedIdentities();
            claimed.TryClaim(left);
            return !claimed.TryClaim(right);
        }
    }

    private sealed class ClaimedIdentities
    {
        private readonly HashSet<string> _uniqueIds = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _namesThatStandForThemselves = new(StringComparer.OrdinalIgnoreCase);

        public bool TryClaim(HaComponentConfig component)
        {
            var name = $"{component.ComponentType}|{component.ObjectId}";
            var hasUniqueId = !string.IsNullOrWhiteSpace(component.UniqueId);
            var isKnownByUniqueIdAlone = hasUniqueId && string.Equals(component.ComponentType, "switch", StringComparison.OrdinalIgnoreCase);
            if (hasUniqueId && _uniqueIds.Contains(component.UniqueId!)) return false;
            if ((isKnownByUniqueIdAlone ? _namesThatStandForThemselves : _names).Contains(name)) return false;

            if (hasUniqueId) _uniqueIds.Add(component.UniqueId!);
            _names.Add(name);
            if (!isKnownByUniqueIdAlone) _namesThatStandForThemselves.Add(name);
            return true;
        }
    }

    private static string TopicKey(HaComponentConfig component) =>
        $"{component.DiscoveryTopic}|{component.ComponentType}|{component.NodeId}|{component.ObjectId}";
}
