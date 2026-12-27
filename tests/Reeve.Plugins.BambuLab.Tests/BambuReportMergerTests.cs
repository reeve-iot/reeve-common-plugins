using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Plugins.BambuLab.Protocol;

namespace Reeve.Plugins.BambuLab.Tests;

public sealed class BambuReportMergerTests
{
    [Fact]
    public void A_partial_report_changes_only_what_it_carries()
    {
        var state = Fixture.Print("x1c");

        var changed = BambuReportMerger.MergeReport(state, new JsonObject { ["mc_percent"] = 43 });

        changed.Should().BeTrue();
        var snapshot = BambuReportReader.Read(state, Fixture.Modules("x1c"));
        snapshot.Progress.Should().Be(43);
        snapshot.PrintStatus.Should().Be("running");
        snapshot.Ams.Should().HaveCount(1);
    }

    [Fact]
    public void A_report_that_repeats_the_state_changes_nothing()
    {
        var state = Fixture.Print("x1c");
        var repeat = Fixture.Print("x1c");
        repeat["sequence_id"] = "77";
        repeat["command"] = "push_status";

        BambuReportMerger.MergeReport(state, repeat).Should().BeFalse();
    }

    [Fact]
    public void A_partial_filament_report_updates_one_tray_and_keeps_the_others()
    {
        var state = Fixture.Print("x1c");
        var update = JsonNode.Parse(
            """{"ams":{"ams":[{"id":"0","tray":[{"id":"3","remain":14}]}]}}""")!.AsObject();

        BambuReportMerger.MergeReport(state, update).Should().BeTrue();

        var trays = BambuReportReader.Read(state, null).Ams.Single().Trays;
        trays.Should().HaveCount(4);
        trays.Single(t => t.Slot == 4).RemainingPercent.Should().Be(14);
        trays.Single(t => t.Slot == 4).Material.Should().Be("ABS");
        trays.Single(t => t.Slot == 1).RemainingPercent.Should().Be(80);
    }

    [Theory]
    [InlineData("""{"id":"0"}""")]
    [InlineData("""{"id":"0","state":10}""")]
    public void A_spool_taken_out_leaves_an_empty_slot(string tray)
    {
        var state = Fixture.Print("x1c");
        var update = JsonNode.Parse("""{"ams":{"ams":[{"id":"0","tray":[TRAY]}]}}""".Replace("TRAY", tray))!.AsObject();

        BambuReportMerger.MergeReport(state, update).Should().BeTrue();

        var trays = BambuReportReader.Read(state, null).Ams.Single().Trays;
        trays.Single(t => t.Slot == 1).Should().Be(new TrayReading(1, null, null, null));
        trays.Single(t => t.Slot == 4).Material.Should().Be("ABS");
    }

    [Fact]
    public void A_spool_put_in_after_one_was_taken_out_does_not_show_the_old_one()
    {
        var state = Fixture.Print("x1c");

        foreach (var tray in new[] { """{"id":"0","state":11}""", """{"id":"0","state":10}""", """{"id":"0","state":11}""" })
        {
            BambuReportMerger.MergeReport(
                state, JsonNode.Parse("""{"ams":{"ams":[{"id":"0","tray":[TRAY]}]}}""".Replace("TRAY", tray))!.AsObject());
        }

        BambuReportReader.Read(state, null).Ams.Single().Trays.Single(t => t.Slot == 1)
            .Should().Be(new TrayReading(1, null, null, null));
    }

    [Fact]
    public void A_tray_that_calls_itself_empty_holds_no_filament()
    {
        var state = Fixture.Print("x1c");
        var update = JsonNode.Parse(
            """{"ams":{"ams":[{"id":"0","tray":[{"id":"0","tray_type":"Empty","tray_info_idx":"","tray_color":"00000000","remain":0}]}]}}""")!
            .AsObject();

        BambuReportMerger.MergeReport(state, update);

        BambuReportReader.Read(state, null).Ams.Single().Trays.Single(t => t.Slot == 1)
            .Should().Be(new TrayReading(1, null, null, null));
    }

    [Fact]
    public void A_tray_state_of_a_loaded_spool_keeps_what_the_slot_holds()
    {
        var state = Fixture.Print("x1c");
        var update = JsonNode.Parse("""{"ams":{"ams":[{"id":"0","tray":[{"id":"0","state":11}]}]}}""")!.AsObject();

        BambuReportMerger.MergeReport(state, update);

        BambuReportReader.Read(state, null).Ams.Single().Trays.Single(t => t.Slot == 1)
            .Should().Be(new TrayReading(1, "PLA", "#FFFF00", 80));
    }

    [Fact]
    public void A_light_report_for_one_light_keeps_the_other()
    {
        var state = Fixture.Print("h2d");
        var update = JsonNode.Parse("""{"lights_report":[{"node":"chamber_light2","mode":"off"}]}""")!.AsObject();

        BambuReportMerger.MergeReport(state, update);

        var snapshot = BambuReportReader.Read(state, null);
        snapshot.ChamberLight.Should().BeFalse();
        snapshot.HasSecondChamberLight.Should().BeTrue();
    }

    [Fact]
    public void An_emptied_health_list_replaces_the_old_one()
    {
        var state = Fixture.Print("h2d");

        BambuReportMerger.MergeReport(state, new JsonObject { ["hms"] = new JsonArray() });

        BambuReportReader.Read(state, null).Hms.Should().BeEmpty();
    }
}
