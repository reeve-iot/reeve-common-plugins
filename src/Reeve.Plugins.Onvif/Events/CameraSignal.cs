namespace Reeve.Plugins.Onvif.Events;

internal enum CameraSignal
{
    Motion,
    Tamper,
    Person,
    Vehicle,
    Animal,
    Face,
    Package,
    Doorbell,
    LineCrossed,
    DigitalInput,
    Relay,
}

internal enum ReadingPhase
{
    Settling,
    Answering,
    Listening,
}

internal enum PropertyOperation
{
    None,
    Initialized,
    Changed,
    Deleted,
}

internal sealed record CameraReading(
    CameraSignal Signal, string Key, bool? Active, PropertyOperation Operation, string? Token, string? Rule)
{
    public DateTimeOffset? OccurredAt { get; init; }
}
