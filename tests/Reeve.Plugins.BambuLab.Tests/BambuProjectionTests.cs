using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.BambuLab.Canonical;
using Reeve.Plugins.BambuLab.Protocol;

namespace Reeve.Plugins.BambuLab.Tests;

public sealed class BambuProjectionTests
{
    private static readonly BambuLabConfig Config = Fixture.Config();
    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static T State<T>(string fixture, string sourceId)
        where T : CanonicalDevice =>
        BambuProjection.Map(Config, Fixture.Snapshot(fixture), Now).OfType<T>().Single(d => d.SourceId == sourceId);

    private static T Descriptor<T>(string fixture, string sourceId)
        where T : TypedDiscoveredDevice =>
        BambuProjection.Describe(Config, Fixture.Snapshot(fixture)).OfType<T>().Single(d => d.SourceId == sourceId);

    private static string? Unmapped(CanonicalDevice device, string key) =>
        device.UnmappedProperties!.Single(p => p.Key == key).CurrentValue;

    [Fact]
    public void A_printing_printer_is_a_running_appliance()
    {
        var printer = State<ApplianceDevice>("x1c", "bambu:00M00A000000000");

        printer.FriendlyName.Should().Be("Printer");
        printer.Online.Should().BeTrue();
        printer.LastUpdateUtc.Should().Be(Now);
        printer.OperationalState.Should().Be(ApplianceOperationalStateTokens.Running);
        printer.Mode.Should().Be("standard");
        printer.Phase.Should().Be("printing");
        printer.RemainingTime.Should().Be(73 * 60);
        printer.Error.Should().BeNull();
        printer.DeviceClass.Should().BeNull();
        printer.Channels.Should().BeEquivalentTo(
        [
            new ApplianceChannel(0, "Nozzle") { CurrentTemperature = 220, TargetTemperature = 220 },
            new ApplianceChannel(1, "Bed") { CurrentTemperature = 60, TargetTemperature = 60 },
            new ApplianceChannel(2, "Chamber") { CurrentTemperature = 38 },
        ]);
        Unmapped(printer, BambuKeys.PrintStatus).Should().Be("running");
        Unmapped(printer, BambuKeys.Progress).Should().Be("42");
        Unmapped(printer, BambuKeys.CurrentLayer).Should().Be("120");
        Unmapped(printer, BambuKeys.TotalLayers).Should().Be("300");
        Unmapped(printer, BambuKeys.JobName).Should().Be("benchy");
        Unmapped(printer, BambuKeys.WifiSignal).Should().Be("-53");
        Unmapped(printer, BambuKeys.Model).Should().Be("X1C");
        Unmapped(printer, BambuKeys.Firmware).Should().Be("01.08.02.00");
        Unmapped(printer, BambuKeys.NozzleDiameter).Should().Be("0.4");
        Unmapped(printer, BambuKeys.Hms).Should().BeNull();
    }

    [Theory]
    [InlineData("idle", ApplianceOperationalStateTokens.Stopped)]
    [InlineData("finish", ApplianceOperationalStateTokens.Stopped)]
    [InlineData("failed", ApplianceOperationalStateTokens.Stopped)]
    [InlineData("prepare", ApplianceOperationalStateTokens.Running)]
    [InlineData("slicing", ApplianceOperationalStateTokens.Running)]
    [InlineData("init", ApplianceOperationalStateTokens.Running)]
    [InlineData("running", ApplianceOperationalStateTokens.Running)]
    [InlineData("pause", ApplianceOperationalStateTokens.Paused)]
    [InlineData(null, null)]
    public void A_print_status_maps_to_one_operational_state(string? status, string? expected)
    {
        BambuProjection.OperationalState(status).Should().Be(expected);
    }

    [Fact]
    public void A_paused_printer_with_a_fault_reports_its_error_and_health_codes()
    {
        var printer = State<ApplianceDevice>("h2d", "bambu:00M00A000000000");

        printer.OperationalState.Should().Be(ApplianceOperationalStateTokens.Paused);
        printer.Phase.Should().Be("paused_user");
        printer.Error.Should().Be("0700_8006");
        printer.RemainingTime.Should().Be(259200);
        Unmapped(printer, BambuKeys.Hms).Should().Be("HMS_0300_0100_0001_0007");
        printer.Channels!.Select(c => (c.Index, c.Label)).Should().Equal(
            (0, "Right nozzle"), (3, "Left nozzle"), (1, "Bed"), (2, "Chamber"));
    }

