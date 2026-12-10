using AwesomeAssertions;
using Xunit;
using System.Text.Json;
using Google.Protobuf;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.ESPHome;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class AdvertisedFeatureStateAndCommandTests
{
    private const string Node = "a0b765000001";

    private static CanonicalDevice? Canonical(IMessage entity, IMessage state)
    {
        var discovered = EspHomeDiscoveryMapper.MapEntityToDevice(entity, Node)!;
        var json = JsonSerializer.Serialize(EspHomeStateValues.From(entity, state), ESPHomeJson.Default.Object);
        return EspHomeStateParser.Parse(discovered, Guid.Empty, discovered.SourceId, "node", json, online: true, lastUpdateUtc: null);
    }

    private static ListEntitiesLightResponse RgbLight() => new()
    {
        Key = 11, ObjectId = "strip", Name = "Strip",
        SupportedColorModes = { ColorMode.Rgb, ColorMode.ColorTemperature },
        MinMireds = 153, MaxMireds = 500,
        Effects = { "Rainbow", "None" },
    };

    [Fact]
    public void A_light_reports_brightness_colour_temperature_colour_and_effect()
    {
        var light = Canonical(RgbLight(), new LightStateResponse
        {
            Key = 11, State = true, Brightness = 0.5f, ColorMode = ColorMode.Rgb,
            Red = 1f, Green = 0f, Blue = 0f, ColorTemperature = 250f, Effect = "Rainbow",
        }).Should().BeOfType<LightDevice>().Subject;

        light.IsOn.Should().BeTrue();
        light.Brightness.Should().Be(50);
        light.ColorTemperature.Should().Be(4000);
        (light.Color!.Red, light.Color.Green, light.Color.Blue).Should().Be(((byte)255, (byte)0, (byte)0));
        light.Effect.Should().Be("Rainbow");
    }

    [Fact]
    public void An_on_off_light_advertises_no_brightness()
    {
        var discovered = EspHomeDiscoveryMapper.MapEntityToDevice(
            new ListEntitiesLightResponse { Key = 12, ObjectId = "relay_light", SupportedColorModes = { ColorMode.OnOff } }, Node);

        discovered.Should().BeOfType<DiscoveredLightDevice>().Which.Brightness.Should().BeNull();
    }

    private static ListEntitiesCoverResponse Blind() => new()
    {
        Key = 21, ObjectId = "blind", Name = "Blind", SupportsPosition = true, SupportsStop = true,
    };

    [Fact]
    public void A_cover_reports_its_position_and_movement()
    {
        var cover = Canonical(Blind(), new CoverStateResponse { Key = 21, Position = 0.3f, CurrentOperation = CoverOperation.IsOpening })
            .Should().BeOfType<CoverDevice>().Subject;

        cover.Position.Should().Be(30);
        cover.State.Should().Be(CoverStateTokens.Opening);
        cover.Moving.Should().BeTrue();
    }

    [Theory]
    [InlineData(CoverStateTokens.Open, true, 1f, false)]
    [InlineData(CoverStateTokens.Close, true, 0f, false)]
    [InlineData(CoverStateTokens.Stop, false, 0f, true)]
    public void A_cover_state_command_becomes_a_cover_command(string token, bool hasPosition, float position, bool stop)
    {
        var request = EspHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", token)), Blind())
            .Should().BeOfType<CoverCommandRequest>().Subject;

        (request.HasPosition, request.Position, request.Stop).Should().Be((hasPosition, position, stop));
    }

    [Fact]
    public void A_cover_position_command_sets_the_native_fraction()
    {
        var request = EspHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Number("cover.position", 40)), Blind())
            .Should().BeOfType<CoverCommandRequest>().Subject;

        request.HasPosition.Should().BeTrue();
        request.Position.Should().BeApproximately(0.4f, 0.0001f);
    }

    private static ListEntitiesCoverResponse GarageDoor() => new()
    {
        Key = 23, ObjectId = "garage", Name = "Garage",
    };

    [Fact]
    public void A_position_command_to_a_cover_that_cannot_position_is_refused()
    {
        var refused = () => EspHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Number("cover.position", 40)), GarageDoor());

        refused.Should().Throw<InvalidOperationException>().WithMessage("*does not support a position*");
    }

    [Fact]
    public void A_stop_command_to_a_cover_that_cannot_stop_is_refused()
    {
        var refused = () => EspHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Enum("cover.state", CoverStateTokens.Stop)), GarageDoor());

        refused.Should().Throw<InvalidOperationException>().WithMessage("*does not support stop*");
    }

    [Fact]
    public void A_preset_the_fan_does_not_list_is_refused()
    {
        var refused = () => EspHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Text("fan.presetMode", "Turbo")), Fan());

        refused.Should().Throw<InvalidOperationException>().WithMessage("*does not list preset*");
    }

    private static ListEntitiesFanResponse Fan() => new()
    {
        Key = 31, ObjectId = "ceiling_fan", Name = "Fan", SupportsSpeed = true, SupportedSpeedCount = 3,
        SupportedPresetModes = { "Breeze" },
    };

    [Fact]
    public void A_fan_reports_its_state_and_preset()
    {
        var fan = Canonical(Fan(), new FanStateResponse { Key = 31, State = true, SpeedLevel = 2, PresetMode = "Breeze" })
            .Should().BeOfType<FanDevice>().Subject;

        fan.IsOn.Should().BeTrue();
        fan.Percent.Should().Be(67);
        fan.PresetMode.Should().Be("Breeze");
    }

    [Fact]
    public void A_fan_without_speed_levels_advertises_and_reports_no_percentage()
    {
        var speedless = new ListEntitiesFanResponse { Key = 32, ObjectId = "vent", Name = "Vent" };

        var fan = Canonical(speedless, new FanStateResponse { Key = 32, State = true, SpeedLevel = 2 })
            .Should().BeOfType<FanDevice>().Subject;
        var refused = () => EspHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 50)), speedless);

        EspHomeDiscoveryMapper.MapEntityToDevice(speedless, Node).Should().BeOfType<DiscoveredFanDevice>()
            .Which.SpeedPercent.Should().BeNull();
        fan.Percent.Should().BeNull();
        refused.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(33, 1)]
    [InlineData(67, 2)]
    [InlineData(100, 3)]
    [InlineData(5, 1)]
    public void A_fan_percentage_command_becomes_the_nearest_speed_level_and_turns_the_fan_on(double percent, int level)
    {
        var request = EspHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", percent)), Fan())
            .Should().BeOfType<FanCommandRequest>().Subject;

        (request.HasSpeedLevel, request.SpeedLevel).Should().Be((true, level));
        (request.HasState, request.State).Should().Be((true, true));
    }

    [Fact]
    public void A_zero_fan_percentage_turns_the_fan_off()
    {
        var request = EspHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 0)), Fan())
            .Should().BeOfType<FanCommandRequest>().Subject;

        (request.HasState, request.State, request.HasSpeedLevel).Should().Be((true, false, false));
    }

    private static ListEntitiesCoverResponse TiltingBlind() => new()
    {
        Key = 22, ObjectId = "venetian", Name = "Venetian", SupportsPosition = true, SupportsTilt = true,
    };

    [Fact]
    public void A_tilting_cover_reports_and_takes_its_tilt_in_percent()
    {
        var cover = Canonical(TiltingBlind(), new CoverStateResponse { Key = 22, Position = 1f, Tilt = 0.25f })
            .Should().BeOfType<CoverDevice>().Subject;
        var request = EspHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Number("cover.tiltPercent", 60)), TiltingBlind())
            .Should().BeOfType<CoverCommandRequest>().Subject;

        EspHomeDiscoveryMapper.MapEntityToDevice(TiltingBlind(), Node).Should().BeOfType<DiscoveredCoverDevice>()
            .Which.TiltPercent.Should().NotBeNull();
        cover.TiltPercent.Should().Be(25);
        request.HasTilt.Should().BeTrue();
        request.Tilt.Should().BeApproximately(0.6f, 0.0001f);
    }

    [Fact]
    public void A_cover_without_tilt_advertises_none_and_refuses_a_tilt_command()
    {
        var refused = () => EspHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Number("cover.tiltPercent", 60)), Blind());

        EspHomeDiscoveryMapper.MapEntityToDevice(Blind(), Node).Should().BeOfType<DiscoveredCoverDevice>()
            .Which.TiltPercent.Should().BeNull();
        refused.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_fan_takes_on_off_and_preset_commands()
    {
        var request = EspHomeCommandTranslator.Translate(new DeviceCommand(DeviceType.Fan,
            [
                DeviceCommandValue.Toggle("fan.isOn", true),
                DeviceCommandValue.Text("fan.presetMode", "Breeze"),
            ]), Fan()).Should().BeOfType<FanCommandRequest>().Subject;

        (request.HasState, request.State).Should().Be((true, true));
        request.HasSpeedLevel.Should().BeFalse();
        (request.HasPresetMode, request.PresetMode).Should().Be((true, "Breeze"));
    }

    private static ListEntitiesClimateResponse TwoPointThermostat() => new()
    {
        Key = 41, ObjectId = "thermostat", Name = "Thermostat", SupportsCurrentTemperature = true,
        SupportsTwoPointTargetTemperature = true,
        SupportedModes = { ClimateMode.Off, ClimateMode.Heat, ClimateMode.Cool },
        VisualMinTemperature = 10, VisualMaxTemperature = 30, VisualTargetTemperatureStep = 0.5f,
    };

    [Fact]
    public void A_thermostat_follows_its_feature_flags_for_current_temperature_and_two_point_setpoints()
    {
        var flagged = new ListEntitiesClimateResponse
        {
            Key = 42, ObjectId = "heat_pump", Name = "Heat pump", FeatureFlags = 1u << 1,
            SupportedModes = { ClimateMode.Off, ClimateMode.HeatCool },
        };

        var discovered = EspHomeDiscoveryMapper.MapEntityToDevice(flagged, Node)
            .Should().BeOfType<DiscoveredClimateDevice>().Subject;
        var climate = Canonical(flagged, new ClimateStateResponse
        {
            Key = 42, Mode = ClimateMode.Off, TargetTemperatureLow = 18f, TargetTemperatureHigh = 25f,
        }).Should().BeOfType<ClimateDevice>().Subject;

        discovered.CurrentTemperature.Should().BeNull();
        discovered.HeatingSetpoint.Should().NotBeNull();
        climate.CurrentTemperature.Should().BeNull("a node without a current-temperature sensor sends 0, not a reading");
        (climate.HeatingSetpoint, climate.CoolingSetpoint).Should().Be((18, 25));
    }

    [Fact]
    public void A_mode_the_thermostat_does_not_list_is_refused()
    {
        var refused = () => EspHomeCommandTranslator.Translate(
            DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Dry)), TwoPointThermostat());

        refused.Should().Throw<InvalidOperationException>().WithMessage("*does not support mode*");
    }

    [Fact]
    public void A_two_point_thermostat_reports_both_setpoints_and_only_its_own_modes()
    {
        var climate = Canonical(TwoPointThermostat(), new ClimateStateResponse
        {
            Key = 41, Mode = ClimateMode.Heat, CurrentTemperature = 21.5f,
            TargetTemperatureLow = 19f, TargetTemperatureHigh = 24f,
        }).Should().BeOfType<ClimateDevice>().Subject;
        var discovered = EspHomeDiscoveryMapper.MapEntityToDevice(TwoPointThermostat(), Node)
            .Should().BeOfType<DiscoveredClimateDevice>().Subject;

        climate.HeatingSetpoint.Should().Be(19);
        climate.CoolingSetpoint.Should().Be(24);
        discovered.TargetTemperature.Should().BeNull();
        discovered.Mode!.AllowedValues.Should().BeEquivalentTo(ClimateModeTokens.SystemOff, ClimateModeTokens.Heat, ClimateModeTokens.Cool);
    }
}
