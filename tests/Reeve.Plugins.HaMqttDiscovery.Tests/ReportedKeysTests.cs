using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class ReportedKeysTests
{
    [Fact]
    public void A_message_reports_the_canonical_key_of_the_state_key_it_carried()
    {
        var canonical = HaMqttStateParser.Parse(
            Meter(), Guid.NewGuid(), "meter", "Meter",
            """{ "energy": 5, "power": 120 }""", online: true, lastUpdateUtc: null,
            reportedStateKeys: StateKeys("energy"));

        canonical!.ReportedKeys.Should().BeEquivalentTo(["sensor.energy"],
            "the message carried the energy topic; power came out of the accumulated cache");
    }

    [Fact]
    public void A_message_reports_every_canonical_key_it_carried()
    {
        var canonical = HaMqttStateParser.Parse(
            Meter(), Guid.NewGuid(), "meter", "Meter",
            """{ "energy": 5, "power": 120 }""", online: true, lastUpdateUtc: null,
            reportedStateKeys: StateKeys("energy", "power"));

        canonical!.ReportedKeys.Should().BeEquivalentTo(["sensor.energy", "sensor.power"]);
    }

    [Fact]
    public void A_state_key_outside_this_device_s_capabilities_names_no_series()
    {
        var canonical = HaMqttStateParser.Parse(
            Meter(), Guid.NewGuid(), "meter", "Meter",
            """{ "energy": 5, "linkquality": 60 }""", online: true, lastUpdateUtc: null,
            reportedStateKeys: StateKeys("linkquality"));

        canonical!.ReportedKeys.Should().BeEmpty();
    }

    [Fact]
    public void A_caller_that_says_nothing_about_the_message_leaves_the_keys_unknown()
    {
        var canonical = HaMqttStateParser.Parse(
            Meter(), Guid.NewGuid(), "meter", "Meter",
            """{ "energy": 5 }""", online: true, lastUpdateUtc: null);

        canonical!.ReportedKeys.Should().BeNull(
            "null is unknown, which keeps every series change-only rather than claiming a reading was fresh");
    }

    [Fact]
    public void A_message_that_carried_nothing_reports_no_keys()
    {
        var canonical = HaMqttStateParser.Parse(
            Meter(), Guid.NewGuid(), "meter", "Meter",
            """{ "energy": 5 }""", online: true, lastUpdateUtc: null,
            reportedStateKeys: StateKeys());

        canonical!.ReportedKeys.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void An_outlet_reports_the_canonical_key_of_its_own_power_series()
    {
        var plug = HaDeviceMapper.Map("plug", "Plug", "topic",
        [
            Config("switch", "plug", """
                {"name":"Plug","command_topic":"home/plug/set","state_topic":"home/plug/state",
                 "device_class":"outlet","unique_id":"plug_sw","device":{"identifiers":["plug"],"name":"Plug"}}
                """),
            Config("sensor", "energy", """
                {"name":"Energy","state_topic":"home/plug/energy","device_class":"energy","unit_of_measurement":"Wh",
                 "unique_id":"plug_energy","device":{"identifiers":["plug"],"name":"Plug"}}
                """),
        ]);
        plug.Should().BeOfType<DiscoveredOutletDevice>("an HA switch with the outlet device class carries a meter");

        var canonical = HaMqttStateParser.Parse(
            plug, Guid.NewGuid(), "plug", "Plug",
            """{ "state": "ON", "energy": 5 }""", online: true, lastUpdateUtc: null,
            reportedStateKeys: StateKeys("energy"));

        canonical!.ReportedKeys.Should().BeEquivalentTo(["outlet.power.energy"],
            "an outlet's meter keys live under its own capability prefix, not the sensor one");
    }

    private static TypedDiscoveredDevice Meter() =>
        HaDeviceMapper.Map("meter", "Meter", "topic",
        [
            Config("sensor", "energy", """
                {"name":"Energy","state_topic":"home/meter/energy","device_class":"energy","unit_of_measurement":"Wh",
                 "unique_id":"meter_energy","device":{"identifiers":["meter"],"name":"Meter"}}
                """),
            Config("sensor", "power", """
                {"name":"Power","state_topic":"home/meter/power","device_class":"power","unit_of_measurement":"W",
                 "unique_id":"meter_power","device":{"identifiers":["meter"],"name":"Meter"}}
                """),
        ]);

    private static HaComponentConfig Config(string componentType, string objectId, string json)
    {
        var config = HaComponentConfig.Parse(componentType, "", objectId, json);
        config.Should().NotBeNull("the discovery config must parse (real path)");
        return config!;
    }

    private static IReadOnlySet<string> StateKeys(params string[] keys) =>
        new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
}
