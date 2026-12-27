using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Plugins.AppleTv.Support;

internal static class Commands
{
    public static DeviceCommand Of(params DeviceCommandValue[] values) => new(DeviceType.MediaPlayer, values);

    public static DeviceCommand Power(bool on) => Of(DeviceCommandValue.Toggle(AppleTvDeviceModel.IsOnKey, on));

    public static DeviceCommand Transport(string token) => Of(DeviceCommandValue.Enum(AppleTvDeviceModel.CommandKey, token));

    public static DeviceCommand Source(string app) => Of(DeviceCommandValue.OpenEnum(AppleTvDeviceModel.SourceKey, app));

    public static DeviceCommand Volume(double percent) => Of(DeviceCommandValue.Number(AppleTvDeviceModel.VolumeKey, percent));

    public static DeviceCommand Position(double seconds) => Of(DeviceCommandValue.Number(AppleTvDeviceModel.PositionKey, seconds));

    public static string? Property(this MediaPlayerDevice device, string key) =>
        device.UnmappedProperties?.FirstOrDefault(p => p.Key == key)?.CurrentValue;
}
