using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Devices;

internal sealed class LightUnit(string sourceId, string friendlyName, int channel, int capacity, bool hasToggleX)
    : MerossUnit(sourceId, friendlyName)
{
    private const string IsOnKey = "light.isOn";
    private const string BrightnessKey = "light.brightness";
    private const string ColorTemperatureKey = "light.colorTemperature";
    private const string ColorKey = "light.color";

    private bool Supports(int flag) => (capacity & flag) != 0;

    public override string Signature => $"light:{channel}:{capacity}:{hasToggleX}";

    public override TypedDiscoveredDevice Describe() =>
        new DiscoveredLightDevice(
            SourceId, FriendlyName, null,
            new DiscoveredToggleFeature("isOn", "State", IsControllable: true),
            Brightness: Supports(MerossCanonicalMaps.LightCapacityLuminance)
                ? new DiscoveredNumericFeature("brightness", "Brightness", true, 1, 100, 1, "%")
                : null,
            ColorTemperature: Supports(MerossCanonicalMaps.LightCapacityTemperature)
                ? new DiscoveredNumericFeature("colorTemperature", "Color Temperature", true,
                    MerossCanonicalMaps.KelvinMin, MerossCanonicalMaps.KelvinMax, 1, "K")
                : null,
            Color: Supports(MerossCanonicalMaps.LightCapacityRgb)
                ? new DiscoveredColorFeature("red", "green", "blue", "Color", IsControllable: true)
                : null);

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        var light = MerossJson.ByChannel(snapshot.Digest[MerossKeys.Light], channel);
        var onoff = hasToggleX
            ? MerossJson.ByChannel(snapshot.Digest[MerossKeys.ToggleX], channel).Integer(MerossKeys.OnOff)
            : light.Integer(MerossKeys.OnOff);

        if (light is null || onoff is not { } isOn)
        {
            return null;
        }

        var mode = light.Integer(MerossKeys.Capacity) ?? 0;
        var showsColor = (mode & MerossCanonicalMaps.LightCapacityRgb) != 0;
        var showsTemperature = !showsColor && (mode & MerossCanonicalMaps.LightCapacityTemperature) != 0;

        return new LightDevice(Id, SourceId, FriendlyName, true, observedAt, isOn != 0,
            Brightness: Supports(MerossCanonicalMaps.LightCapacityLuminance) && light.Integer(MerossKeys.Luminance) is >= 0 and <= 100 and var luminance
                ? luminance
                : null,
            ColorTemperature: showsTemperature && light.Integer(MerossKeys.Temperature) is { } temperature
                ? MerossCanonicalMaps.LightTemperatureToKelvin(temperature)
                : null,
            Color: showsColor && light.Integer(MerossKeys.Rgb) is >= 0 and <= 0xFFFFFF and var rgb
                ? new ColorValue((byte)(rgb >> 16), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF))
                : null);
    }

    public override IReadOnlyList<MerossRequest> Translate(DeviceCommand command, MerossSnapshot snapshot)
    {
        var current = MerossJson.ByChannel(snapshot.Digest[MerossKeys.Light], channel) ?? throw NoReading();
        bool? isOn = null;
        JsonObject? light = null;

        foreach (var value in command.Values)
        {
            switch (value.Key)
            {
                case IsOnKey when value.BoolValue is { } requested:
                    isOn = requested;
                    break;
                case BrightnessKey when value.NumberValue is { } percent && Supports(MerossCanonicalMaps.LightCapacityLuminance):
                    light ??= Restate(current);
                    light[MerossKeys.Luminance] = (int)Math.Clamp(Math.Round(percent), 1, 100);
                    break;
                case ColorTemperatureKey when value.NumberValue is { } kelvin && Supports(MerossCanonicalMaps.LightCapacityTemperature):
                    light ??= Restate(current);
                    light[MerossKeys.Temperature] = MerossCanonicalMaps.KelvinToLightTemperature(kelvin);
                    light[MerossKeys.Capacity] = MerossCanonicalMaps.LightCapacityTemperature | LuminanceFlag();
                    break;
                case ColorKey when value.ColorValue is { } color && Supports(MerossCanonicalMaps.LightCapacityRgb):
                    light ??= Restate(current);
                    light[MerossKeys.Rgb] = (color.Red << 16) | (color.Green << 8) | color.Blue;
                    light[MerossKeys.Capacity] = MerossCanonicalMaps.LightCapacityRgb | LuminanceFlag();
                    break;
                default:
                    throw Unsupported(value);
            }
        }

        return BuildRequests(isOn, light);
    }

    private List<MerossRequest> BuildRequests(bool? isOn, JsonObject? light)
    {
        var requests = new List<MerossRequest>();
        if (isOn is { } requested)
        {
            if (hasToggleX)
            {
                requests.Add(new MerossRequest(MerossNamespaces.ToggleX, MerossMethods.Set,
                    new JsonObject { [MerossKeys.ToggleX] = new JsonObject { [MerossKeys.Channel] = channel, [MerossKeys.OnOff] = requested ? 1 : 0 } }));
            }
            else
            {
                light ??= new JsonObject { [MerossKeys.Channel] = channel };
                light[MerossKeys.OnOff] = requested ? 1 : 0;
            }
        }

        if (light is not null)
        {
            requests.Add(new MerossRequest(MerossNamespaces.Light, MerossMethods.Set, new JsonObject { [MerossKeys.Light] = light }));
        }

        return requests;
    }

    private int LuminanceFlag() => capacity & MerossCanonicalMaps.LightCapacityLuminance;

    private JsonObject Restate(JsonObject current)
    {
        var mode = (current.Integer(MerossKeys.Capacity) ?? 0)
            & (MerossCanonicalMaps.LightCapacityRgb | MerossCanonicalMaps.LightCapacityTemperature | MerossCanonicalMaps.LightCapacityLuminance);
        var restated = new JsonObject { [MerossKeys.Channel] = channel, [MerossKeys.Capacity] = mode | LuminanceFlag() };
        foreach (var key in (string[])[MerossKeys.Rgb, MerossKeys.Temperature, MerossKeys.Luminance])
        {
            if (current.Integer(key) is { } value)
            {
                restated[key] = value;
            }
        }

        return restated;
    }
}
