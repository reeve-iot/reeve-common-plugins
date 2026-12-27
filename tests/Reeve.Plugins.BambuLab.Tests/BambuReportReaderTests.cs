using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Plugins.BambuLab.Protocol;

namespace Reeve.Plugins.BambuLab.Tests;

public sealed class BambuReportReaderTests
{
    [Fact]
    public void An_x1_carbon_report_is_read_in_full()
    {
        var snapshot = Fixture.Snapshot("x1c");

        snapshot.Ready.Should().BeTrue();
        snapshot.Model.Should().Be("X1C");
        snapshot.Firmware.Should().Be("01.08.02.00");
        snapshot.PrintStatus.Should().Be("running");
        snapshot.Stage.Should().Be("printing");
        snapshot.Progress.Should().Be(42);
        snapshot.RemainingMinutes.Should().Be(73);
        snapshot.CurrentLayer.Should().Be(120);
        snapshot.TotalLayers.Should().Be(300);
        snapshot.JobName.Should().Be("benchy");
        snapshot.SpeedLevel.Should().Be(2);
        snapshot.PrintError.Should().BeNull();
        snapshot.WifiSignal.Should().Be(-53);
        snapshot.NozzleDiameter.Should().Be(0.4);
        snapshot.SignatureRequired.Should().BeFalse();
        snapshot.ChamberLight.Should().BeTrue();
        snapshot.CameraUrl.Should().Be(new Uri("rtsps://192.0.2.10:322/streaming/live/1"));
        snapshot.Zones.Should().BeEquivalentTo(
        [
            new TemperatureZone(BambuReportReader.NozzleChannel, "Nozzle", 220, 220, "M104", 300),
            new TemperatureZone(BambuReportReader.BedChannel, "Bed", 60, 60, "M140", 120),
            new TemperatureZone(BambuReportReader.ChamberChannel, "Chamber", 38, null, null, 0),
        ]);
        snapshot.Fans.Should().BeEquivalentTo(
        [
            new FanReading(BambuFan.PartCooling, 100),
            new FanReading(BambuFan.Auxiliary, 40),
            new FanReading(BambuFan.Chamber, 0),
        ]);
    }

    [Fact]
    public void A_filament_system_reports_its_climate_and_trays()
    {
        var ams = Fixture.Snapshot("x1c").Ams.Single();

        ams.Id.Should().Be(0);
        ams.Humidity.Should().Be(23);
        ams.HumidityIndex.Should().Be(2);
        ams.Temperature.Should().Be(27.5);
        ams.Trays.Should().BeEquivalentTo(
        [
            new TrayReading(1, "PLA", "#FFFF00", 80),
            new TrayReading(2, "PETG", "#000000", null),
            new TrayReading(3, null, null, null),
            new TrayReading(4, "ABS", "#C12E1F", 15),
        ]);
    }

    [Fact]
    public void An_a1_mini_has_neither_enclosure_fans_nor_a_chamber_sensor_nor_a_stream()
    {
        var snapshot = Fixture.Snapshot("a1mini");

        snapshot.Model.Should().Be("A1 mini");
        snapshot.Fans.Select(f => f.Fan).Should().Equal(BambuFan.PartCooling);
        snapshot.Zones.Select(z => z.Channel).Should().Equal(BambuReportReader.NozzleChannel, BambuReportReader.BedChannel);
        snapshot.CameraUrl.Should().BeNull();
        snapshot.SignatureRequired.Should().BeTrue();
        snapshot.Stage.Should().BeNull();
    }

    [Fact]
    public void A_filament_system_without_climate_sensors_reports_none()
    {
        var ams = Fixture.Snapshot("a1mini").Ams.Single();

        ams.Temperature.Should().BeNull();
        ams.Humidity.Should().BeNull();
        ams.HumidityIndex.Should().Be(1);
    }