    [Fact]
    public void The_printer_descriptor_offers_the_controls_the_printer_takes()
    {
        var printer = Descriptor<DiscoveredApplianceDevice>("x1c", "bambu:00M00A000000000");

        printer.Command!.IsControllable.Should().BeTrue();
        printer.Command.AllowedValues.Should().Equal(
            ApplianceCommandTokens.Pause, ApplianceCommandTokens.Resume, ApplianceCommandTokens.Stop);
        printer.Mode!.IsControllable.Should().BeTrue();
        printer.Mode.AllowedValues.Should().Equal("silent", "standard", "sport", "ludicrous");
        printer.OperationalState!.IsControllable.Should().BeFalse();
        printer.DeviceClass.Should().BeNull();

        var bed = printer.Channels!.Single(c => c.Index == 1);
        var bedTarget = bed.Members!.Single(m => m.Member == "targetTemperature");
        bedTarget.StateKey.Should().Be("appliance.channels[1].targetTemperature");
        bedTarget.IsControllable.Should().BeTrue();
        (bedTarget.MinValue, bedTarget.MaxValue).Should().Be((0, 120));
        bed.Members!.Single(m => m.Member == "currentTemperature").IsControllable.Should().BeFalse();

        var chamber = printer.Channels!.Single(c => c.Index == 2);
        chamber.Members!.Select(m => m.Member).Should().Equal("currentTemperature");
    }

    [Fact]
    public void A_printer_that_wants_signed_commands_is_described_read_only()
    {
        var devices = BambuProjection.Describe(Config, Fixture.Snapshot("h2d"));

        var printer = devices.OfType<DiscoveredApplianceDevice>().Single();
        printer.Command.Should().BeNull();
        printer.Mode!.IsControllable.Should().BeFalse();
        printer.Channels!.SelectMany(c => c.Members!).Should().OnlyContain(m => !m.IsControllable);
        devices.OfType<DiscoveredLightDevice>().Single().State.IsControllable.Should().BeFalse();
        devices.OfType<DiscoveredFanDevice>().Should().OnlyContain(f => !f.State.IsControllable && !f.SpeedPercent!.IsControllable);
    }

    [Fact]
    public void The_light_and_the_fans_are_devices_of_their_own()
    {
        State<LightDevice>("x1c", "bambu:00M00A000000000:chamber-light").IsOn.Should().BeTrue();

        var partCooling = State<FanDevice>("x1c", "bambu:00M00A000000000:fan:part-cooling");
        (partCooling.IsOn, partCooling.Percent).Should().Be((true, 100));
        var chamber = State<FanDevice>("x1c", "bambu:00M00A000000000:fan:chamber");
        (chamber.IsOn, chamber.Percent).Should().Be((false, 0));

        var descriptor = Descriptor<DiscoveredFanDevice>("x1c", "bambu:00M00A000000000:fan:auxiliary");
        descriptor.FriendlyName.Should().Be("Printer auxiliary fan");
        descriptor.SpeedPercent!.Step.Should().Be(10);
    }

    [Fact]
    public void A_filament_system_is_a_climate_sensor_with_its_trays()
    {
        var ams = State<SensorDevice>("x1c", "bambu:00M00A000000000:ams:0");

        ams.FriendlyName.Should().Be("Printer AMS 1");
        ams.Humidity.Should().Be(23);
        ams.Temperature.Should().Be(27.5);
        Unmapped(ams, BambuKeys.HumidityIndex).Should().Be("2");
        Unmapped(ams, BambuKeys.TrayMaterial(1)).Should().Be("PLA");
        Unmapped(ams, BambuKeys.TrayColor(1)).Should().Be("#FFFF00");
        Unmapped(ams, BambuKeys.TrayRemaining(1)).Should().Be("80");
        Unmapped(ams, BambuKeys.TrayMaterial(3)).Should().BeNull();
        Unmapped(ams, BambuKeys.TrayRemaining(2)).Should().BeNull();
    }

