using System.Text.Json.Nodes;

namespace Reeve.Plugins.TpLink.Devices;

internal interface IDeviceDialect
{
    Task<DeviceReading> ReadAsync(bool withMeters, CancellationToken cancellationToken);

    IReadOnlyList<JsonObject> Translate(DeviceChange change, DeviceReading current);

    Task SendAsync(JsonObject message, CancellationToken cancellationToken);
}
