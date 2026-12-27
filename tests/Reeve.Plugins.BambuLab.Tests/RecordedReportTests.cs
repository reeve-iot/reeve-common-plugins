using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Plugins.BambuLab.Canonical;
using Reeve.Plugins.BambuLab.Protocol;

namespace Reeve.Plugins.BambuLab.Tests;

public sealed class RecordedReportTests
{
    private static TemperatureZone Zone(PrinterSnapshot snapshot, int channel) => snapshot.Zones.Single(z => z.Channel == channel);

    [Theory]
    [InlineData("a1", "A1", "idle", true, "AMS 1")]
    [InlineData("p1p", "P1P", "finish", true, "")]
    [InlineData("p2s", "P2S", "running", true, "AMS 1")]
    [InlineData("h2d", "H2D", "running", true, "AMS 1,AMS 2")]
    [InlineData("h2s", "H2S", "running", true, "AMS 1")]
    [InlineData("h2d-pro", "H2D Pro", "idle", false, "AMS 1,AMS HT 1")]
    [InlineData("x1c", "X1C", "finish", true, "AMS 1,AMS 2,AMS 3,AMS HT 1")]
    [InlineData("x2d", "X2D", "running", true, "AMS 1")]
    [InlineData("h3c", "H3C", "finish", true, "AMS 3H")]
    public void A_recorded_printer_is_recognised_with_its_filament_systems(
        string recording, string model, string status, bool signatureRequired, string units)
    {
        var snapshot = Fixture.RecordedSnapshot(recording);

        snapshot.Ready.Should().BeTrue();
        snapshot.Model.Should().Be(model);
        snapshot.PrintStatus.Should().Be(status);
        snapshot.SignatureRequired.Should().Be(signatureRequired);
        string.Join(',', snapshot.Ams.Select(BambuDevices.AmsName)).Should().Be(units);
    }

    [Theory]
    [InlineData("a1", 28, 0, 30, 0, null)]
    [InlineData("p1p", 26, 0, 23, 0, null)]
    [InlineData("p2s", 254, 255, 70, 70, 47)]
    [InlineData("h2d", 245, 245, 70, 70, 35)]
    [InlineData("h2s", 275, 275, 105, 105, 60)]
    [InlineData("x1c", 26, 0, 23, 0, 25)]
    [InlineData("x2d", 50, 0, 70, 70, 38)]
    public void A_recorded_printer_reports_its_temperatures(
        string recording, double nozzle, double nozzleTarget, double bed, double bedTarget, int? chamber)
    {
        var snapshot = Fixture.RecordedSnapshot(recording);

        (Zone(snapshot, BambuReportReader.NozzleChannel).Current, Zone(snapshot, BambuReportReader.NozzleChannel).Target)
            .Should().Be((nozzle, nozzleTarget));
        (Zone(snapshot, BambuReportReader.BedChannel).Current, Zone(snapshot, BambuReportReader.BedChannel).Target)
            .Should().Be((bed, bedTarget));
        var chamberZone = snapshot.Zones.SingleOrDefault(z => z.Channel == BambuReportReader.ChamberChannel);
        (chamberZone?.Current).Should().Be(chamber);
    }

    [Theory]
    [InlineData("a1", "stainless_steel")]
    [InlineData("p2s", "hardened_steel")]
    [InlineData("h2d", "hardened_steel")]
    [InlineData("h2d-pro", "tungsten_carbide")]
    [InlineData("x1c", "hardened_steel")]
    [InlineData("h3c", null)]
    public void A_recorded_printer_reports_the_nozzle_it_carries(string recording, string? nozzleType)
    {
        Fixture.RecordedSnapshot(recording).NozzleType.Should().Be(nozzleType);
    }

    [Fact]
    public void A_recorded_dual_nozzle_printer_reports_both_nozzles()
    {
        var left = Zone(Fixture.RecordedSnapshot("x2d"), BambuReportReader.LeftNozzleChannel);

        (left.Label, left.Current, left.Target).Should().Be(("Left nozzle", 250, 250));
    }

    [Fact]
    public void A_recorded_printer_with_its_liveview_on_offers_its_stream()
    {
        Fixture.RecordedSnapshot("h2s").CameraUrl.Should().Be(new Uri("rtsps://192.0.2.10:322/streaming/live/1"));
        Fixture.RecordedSnapshot("p2s").CameraUrl.Should().BeNull();
    }

    [Fact]
    public void A_partial_report_over_a_recorded_one_changes_nothing_else()
    {
        var print = Fixture.RecordedPrint("h2s");
        var before = BambuReportReader.Read(print, Fixture.RecordedModules("h2s"));

        BambuReportMerger.MergeReport(print, new JsonObject { ["command"] = "push_status", ["msg"] = 1, ["mc_percent"] = 43 });

        BambuReportReader.Read(print, Fixture.RecordedModules("h2s")).Should().Be(before with { Progress = 43 });
    }
}
