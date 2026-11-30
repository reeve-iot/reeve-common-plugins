using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.FrigateEvents.Frigate.Tests;

public class FrigateEventMessageTests
{
    private static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Reads_a_new_detection()
    {
        var message = FrigateEventMessage.Parse(Fixture("frigate-events-new.json"));

        message!.Type.Should().Be("new");
        message.After.Camera.Should().Be("bench");
        message.After.Label.Should().Be("person");
        message.After.Id.Should().NotBeNullOrWhiteSpace();
        message.After.Score.Should().BeInRange(0, 1);
    }

    [Fact]
    public void A_camera_with_no_zones_reports_no_zone()
        => FrigateEventMessage.Parse(Fixture("frigate-events-update.json"))!.After.Zone.Should().BeNull();

    [Fact]
    public void Where_it_is_now_beats_where_it_came_from()
        => FrigateEventMessage.Parse(
            """{"type":"update","after":{"id":"1","camera":"bench","label":"person","current_zones":["driveway"],"entered_zones":["yard","driveway"]}}""")!
            .After.Zone.Should().Be("driveway");

    [Fact]
    public void An_object_that_has_left_every_zone_still_reports_where_it_entered()
        => FrigateEventMessage.Parse(
            """{"type":"update","after":{"id":"1","camera":"bench","label":"person","current_zones":[],"entered_zones":["yard"]}}""")!
            .After.Zone.Should().Be("yard");

    [Fact]
    public void Reads_the_frame_time_as_the_instant_frigate_saw_the_object()
        => FrigateEventMessage.Parse(Fixture("frigate-events-new.json"))!.After.FrameTimeUtc.Should()
            .BeCloseTo(DateTimeOffset.FromUnixTimeMilliseconds(1786874003038), TimeSpan.FromMilliseconds(1));

    [Theory]
    [InlineData("")]
    [InlineData(",\"frame_time\":\"soon\"")]
    [InlineData(",\"frame_time\":0")]
    [InlineData(",\"frame_time\":-5")]
    [InlineData(",\"frame_time\":1e300")]
    [InlineData(",\"frame_time\":1e400")]
    public void A_missing_or_impossible_frame_time_is_no_time_and_the_message_survives(string frameTime)
    {
        var message = FrigateEventMessage.Parse(
            $$$"""{"type":"new","after":{"id":"1","camera":"bench","label":"person"{{{frameTime}}}}}""");

        message.Should().NotBeNull();
        message!.After.FrameTimeUtc.Should().BeNull();
    }

    [Fact]
    public void Survives_rubbish_instead_of_throwing()
        => FrigateEventMessage.Parse("{not json").Should().BeNull();

    [Fact]
    public void Reads_false_positive_off_the_after_side_not_the_before_side()
        => FrigateEventMessage.Parse(Fixture("frigate-events-new.json"))!.After.FalsePositive.Should().BeFalse();

    [Fact]
    public void A_field_of_the_wrong_json_shape_degrades_alone_not_the_whole_message()
    {
        var message = FrigateEventMessage.Parse(
            """{"type":"update","after":{"id":"1","camera":"bench","label":"person","score":"high","current_zones":"driveway","entered_zones":["yard"]}}""");

        message.Should().NotBeNull();
        message!.Type.Should().Be("update");
        message.After.Id.Should().Be("1");
        message.After.Label.Should().Be("person");
        message.After.Score.Should().BeNull();
        message.After.CurrentZones.Should().BeEmpty();
        message.After.EnteredZones.Should().Equal("yard");
    }

    [Fact]
    public void The_end_message_closes_the_same_lifecycle_the_other_fixtures_opened()
    {
        var started = FrigateEventMessage.Parse(Fixture("frigate-events-new.json"))!;
        var updated = FrigateEventMessage.Parse(Fixture("frigate-events-update.json"))!;
        var ended = FrigateEventMessage.Parse(Fixture("frigate-events-end.json"))!;

        ended.Type.Should().Be("end");
        ended.After.Id.Should().Be(started.After.Id).And.Be(updated.After.Id);
    }
}
