namespace Reeve.Plugins.ESPHome;

internal sealed record ObservedEntity(string SourceId, string FriendlyName, string TypeLabel, bool IsUnknown);

internal sealed record ObservedBleCandidate(string Mac, string? Name);

internal sealed record ConnectionObservation(
    string NodeId,
    string? NodeName,
    bool IsConnected,
    bool IsAuthFailed,
    ApiEncryptionStatus Encryption,
    bool IsEncrypted,
    IReadOnlyList<ObservedEntity> Entities,
    IReadOnlyList<ObservedBleCandidate> BleNeedsBindkey);
