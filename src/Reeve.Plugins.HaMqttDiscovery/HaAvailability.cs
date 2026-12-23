namespace Reeve.Plugins.HaMqttDiscovery;

/// <summary>One topic a config names for the availability of its component, and how its messages are read.</summary>
public sealed record HaAvailabilityTopic(
    string Topic, string? Template = null, string PayloadAvailable = "online", string PayloadNotAvailable = "offline");

/// <summary>How the availability topics of one component combine, as <c>availability_mode</c> names it.</summary>
public enum HaAvailabilityMode
{
    /// <summary>The last message on any of the topics decides.</summary>
    Latest,

    /// <summary>One topic that says available is enough.</summary>
    Any,

    /// <summary>Every topic has to say available.</summary>
    All,
}