    [Fact]
    public void A_filament_system_without_climate_sensors_declares_none()
    {
        var descriptor = Descriptor<DiscoveredSensorDevice>("a1mini", "bambu:00M00A000000000:ams:0");
        var state = State<SensorDevice>("a1mini", "bambu:00M00A000000000:ams:0");

        descriptor.Temperature.Should().BeNull();
        descriptor.Humidity.Should().BeNull();
        state.Temperature.Should().BeNull();
        state.Humidity.Should().BeNull();
    }

    [Fact]
    public void A_drying_unit_is_named_apart_from_the_ordinary_ones()
    {
        Descriptor<DiscoveredSensorDevice>("h2d", "bambu:00M00A000000000:ams:128").FriendlyName.Should().Be("Printer AMS HT 1");
    }

    [Fact]
    public void A_camera_is_declared_only_for_a_printer_that_reports_a_stream()
    {
        BambuProjection.Describe(Config, Fixture.Snapshot("x1c")).OfType<DiscoveredCameraDevice>()
            .Should().ContainSingle().Which.SourceId.Should().Be("bambu:00M00A000000000:camera");
        BambuProjection.Describe(Config, Fixture.Snapshot("a1mini")).OfType<DiscoveredCameraDevice>().Should().BeEmpty();
        BambuProjection.Describe(Config, Fixture.Snapshot("h2d")).OfType<DiscoveredCameraDevice>().Should().BeEmpty();
    }

    [Fact]
    public void Describing_the_same_state_twice_gives_equal_descriptors_and_states()
    {
        var first = BambuProjection.Describe(Config, Fixture.Snapshot("x1c"));
        var second = BambuProjection.Describe(Config, Fixture.Snapshot("x1c"));
        var firstStates = BambuProjection.Map(Config, Fixture.Snapshot("x1c"), Now);
        var secondStates = BambuProjection.Map(Config, Fixture.Snapshot("x1c"), Now);

        first.Zip(second).Should().OnlyContain(pair => DeviceEquality.Same(pair.First, pair.Second));
        firstStates.Zip(secondStates).Should().OnlyContain(pair => DeviceEquality.Same(pair.First, pair.Second));
    }

    [Theory]
    [InlineData("x1c")]
    [InlineData("h2d")]
    public void What_reeve_keeps_holds_no_type_of_the_plugin(string fixture)
    {
        var snapshot = Fixture.Snapshot(fixture);
        var kept = new HashSet<object>(ReferenceEqualityComparer.Instance);

        foreach (var device in BambuProjection.Describe(Config, snapshot).Concat<object>(BambuProjection.Map(Config, snapshot, Now)))
        {
            Collect(device, kept);
        }

        kept.Select(o => o.GetType()).Where(t => t.Assembly == typeof(BambuLabPlugin).Assembly).Should().BeEmpty();
        kept.OfType<Reeve.PluginAbstractions.DiscoveredChannelMember>().Should().NotBeEmpty();
    }

    private static void Collect(object? value, HashSet<object> seen)
    {
        if (value is null or string || value.GetType().IsPrimitive || !seen.Add(value))
        {
            return;
        }

        if (value is System.Collections.IEnumerable items)
        {
            foreach (var item in items)
            {
                Collect(item, seen);
            }

            return;
        }

        if (value.GetType().Namespace?.StartsWith("Reeve", StringComparison.Ordinal) != true)
        {
            return;
        }

        foreach (var property in value.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0))
        {
            Collect(property.GetValue(value), seen);
        }
    }

    [Fact]
    public void A_changed_reading_gives_an_unequal_state_for_that_device_only()
    {
        var before = BambuProjection.Map(Config, Fixture.Snapshot("x1c"), Now);
        var print = Fixture.Print("x1c");
        print["big_fan1_speed"] = "15";
        var after = BambuProjection.Map(Config, BambuReportReader.Read(print, Fixture.Modules("x1c")), Now);

        var changed = before.Zip(after).Where(pair => !DeviceEquality.Same(pair.First, pair.Second)).Select(pair => pair.First.SourceId);

        changed.Should().Equal("bambu:00M00A000000000:fan:auxiliary");
    }
}
