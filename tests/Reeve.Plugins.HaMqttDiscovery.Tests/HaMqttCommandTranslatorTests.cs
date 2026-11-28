using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class HaMqttCommandTranslatorTests
{

    [Fact]
    public void Lock_locked_publishes_device_configured_payload_lock_not_canonical_token()
    {
        var (discovered, routes) = Build("lock", "lock1",
            """
            {
              "name": "Front Door Lock",
              "command_topic": "home/lock/set",
              "state_topic": "home/lock/state",
              "payload_lock": "LOCK_IT",
              "payload_unlock": "UNLOCK_IT",
              "unique_id": "lock_front_1"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle()
            .Which.Should().Be(new HaMqttCommand("home/lock/set", "LOCK_IT"),
                "canonical `locked` → the device's configured payload_lock (from the command route), never the canonical token");
    }

    [Fact]
    public void Lock_unlocked_publishes_device_configured_payload_unlock()
    {
        var (discovered, routes) = Build("lock", "lock1",
            """
            {
              "name": "Front Door Lock",
              "command_topic": "home/lock/set",
              "state_topic": "home/lock/state",
              "payload_lock": "LOCK_IT",
              "payload_unlock": "UNLOCK_IT",
              "unique_id": "lock_front_2"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Unlocked));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle()
            .Which.Should().Be(new HaMqttCommand("home/lock/set", "UNLOCK_IT"),
                "canonical `unlocked` → the device's configured payload_unlock");
    }

    [Fact]
    public void Lock_default_payloads_publish_HA_defaults_LOCK_UNLOCK()
    {
        var (discovered, routes) = Build("lock", "lock1",
            """
            {
              "name": "Plain Lock",
              "command_topic": "home/lock/set",
              "state_topic": "home/lock/state",
              "unique_id": "lock_plain_1"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle().Which.Should().Be(new HaMqttCommand("home/lock/set", "LOCK"));
    }

    [Fact]
    public void Lock_jammed_throws_no_fabricated_wire()
    {
        var (discovered, routes) = Build("lock", "lock1",
            """
            {
              "name": "Front Door Lock",
              "command_topic": "home/lock/set",
              "state_topic": "home/lock/state",
              "payload_lock": "LOCK_IT",
              "payload_unlock": "UNLOCK_IT",
              "unique_id": "lock_front_3"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Jammed));

        var act = () => HaMqttCommandTranslator.Translate(command, discovered, routes);

        act.Should().Throw<FormatException>(
            "a reported-only canonical token must surface, not silently produce a fabricated wire value");
    }


    [Fact]
    public void Cover_open_publishes_device_configured_payload_open_not_canonical_token()
    {
        var (discovered, routes) = Build("cover", "blind1",
            """
            {
              "name": "Blinds",
              "command_topic": "home/blind/set",
              "position_topic": "home/blind/position",
              "set_position_topic": "home/blind/set_position",
              "payload_open": "shutter_up",
              "payload_close": "shutter_down",
              "payload_stop": "halt",
              "unique_id": "cover_blind_1"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Open));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle()
            .Which.Should().Be(new HaMqttCommand("home/blind/set", "shutter_up"),
                "canonical `open` → the device's configured payload_open, never the canonical token `open`");
    }

    [Fact]
    public void Cover_close_publishes_device_configured_payload_close()
    {
        var (discovered, routes) = Build("cover", "blind1",
            """
            {
              "name": "Blinds",
              "command_topic": "home/blind/set",
              "position_topic": "home/blind/position",
              "set_position_topic": "home/blind/set_position",
              "payload_open": "shutter_up",
              "payload_close": "shutter_down",
              "payload_stop": "halt",
              "unique_id": "cover_blind_2"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Close));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle()
            .Which.Should().Be(new HaMqttCommand("home/blind/set", "shutter_down"),
                "canonical `close` → the device's configured payload_close");
    }

    [Fact]
    public void Cover_stop_publishes_device_configured_payload_stop_not_HA_default()
    {
        var (discovered, routes) = Build("cover", "blind1",
            """
            {
              "name": "Blinds",
              "command_topic": "home/blind/set",
              "position_topic": "home/blind/position",
              "set_position_topic": "home/blind/set_position",
              "payload_open": "shutter_up",
              "payload_close": "shutter_down",
              "payload_stop": "halt",
              "unique_id": "cover_blind_stop_1"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Stop));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle()
            .Which.Should().Be(new HaMqttCommand("home/blind/set", "halt"),
                "canonical `stop` → the device's configured payload_stop (from the command route), not the HA default STOP");
    }

    [Fact]
    public void Cover_stop_default_payload_publishes_HA_default_STOP()
    {
        var (discovered, routes) = Build("cover", "blind1",
            """
            {
              "name": "Plain Blinds",
              "command_topic": "home/blind/set",
              "position_topic": "home/blind/position",
              "unique_id": "cover_blind_stop_2"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Stop));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle().Which.Should().Be(new HaMqttCommand("home/blind/set", "STOP"),
            "a cover declaring no payload_stop falls back to the HA default STOP");
    }

    [Fact]
    public void Cover_position_is_percent_identity_to_set_position_topic()
    {
        var (discovered, routes) = Build("cover", "blind1",
            """
            {
              "name": "Blinds",
              "command_topic": "home/blind/set",
              "position_topic": "home/blind/position",
              "set_position_topic": "home/blind/set_position",
              "unique_id": "cover_blind_3"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Number("cover.position", 25.0));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().Contain(new HaMqttCommand("home/blind/set_position", "25"),
            "cover position is the same percent scale on both sides (clamped 0–100)");
    }


    [Fact]
    public void Climate_system_off_publishes_device_off_mode_string_not_thrown()
    {
        var (discovered, routes) = Build("climate", "ac1",
            """
            {
              "name": "AC",
              "mode_state_topic": "home/ac/mode",
              "mode_command_topic": "home/ac/set/mode",
              "modes": ["off", "cool", "heat", "auto"],
              "temperature_state_topic": "home/ac/target",
              "temperature_command_topic": "home/ac/set/target",
              "unique_id": "climate_ac_1"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.SystemOff));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle()
            .Which.Should().Be(new HaMqttCommand("home/ac/set/mode", "off"),
                "canonical `system_off` → the device's HA `off` mode string (the inverse of the parser's off→system_off)");
    }

    [Theory]
    [InlineData(ClimateModeTokens.Heat, "heat")]
    [InlineData(ClimateModeTokens.Cool, "cool")]
    [InlineData(ClimateModeTokens.Auto, "auto")]
    public void Climate_mode_maps_each_declared_mode_to_its_HA_string(string canonical, string expectedWire)
    {
        var (discovered, routes) = Build("climate", "ac1",
            """
            {
              "name": "AC",
              "mode_state_topic": "home/ac/mode",
              "mode_command_topic": "home/ac/set/mode",
              "modes": ["off", "cool", "heat", "auto"],
              "unique_id": "climate_ac_2"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", canonical));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle().Which.Should().Be(new HaMqttCommand("home/ac/set/mode", expectedWire));
    }

    [Fact]
    public void Climate_undeclared_mode_throws_no_fabricated_wire()
    {
        var (discovered, routes) = Build("climate", "ac1",
            """
            {
              "name": "AC",
              "mode_state_topic": "home/ac/mode",
              "mode_command_topic": "home/ac/set/mode",
              "modes": ["off", "heat"],
              "unique_id": "climate_ac_3"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Cool));

        var act = () => HaMqttCommandTranslator.Translate(command, discovered, routes);

        act.Should().Throw<FormatException>(
            "a canonical mode the device did not declare in its `modes` has no command form for it");
    }

    [Fact]
    public void Climate_targetTemperature_is_celsius_identity()
    {
        var (discovered, routes) = Build("climate", "ac1",
            """
            {
              "name": "AC",
              "mode_command_topic": "home/ac/set/mode",
              "modes": ["off", "heat"],
              "temperature_command_topic": "home/ac/set/target",
              "unique_id": "climate_ac_4"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 21.5));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().Contain(new HaMqttCommand("home/ac/set/target", "21.5"),
            "target temperature is °C on both sides (identity)");
    }


    [Fact]
    public void Light_isOn_true_publishes_route_payload_on()
    {
        var (discovered, routes) = Build("light", "lamp1",
            """
            {
              "name": "Lamp",
              "command_topic": "home/lamp/set",
              "state_topic": "home/lamp/state",
              "unique_id": "light_lamp_1"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle().Which.Should().Be(new HaMqttCommand("home/lamp/set", "ON"));
    }

    [Fact]
    public void Light_isOn_true_publishes_device_configured_payload_on_not_HA_default()
    {
        var (discovered, routes) = Build("light", "lamp1",
            """
            {
              "name": "Lamp",
              "command_topic": "home/lamp/set",
              "state_topic": "home/lamp/state",
              "payload_on": "LIGHT_ON",
              "payload_off": "LIGHT_OFF",
              "unique_id": "light_lamp_custom_on"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle()
            .Which.Should().Be(new HaMqttCommand("home/lamp/set", "LIGHT_ON"),
                "light.isOn=true → the device's configured payload_on from the command route, never the HA default ON");
    }

    [Fact]
    public void Light_isOn_false_publishes_device_configured_payload_off_not_HA_default()
    {
        var (discovered, routes) = Build("light", "lamp1",
            """
            {
              "name": "Lamp",
              "command_topic": "home/lamp/set",
              "state_topic": "home/lamp/state",
              "payload_on": "LIGHT_ON",
              "payload_off": "LIGHT_OFF",
              "unique_id": "light_lamp_custom_off"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", false));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle()
            .Which.Should().Be(new HaMqttCommand("home/lamp/set", "LIGHT_OFF"),
                "light.isOn=false → the device's configured payload_off from the command route, never the HA default OFF");
    }


    [Fact]
    public void Fan_isOn_true_publishes_device_configured_payload_on_not_HA_default()
    {
        var (discovered, routes) = Build("fan", "fan1",
            """
            {
              "name": "Ceiling Fan",
              "command_topic": "home/fan/set",
              "state_topic": "home/fan/state",
              "payload_on": "FAN_ON",
              "payload_off": "FAN_OFF",
              "unique_id": "fan_ceiling_custom_on"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Toggle("fan.isOn", true));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle()
            .Which.Should().Be(new HaMqttCommand("home/fan/set", "FAN_ON"),
                "fan.isOn=true → the device's configured payload_on from the command route, never the HA default ON");
    }

    [Fact]
    public void Fan_isOn_false_publishes_device_configured_payload_off_not_HA_default()
    {
        var (discovered, routes) = Build("fan", "fan1",
            """
            {
              "name": "Ceiling Fan",
              "command_topic": "home/fan/set",
              "state_topic": "home/fan/state",
              "payload_on": "FAN_ON",
              "payload_off": "FAN_OFF",
              "unique_id": "fan_ceiling_custom_off"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Toggle("fan.isOn", false));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle()
            .Which.Should().Be(new HaMqttCommand("home/fan/set", "FAN_OFF"),
                "fan.isOn=false → the device's configured payload_off from the command route, never the HA default OFF");
    }

    [Fact]
    public void Fan_isOn_default_payloads_publish_HA_defaults_ON_OFF()
    {
        var (discovered, routes) = Build("fan", "fan1",
            """
            {
              "name": "Plain Fan",
              "command_topic": "home/fan/set",
              "state_topic": "home/fan/state",
              "unique_id": "fan_plain_1"
            }
            """);
        var command = DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Toggle("fan.isOn", true));

        var commands = HaMqttCommandTranslator.Translate(command, discovered, routes);

        commands.Should().ContainSingle().Which.Should().Be(new HaMqttCommand("home/fan/set", "ON"),
            "a fan declaring no payload_on falls back to the HA default ON");
    }

    private static (TypedDiscoveredDevice Discovered, IReadOnlyDictionary<string, HaCommandRoute> Routes) Build(
        string componentType, string objectId, string json)
    {
        var config = HaComponentConfig.Parse(componentType, "", objectId, json);
        config.Should().NotBeNull("the discovery config must parse (real path)");

        var registry = new HaDeviceRegistry();
        var result = registry.AddOrUpdate(config!);
        result.Should().NotBeNull();

        registry.TryGetCommandRoutes(result!.DeviceSourceId, out var registryRoutes).Should().BeTrue();
        var routes = registryRoutes!.ToDictionary(
            kvp => kvp.Key,
            kvp => kvp.Value,
            StringComparer.OrdinalIgnoreCase);

        return (result.DiscoveredDevice, routes);
    }
}
