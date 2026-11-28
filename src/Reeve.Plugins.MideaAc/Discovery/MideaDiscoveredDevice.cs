using System.Net;

namespace Reeve.Plugins.MideaAc.Discovery;

internal sealed record MideaDiscoveredDevice
{
    public const byte AirConditionerType = 0xAC;

    public required ulong DeviceId { get; init; }

    public required byte DeviceType { get; init; }

    public required int ProtocolVersion { get; init; }

    public required IPAddress ReportedAddress { get; init; }

    public required int Port { get; init; }

    public required string SerialNumber { get; init; }

    public required string Ssid { get; init; }

    public bool IsAirConditioner => DeviceType == AirConditionerType;

    public bool IsSupportedProtocolVersion => ProtocolVersion == 3;
}
