namespace Reeve.Plugins.HaMqttDiscovery;

public sealed partial class HaDeviceRegistry
{
    private sealed class DeviceComponents
    {
        private readonly List<HaComponentConfig> _waiting = [];

        public List<HaComponentConfig> InForce { get; } = [];

        public int Count => InForce.Count + _waiting.Count;

        public bool Holds(HaComponentConfig described) =>
            InForce.Exists(item => AreFromTheSameTopic(item, described)) || _waiting.Exists(item => AreFromTheSameTopic(item, described));

        public HaComponentConfig? Place(HaComponentConfig component, out bool inForce)
        {
            _waiting.RemoveAll(item => AreFromTheSameTopic(item, component));
            var index = InForce.FindIndex(item => AreFromTheSameTopic(item, component));
            var isUpdate = index >= 0;
            if (!isUpdate) index = InForce.FindIndex(item => AreTheSameComponent(item, component));
            inForce = isUpdate || index < 0 || Rank(component) >= Rank(InForce[index]);
            if (!inForce)
            {
                KeepWaiting(component);
                return null;
            }
            if (index < 0)
            {
                InForce.Add(component);
                return null;
            }

            var displaced = InForce[index];
            InForce[index] = component;
            if (!isUpdate) KeepWaiting(displaced);
            return displaced;
        }

        public HaComponentConfig? Remove(HaComponentConfig described)
        {
            _waiting.RemoveAll(item => AreFromTheSameTopic(item, described));
            var index = InForce.FindIndex(item => AreFromTheSameTopic(item, described));
            if (index < 0) return null;
            var removed = InForce[index];
            InForce.RemoveAt(index);
            return removed;
        }

        public HaComponentConfig? GiveUpTopic(HaComponentConfig described)
        {
            var current = InForce.Find(item => AreFromTheSameTopic(item, described));
            if (current is null || _waiting.Exists(item => AreTheSameComponent(item, current))) return Remove(described);
            current.DiscoveryTopic = HaDiscoveryTopic.GivenUp;
            return null;
        }

        public List<HaComponentConfig> PromoteWaiting()
        {
            var promoted = new List<HaComponentConfig>();
            foreach (var candidate in Enumerable.Reverse(_waiting).OrderByDescending(Rank).ToArray())
            {
                if (InForce.Exists(item => AreTheSameComponent(item, candidate))) continue;
                _waiting.Remove(candidate);
                InForce.Add(candidate);
                promoted.Add(candidate);
            }
            return promoted;
        }

        public void Clear()
        {
            InForce.Clear();
            _waiting.Clear();
        }

        private void KeepWaiting(HaComponentConfig component)
        {
            if (component.DiscoveryTopic != HaDiscoveryTopic.GivenUp) _waiting.Add(component);
        }

        private static int Rank(HaComponentConfig component)
        {
            if (component.DiscoveryTopic == HaDiscoveryTopic.GivenUp) return 0;
            return HaDiscoveryTopic.IsOfDevice(component.DiscoveryTopic) ? 2 : 1;
        }

        private static bool AreFromTheSameTopic(HaComponentConfig left, HaComponentConfig right) =>
            string.Equals(left.DiscoveryTopic, right.DiscoveryTopic, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.ComponentType, right.ComponentType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.NodeId, right.NodeId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.ObjectId, right.ObjectId, StringComparison.OrdinalIgnoreCase);

        private static bool AreTheSameComponent(HaComponentConfig left, HaComponentConfig right) =>
            (!string.IsNullOrEmpty(right.UniqueId) && string.Equals(left.UniqueId, right.UniqueId, StringComparison.OrdinalIgnoreCase))
            || (string.Equals(left.ComponentType, right.ComponentType, StringComparison.OrdinalIgnoreCase)
                && string.Equals(left.ObjectId, right.ObjectId, StringComparison.OrdinalIgnoreCase)
                && !AreSeparateSwitches(left, right));

        private static bool AreSeparateSwitches(HaComponentConfig left, HaComponentConfig right) =>
            string.Equals(left.ComponentType, "switch", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(left.UniqueId) && !string.IsNullOrWhiteSpace(right.UniqueId)
            && Rank(left) == Rank(right) && Rank(left) > 0;
    }
}
