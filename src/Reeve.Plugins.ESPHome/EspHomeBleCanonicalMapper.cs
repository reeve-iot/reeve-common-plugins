using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.ESPHome;

internal static class EspHomeBleCanonicalMapper
{
    public static DiscoveredSensorDevice ToDiscoveredDevice(
        string bleSourceId, string sourceTopic, string friendlyName, IReadOnlyCollection<string> capabilities)
    {
        bool Has(string capability) => capabilities.Contains(capability);

        DiscoveredNumericFeature? Numeric(string capability, string stateKey, string displayName, string unit) =>
            Has(capability) ? new DiscoveredNumericFeature(stateKey, displayName, false, Unit: unit) : null;

        return new DiscoveredSensorDevice(
            bleSourceId, friendlyName, sourceTopic,
            Temperature: Numeric("Temperature", "temperature", "Temperature", "°C"),
            Humidity: Numeric("Humidity", "humidity", "Humidity", "%"),
            Illuminance: Numeric("Illuminance", "illuminance", "Illuminance", "lx"),
            BatteryLevel: Numeric("Battery", "battery", "Battery", "%"));
    }

    public static DiscoveredSensorDevice KeepAnnouncedSlots(DiscoveredSensorDevice device, TypedDiscoveredDevice? announced) =>
        announced is DiscoveredSensorDevice earlier
            ? device with
            {
                Temperature = device.Temperature ?? earlier.Temperature,
                Humidity = device.Humidity ?? earlier.Humidity,
                Illuminance = device.Illuminance ?? earlier.Illuminance,
                BatteryLevel = device.BatteryLevel ?? earlier.BatteryLevel,
            }
            : device;

    public static string ToRawStateJson(IReadOnlyDictionary<string, object> telemetry) =>
        JsonSerializer.Serialize(telemetry, ESPHomeJson.Default.IReadOnlyDictionaryStringObject);
}
