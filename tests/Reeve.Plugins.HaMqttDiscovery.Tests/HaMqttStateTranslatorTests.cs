using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class HaMqttStateTranslatorTests
{
    [Fact]
    public void Climate_reports_off_as_canonical_system_off()
    {
        var discovered = Map("climate", "ac1",
            """
            {
              "name": "AC",
              "mode_state_topic": "home/ac/mode",
              "mode_command_topic": "home/ac/set/mode",
              "modes": ["off", "cool", "heat", "auto"],
              "unique_id": "climate_ac_state_1"
            }
            """);

        var canonical = HaMqttStateParser.Parse(
            discovered, Guid.NewGuid(), "climate_ac_state_1", "AC",
            """{ "system_mode": "off" }""", online: true, lastUpdateUtc: null);

        canonical.Should().BeOfType<ClimateDevice>()
            .Which.Mode.Should().Be(ClimateModeTokens.SystemOff,
                "HA's reported `off` mode normalises to the canonical `system_off` token");
    }

    [Fact]
    public void Climate_reports_heat_as_canonical_heat()
    {
        var discovered = Map("climate", "ac1",
            """
            {
              "name": "AC",
              "mode_state_topic": "home/ac/mode",
              "modes": ["off", "cool", "heat", "auto"],
              "unique_id": "climate_ac_state_2"
            }
            """);

        var canonical = HaMqttStateParser.Parse(
            discovered, Guid.NewGuid(), "climate_ac_state_2", "AC",
            """{ "system_mode": "heat" }""", online: true, lastUpdateUtc: null);

        canonical.Should().BeOfType<ClimateDevice>().Which.Mode.Should().Be(ClimateModeTokens.Heat);
    }

    [Fact]
    public void Lock_reports_HA_reported_state_string_as_canonical_locked()
    {
        var discovered = Map("lock", "lock1",
            """
            {
              "name": "Front Door Lock",
              "command_topic": "home/lock/set",
              "state_topic": "home/lock/state",
              "payload_lock": "LOCK",
              "payload_unlock": "UNLOCK",
              "unique_id": "lock_state_1"
            }
            """);

        var canonical = HaMqttStateParser.Parse(
            discovered, Guid.NewGuid(), "lock_state_1", "Front Door Lock",
            """{ "lock_state": "LOCKED" }""", online: true, lastUpdateUtc: null);

        canonical.Should().BeOfType<LockDevice>()
            .Which.LockState.Should().Be(LockStateTokens.Locked,
                "HA's reported LOCKED string normalises to the canonical `locked` token");
    }

    [Fact]
    public void Cover_reports_open_state_string_as_canonical_open()
    {
        var discovered = Map("cover", "blind1",
            """
            {
              "name": "Blinds",
              "command_topic": "home/blind/set",
              "position_topic": "home/blind/position",
              "state_topic": "home/blind/state",
              "payload_open": "OPEN",
              "payload_close": "CLOSE",
              "unique_id": "cover_state_1"
            }
            """);

        var canonical = HaMqttStateParser.Parse(
            discovered, Guid.NewGuid(), "cover_state_1", "Blinds",
            """{ "state": "open" }""", online: true, lastUpdateUtc: null);

        canonical.Should().BeOfType<CoverDevice>()
            .Which.State.Should().Be(CoverStateTokens.Open,
                "HA's reported `open` state normalises to the canonical `open` token");
    }

    [Fact]
    public void Sensor_reports_millivolt_battery_as_canonical_volts()
    {
        var discovered = Map("sensor", "batt1",
            """
            {
              "name": "Battery Voltage",
              "state_topic": "home/sensor/batt",
              "device_class": "voltage",
              "unit_of_measurement": "mV",
              "unique_id": "sensor_batt_voltage_1"
            }
            """);

        var canonical = HaMqttStateParser.Parse(
            discovered, Guid.NewGuid(), "sensor_batt_voltage_1", "Battery Voltage",
            """{ "voltage": 2500 }""", online: true, lastUpdateUtc: null);

        canonical.Should().BeOfType<SensorDevice>()
            .Which.Voltage.Should().BeApproximately(2.5, 1e-9,
                "a voltage declared in mV is divided by 1000 to reach the canonical volt");
    }

    [Fact]
    public void Sensor_reports_volt_mains_reading_unchanged()
    {
        var discovered = Map("sensor", "mains1",
            """
            {
              "name": "Mains Voltage",
              "state_topic": "home/sensor/mains",
              "device_class": "voltage",
              "unit_of_measurement": "V",
              "unique_id": "sensor_mains_voltage_1"
            }
            """);

        var canonical = HaMqttStateParser.Parse(
            discovered, Guid.NewGuid(), "sensor_mains_voltage_1", "Mains Voltage",
            """{ "voltage": 230 }""", online: true, lastUpdateUtc: null);

        canonical.Should().BeOfType<SensorDevice>()
            .Which.Voltage.Should().Be(230, "a voltage already declared in V is canonical");
    }

    private static TypedDiscoveredDevice Map(string componentType, string objectId, string json)
    {
        var config = HaComponentConfig.Parse(componentType, "", objectId, json);
        config.Should().NotBeNull("the discovery config must parse (real path)");
        return HaDeviceMapper.Map(config!.DeviceSourceId!, config.DeviceName ?? config.Name ?? "Device", "topic", new[] { config });
    }
}
