using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Tests;

public sealed class HomeAssistantComparisonTests
{
    private static readonly JsonNode Library =
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "thinqconnect.json")))!;

    private static readonly Dictionary<string, string> ModeOf = new()
    {
        ["cool"] = "cool", ["heat"] = "heat", ["auto"] = "auto", ["air_dry"] = "dry", ["fan"] = "fan_only",
    };

    private static JsonNode Values(string fixture) => Library[fixture]!["values"]!;

    private static double Number(string fixture, string key) => Values(fixture)[key]!["value"]!.GetValue<double>();

    private static string Text(string fixture, string key) => (string)Values(fixture)[key]!["value"]!;

    private static List<string> Texts(JsonNode? list) => [.. list!.AsArray().Select(entry => (string)entry!)];

    [Theory]
    [InlineData("air_conditioner")]
    [InlineData("air_conditioner1")]
    [InlineData("air_conditioner2")]
    public async Task An_air_conditioner_has_the_modes_temperatures_and_range_home_assistant_gives_it(string fixture)
    {
        await using var rig = await Rig.StartedAsync(fixture);
        var expected = Values(fixture)["climate"]!;

        var described = rig.Described<DiscoveredClimateDevice>();
        described.FriendlyName.Should().Be((string)Library[fixture]!["name"]!);
        described.Mode!.AllowedValues.Should().BeEquivalentTo(
            Texts(expected["hvac_modes"]).Where(ModeOf.ContainsKey).Select(mode => ModeOf[mode]).Append("system_off"));
        (described.TargetTemperature!.MinValue, described.TargetTemperature.MaxValue, described.TargetTemperature.Step)
            .Should().Be(((double)expected["min"]!, (double)expected["max"]!, (double)expected["step"]!));

        var state = rig.State<ClimateDevice>();
        state.Mode.Should().Be(ModeOf[(string)expected["hvac_mode"]!]);
        state.CurrentTemperature.Should().Be((double)expected["current"]!);
        state.TargetTemperature.Should().Be((double)expected["target"]!);
        state.CurrentHumidity.Should().Be((double?)expected["humidity"]);
        state.SwingMode.Should().Be((string?)expected["swing"] is { } swing ? swing == "true" ? "on" : "off" : null);
        state.SwingHorizontalMode.Should().Be((string?)expected["swing_horizontal"] is { } across ? across == "true" ? "on" : "off" : null);
    }

    [Theory]
    [InlineData("air_conditioner", "medium")]
    [InlineData("air_conditioner1", "auto")]
    [InlineData("air_conditioner2", "high")]
    public async Task The_fan_speed_is_the_wind_strength_in_reeves_words(string fixture, string expected)
    {
        await using var rig = await Rig.StartedAsync(fixture);

        rig.State<ClimateDevice>().FanMode.Should().Be(expected);
        rig.Described<DiscoveredClimateDevice>().FanMode!.AllowedValues.Should().BeEquivalentTo("auto", "low", "medium", "high");
    }

    [Fact]
    public async Task The_air_quality_readings_of_an_air_conditioner_are_a_sensor_of_their_own()
    {
        await using var rig = await Rig.StartedAsync("air_conditioner");

        var air = rig.State<SensorDevice>(":air");
        (air.Pm1, air.Pm25, air.Pm10).Should().Be(
            (Number("air_conditioner", "pm1"), Number("air_conditioner", "pm2"), Number("air_conditioner", "pm10")));
        Property(rig.State<ClimateDevice>(), "filterInfo.filterLifetime").Should().Be("540");
    }

    [Fact]
    public async Task An_air_purifier_is_on_and_offers_only_what_its_profile_has()
    {
        await using var rig = await Rig.StartedAsync("air_purifier");

        rig.State<AirPurifierDevice>().IsOn.Should().Be(Text("air_purifier", "air_purifier_operation_mode") == "power_on");
        var described = rig.Described<DiscoveredAirPurifierDevice>();
        described.State.IsControllable.Should().BeTrue();
        (described.FanMode, described.PresetMode, described.Pm25).Should().Be((null, null, null));
    }

    [Fact]
    public async Task A_dehumidifier_has_the_humidity_range_and_modes_home_assistant_gives_it()
    {
        await using var rig = await Rig.StartedAsync("dehumidifier");
        var target = Values("dehumidifier")["target_humidity"]!;

        var described = rig.Described<DiscoveredHumidifierDevice>();
        (described.TargetHumidity!.MinValue, described.TargetHumidity.MaxValue, described.TargetHumidity.Step)
            .Should().Be(((double)target["min"]!, (double)target["max"]!, (double)target["step"]!));
        described.Mode!.AllowedValues.Should().Equal(Texts(Values("dehumidifier")["current_job_mode"]!["options"]));

        var state = rig.State<HumidifierDevice>();
        state.IsOn.Should().BeTrue();
        state.DeviceClass.Should().Be("dehumidifier");
        state.CurrentHumidity.Should().Be(Number("dehumidifier", "current_humidity"));
        state.TargetHumidity.Should().Be((int)Number("dehumidifier", "target_humidity"));
        state.Mode.Should().Be(Text("dehumidifier", "current_job_mode"));
    }

    [Fact]
    public async Task A_hood_is_a_fan_at_home_assistants_percentage_and_a_lamp()
    {
        await using var rig = await Rig.StartedAsync("hood");

        var fan = rig.State<FanDevice>();
        (fan.IsOn, fan.Percent).Should().Be((true, 20));
        rig.Described<DiscoveredFanDevice>().SpeedPercent!.Step.Should().Be(20);
        var lamp = rig.State<LightDevice>(":lamp");
        (lamp.IsOn, lamp.Brightness).Should().Be((true, 100));
    }

    [Fact]
    public async Task A_kimchi_refrigerator_reports_a_temperature_or_a_level_per_compartment()
    {
        await using var rig = await Rig.StartedAsync("kimchi_refrigerator");

        var state = rig.State<ApplianceDevice>();
        state.DeviceClass.Should().Be("refrigerator");
        state.Channels!.Select(channel => (channel.Label, channel.TargetTemperature, channel.TemperatureLevel)).Should().Equal(
            ("Top", Number("kimchi_refrigerator", "top_target_temperature"), null),
            ("Middle", null, Text("kimchi_refrigerator", "middle_target_temperature")));
        rig.Described<DiscoveredApplianceDevice>().Channels!.SelectMany(channel => channel.Members!)
            .Select(member => CanonicalPropertyKey.TryParseMember(member.StateKey, out _, out _, out _)).Should().Equal(true, true);
        rig.Described<DiscoveredApplianceDevice>().Channels![1].Members!.Single().AllowedValues
            .Should().Equal(Texts(Values("kimchi_refrigerator")["middle_target_temperature"]!["options"]));
    }

    [Fact]
    public async Task A_refrigerator_has_the_target_temperature_and_range_lgs_library_gives_each_compartment()
    {
        await using var rig = await Rig.StartedAsync("refrigerator");

        var state = rig.State<ApplianceDevice>();
        state.DeviceClass.Should().Be("refrigerator");
        state.Channels!.Select(channel => (channel.Label, channel.TargetTemperature)).Should().Equal(
            ("Fridge", Number("refrigerator", "fridge_target_temperature")),
            ("Freezer", Number("refrigerator", "freezer_target_temperature")));
        rig.Described<DiscoveredApplianceDevice>().Channels!.SelectMany(channel => channel.Members!)
            .Select(member => (member.Member, member.IsControllable, member.MinValue, member.MaxValue, member.Step)).Should().Equal(
                Range("fridge_target_temperature"), Range("freezer_target_temperature"));

        static (string, bool, double?, double?, double?) Range(string key) =>
            ("targetTemperature", true, (double?)Values("refrigerator")[key]!["min"], (double?)Values("refrigerator")[key]!["max"], (double?)Values("refrigerator")[key]!["step"]);
    }

    [Fact]
    public async Task A_refrigerator_reports_its_door_express_functions_and_filters_as_lgs_library_reads_them()
    {
        await using var rig = await Rig.StartedAsync("refrigerator");

        rig.State<SensorDevice>(":door").ContactOpen.Should().Be(Text("refrigerator", "main_door_state") == "open");
        rig.State<SwitchDevice>(":express").Channels.Select(channel => (channel.Label, channel.IsOn)).Should().Equal(
            ("Express mode", Text("refrigerator", "express_mode") == "true"),
            ("Quick freeze", Text("refrigerator", "rapid_freeze") == "true"),
            ("Express cool", Text("refrigerator", "express_fridge") == "true"));
        var state = rig.State<ApplianceDevice>();
        foreach (var (property, key) in new[]
        {
            ("refrigeration.freshAirFilter", "fresh_air_filter"),
            ("refrigeration.freshAirFilterRemainPercent", "fresh_air_filter_remain_percent"),
            ("waterFilterInfo.usedTime", "used_time"),
            ("waterFilterInfo.waterFilterState", "water_filter_state"),
            ("waterFilterInfo.waterFilter1RemainPercent", "water_filter_1_remain_percent"),
            ("ecoFriendly.ecoFriendlyMode", "eco_friendly_mode"),
            ("powerSave.powerSaveEnabled", "power_save_enabled"),
            ("sabbath.sabbathMode", "sabbath_mode"),
        })
        {
            Property(state, property)!.ToLowerInvariant().Should().Be(Values("refrigerator")[key]!["value"]!.ToString(), property);
        }
    }

    [Theory]
    [InlineData("washer", "laundry_washer", "main_")]
    [InlineData("washtower_dryer", "laundry_dryer", "")]
    public async Task A_laundry_appliance_that_is_off_reports_its_phase_and_no_remaining_time(string fixture, string deviceClass, string prefix)
    {
        await using var rig = await Rig.StartedAsync(fixture);

        var state = rig.State<ApplianceDevice>();
        (state.DeviceClass, state.OperationalState, state.IsOn, state.RemainingTime).Should().Be((deviceClass, "stopped", false, null));
        state.Phase.Should().Be(Text(fixture, prefix + "current_state"));
        Property(state, "remoteControlEnable.remoteControlEnabled").Should().Be(Text(fixture, prefix + "remote_control_enabled"));
        rig.Described<DiscoveredApplianceDevice>().Command!.AllowedValues.Should().Equal("start", "stop");
    }

    [Fact]
    public async Task Every_state_of_the_recorded_laundry_profiles_has_an_operational_state()
    {
        foreach (var (fixture, key) in new[] { ("washer", "main_current_state"), ("washtower_dryer", "current_state") })
        {
            await using var rig = await Rig.StartedAsync(fixture);
            foreach (var phase in Texts(Values(fixture)[key]!["options"]))
            {
                await rig.Cloud.ReportAsync(rig.Appliance, new JsonObject { ["runState"] = new JsonObject { ["currentState"] = phase.ToUpperInvariant() } });
                await rig.UntilStateAsync<ApplianceDevice>(state => state.Phase == phase, phase);
                rig.State<ApplianceDevice>().OperationalState.Should().NotBeNull(phase);
            }
        }
    }

    public static TheoryData<string, int, string, string, string> Commands()
    {
        var data = new TheoryData<string, int, string, string, string>();
        void Add(string fixture, int index, DeviceType type, string suffix, DeviceCommandValue value) =>
            data.Add(fixture, index, type.ToString(), suffix, JsonSerializer.Serialize(value));

        Add("air_conditioner", 1, DeviceType.Climate, "", DeviceCommandValue.Enum("climate.mode", "system_off"));
        Add("air_conditioner", 2, DeviceType.Climate, "", DeviceCommandValue.Enum("climate.mode", "cool"));
        Add("air_conditioner", 3, DeviceType.Climate, "", DeviceCommandValue.Enum("climate.mode", "dry"));
        Add("air_conditioner", 4, DeviceType.Climate, "", DeviceCommandValue.Number("climate.targetTemperature", 21));
        Add("air_conditioner", 5, DeviceType.Climate, "", DeviceCommandValue.Enum("climate.fanMode", "low"));
        Add("air_conditioner", 6, DeviceType.Climate, "", DeviceCommandValue.Enum("climate.fanMode", "auto"));
        Add("air_conditioner", 7, DeviceType.Climate, "", DeviceCommandValue.Enum("climate.swingMode", "on"));
        Add("air_conditioner", 8, DeviceType.Climate, "", DeviceCommandValue.Enum("climate.swingHorizontalMode", "on"));
        Add("air_conditioner1", 0, DeviceType.Climate, "", DeviceCommandValue.Enum("climate.mode", "fan_only"));
        Add("air_conditioner1", 1, DeviceType.Climate, "", DeviceCommandValue.Number("climate.targetTemperature", 30));
        Add("air_purifier", 0, DeviceType.AirPurifier, "", DeviceCommandValue.Toggle("airpurifier.isOn", false));
        Add("dehumidifier", 0, DeviceType.Humidifier, "", DeviceCommandValue.Toggle("humidifier.isOn", false));
        Add("dehumidifier", 1, DeviceType.Humidifier, "", DeviceCommandValue.Number("humidifier.targetHumidity", 60));
        Add("dehumidifier", 2, DeviceType.Humidifier, "", DeviceCommandValue.OpenEnum("humidifier.mode", "quiet_humidity"));
        Add("hood", 0, DeviceType.Fan, "", DeviceCommandValue.Number("fan.percent", 60));
        Add("hood", 1, DeviceType.Fan, "", DeviceCommandValue.Toggle("fan.isOn", false));
        Add("hood", 2, DeviceType.Light, ":lamp", DeviceCommandValue.Number("light.brightness", 50));
        Add("refrigerator", 0, DeviceType.Appliance, "", DeviceCommandValue.Number("appliance.channels[1].targetTemperature", 3));
        Add("refrigerator", 1, DeviceType.Appliance, "", DeviceCommandValue.Number("appliance.channels[2].targetTemperature", -20));
        Add("refrigerator", 2, DeviceType.Switch, ":express", DeviceCommandValue.Toggle("switch.channels[1].isOn", false));
        Add("refrigerator", 3, DeviceType.Switch, ":express", DeviceCommandValue.Toggle("switch.channels[2].isOn", true));
        Add("refrigerator", 4, DeviceType.Switch, ":express", DeviceCommandValue.Toggle("switch.channels[3].isOn", true));
        Add("washer", 0, DeviceType.Appliance, "", DeviceCommandValue.Enum("appliance.command", "start"));
        Add("washer", 1, DeviceType.Appliance, "", DeviceCommandValue.Enum("appliance.command", "stop"));
        Add("washer", 2, DeviceType.Appliance, "", DeviceCommandValue.Toggle("appliance.isOn", true));
        Add("washtower_dryer", 0, DeviceType.Appliance, "", DeviceCommandValue.Enum("appliance.command", "start"));
        Add("washtower_dryer", 1, DeviceType.Appliance, "", DeviceCommandValue.Toggle("appliance.isOn", false));
        return data;
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public async Task A_command_sends_what_lgs_own_library_sends(string fixture, int index, string type, string suffix, string value)
    {
        await using var rig = await Rig.StartedAsync(fixture);

        await rig.SendAsync(Enum.Parse<DeviceType>(type), suffix, JsonSerializer.Deserialize<DeviceCommandValue>(value)!);

        var expected = Library[fixture]!["commands"]![index]!["sent"]!.AsArray().Single();
        JsonNode.DeepEquals(rig.Cloud.Controls().Single(), expected).Should().BeTrue(
            "the library sent {0} and the plugin {1}", expected!.ToJsonString(), rig.Cloud.Controls().Single().ToJsonString());
    }

    internal static string? Property(CanonicalDevice device, string key) =>
        device.UnmappedProperties!.Single(property => property.Key == key).CurrentValue;
}