    [Fact]
    public void A_dual_nozzle_printer_reports_packed_temperatures_and_duct_fans()
    {
        var snapshot = Fixture.Snapshot("h2d");

        snapshot.Model.Should().Be("H2D");
        snapshot.Zones.Should().BeEquivalentTo(
        [
            new TemperatureZone(BambuReportReader.NozzleChannel, "Right nozzle", 220, 220, null, 300),
            new TemperatureZone(BambuReportReader.LeftNozzleChannel, "Left nozzle", 159, 88, null, 300),
            new TemperatureZone(BambuReportReader.BedChannel, "Bed", 100, 100, "M140", 120),
            new TemperatureZone(BambuReportReader.ChamberChannel, "Chamber", 43, 40, null, 0),
        ]);
        snapshot.Fans.Should().BeEquivalentTo(
        [
            new FanReading(BambuFan.PartCooling, 70),
            new FanReading(BambuFan.Auxiliary, 30),
            new FanReading(BambuFan.Chamber, 0),
        ]);
        snapshot.PrintStatus.Should().Be("pause");
        snapshot.Stage.Should().Be("paused_user");
        snapshot.PrintError.Should().Be("0700_8006");
        snapshot.Hms.Should().Equal("HMS_0300_0100_0001_0007");
        snapshot.SignatureRequired.Should().BeTrue();
        snapshot.ChamberLight.Should().BeTrue();
        snapshot.HasSecondChamberLight.Should().BeTrue();
        snapshot.CameraUrl.Should().BeNull();
        snapshot.Ams.Select(a => a.Id).Should().Equal(0, 128);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 10)]
    [InlineData(2, 20)]
    [InlineData(3, 20)]
    [InlineData(8, 60)]
    [InlineData(15, 100)]
    public void A_fan_step_is_reported_as_the_ten_percent_setting_it_serves(int raw, int percent)
    {
        BambuReportReader.LegacyFanPercent(raw).Should().Be(percent);
    }

    [Fact]
    public void The_model_is_the_printers_product_and_not_an_accessorys()
    {
        var modules = JsonNode.Parse(
            """
            [
              { "name": "ext_fan", "product_name": "Bambu Lab External Exhaust Fan", "hw_ver": "FAN01" },
              { "name": "n3f/0", "product_name": "AMS 2 Pro (1)", "hw_ver": "N3F05" },
              { "name": "ota", "product_name": "Bambu Lab X2D", "sw_ver": "01.01.00.00", "hw_ver": "OTA" }
            ]
            """)!.AsArray();

        BambuModels.Detect(modules).Should().Be("X2D");
    }

    [Theory]
    [InlineData("Bambu Lab X1-Carbon", "AP05", null, "X1C")]
    [InlineData("", "AP02", "", "X1E")]
    [InlineData("", "AP04", "C11", "P1P")]
    [InlineData("", "AP04", "C12", "P1S")]
    [InlineData("", "AP05", "N2S", "A1")]
    [InlineData("", "AP07", "N1", "A1 mini")]
    [InlineData("", "AP09", "Z9", null)]
    public void A_printer_without_a_known_product_name_is_told_by_its_board(
        string product, string hardware, string? project, string? expected)
    {
        var board = new JsonObject { ["name"] = "esp32", ["product_name"] = product, ["hw_ver"] = hardware };
        if (project is not null)
        {
            board["project_name"] = project;
        }

        BambuModels.Detect(new JsonArray(board)).Should().Be(expected);
    }

    [Fact]
    public void A_report_without_a_print_state_is_not_ready()
    {
        var snapshot = BambuReportReader.Read(new JsonObject { ["wifi_signal"] = "-50dBm" }, null);

        snapshot.Ready.Should().BeFalse();
        snapshot.PrintStatus.Should().BeNull();
    }

    [Fact]
    public void Unreadable_values_are_absent_rather_than_zero()
    {
        var print = Fixture.Print("x1c");
        print["mc_percent"] = "n/a";
        print["nozzle_temper"] = JsonValue.Create("warm");
        print["cooling_fan_speed"] = "fast";
        print["gcode_state"] = "DANCING";

        var snapshot = BambuReportReader.Read(print, Fixture.Modules("x1c"));

        snapshot.Progress.Should().BeNull();
        snapshot.PrintStatus.Should().BeNull();
        snapshot.Zones.Should().NotContain(z => z.Channel == BambuReportReader.NozzleChannel);
        snapshot.Fans.Should().NotContain(f => f.Fan == BambuFan.PartCooling);
    }

    [Fact]
    public void A_cancelled_print_reports_no_stage()
    {
        var print = Fixture.Print("x1c");
        print["gcode_state"] = "FAILED";
        print["stg_cur"] = 4;

        BambuReportReader.Read(print, null).Stage.Should().BeNull();
    }

    [Fact]
    public void A_newer_firmware_without_a_feature_word_reads_the_authorisation_flag()
    {
        var print = Fixture.Print("h2d");
        print["flag3"] = 65536;

        BambuReportReader.Read(print, null).SignatureRequired.Should().BeFalse();
    }
}
