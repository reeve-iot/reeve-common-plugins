using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class Zigbee2MqttLastSeenTests
{
    private static DiscoveredLightDevice SampleLight() =>
        new("0xlight01", "kitchen_light", "kitchen_light",
            new DiscoveredToggleFeature("state", "State", true));

    [Fact]
    public void Parse_PayloadWithLastSeen_StampsLastUpdateUtc()
    {
        const string lastSeen = "2026-06-08T10:15:30.000Z";
        var payload = $$"""{"state":"ON","brightness":200,"last_seen":"{{lastSeen}}"}""";

        var canonical = Zigbee2MqttStateParser.Parse(
            SampleLight(),
            id: Guid.Empty,
            sourceId: "kitchen_light",
            friendlyName: "kitchen_light",
            rawPayload: payload,
            online: true,
            lastUpdateUtc: Zigbee2MqttPlugin.TryParseLastSeen(payload));

        canonical.Should().NotBeNull();
        canonical!.LastUpdateUtc.Should().Be(DateTimeOffset.Parse(lastSeen, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Parse_PayloadWithoutLastSeen_LeavesLastUpdateUtcNull()
    {
        const string payload = """{"state":"ON","brightness":200}""";

        var canonical = Zigbee2MqttStateParser.Parse(
            SampleLight(),
            id: Guid.Empty,
            sourceId: "kitchen_light",
            friendlyName: "kitchen_light",
            rawPayload: payload,
            online: true,
            lastUpdateUtc: Zigbee2MqttPlugin.TryParseLastSeen(payload));

        canonical.Should().NotBeNull();
        canonical!.LastUpdateUtc.Should().BeNull();
    }

    [Fact]
    public void TryParseLastSeen_Iso8601Utc_ReturnsParsedInstant()
    {
        const string lastSeen = "2026-06-08T10:15:30.000Z";
        var payload = $$"""{"state":"ON","last_seen":"{{lastSeen}}"}""";

        var result = Zigbee2MqttPlugin.TryParseLastSeen(payload);

        result.Should().Be(DateTimeOffset.Parse(lastSeen, System.Globalization.CultureInfo.InvariantCulture));
        result!.Value.Offset.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public void TryParseLastSeen_Iso8601WithOffset_ReturnsParsedInstant()
    {
        const string lastSeen = "2026-06-08T12:15:30.000+02:00";
        var payload = $$"""{"last_seen":"{{lastSeen}}"}""";

        var result = Zigbee2MqttPlugin.TryParseLastSeen(payload);

        result.Should().Be(DateTimeOffset.Parse(lastSeen, System.Globalization.CultureInfo.InvariantCulture));
        result.Should().Be(new DateTimeOffset(2026, 6, 8, 10, 15, 30, TimeSpan.Zero));
    }

    [Fact]
    public void TryParseLastSeen_EpochMilliseconds_ReturnsParsedInstant()
    {
        const string payload = """{"state":"ON","last_seen":1780913730123}""";

        var result = Zigbee2MqttPlugin.TryParseLastSeen(payload);

        result.Should().Be(new DateTimeOffset(2026, 6, 8, 10, 15, 30, 123, TimeSpan.Zero));
    }

    [Fact]
    public void TryParseLastSeen_NoLastSeenField_ReturnsNull()
    {
        const string payload = """{"state":"ON","brightness":200}""";

        Zigbee2MqttPlugin.TryParseLastSeen(payload).Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("""{"last_seen":""}""")]
    [InlineData("""{"last_seen":"   "}""")]
    [InlineData("""{"last_seen":"definitely-not-a-date"}""")]
    [InlineData("""{"last_seen":-5}""")]
    [InlineData("""{"last_seen":1.5}""")]
    [InlineData("""{"last_seen":1e300}""")]
    [InlineData("""{"last_seen":true}""")]
    [InlineData("""{"last_seen":null}""")]
    [InlineData("[1,2,3]")]
    public void TryParseLastSeen_MissingOrUnparseable_ReturnsNullWithoutThrowing(string payload)
    {
        FluentActions.Invoking(() => Zigbee2MqttPlugin.TryParseLastSeen(payload))
            .Should().NotThrow();
        Zigbee2MqttPlugin.TryParseLastSeen(payload).Should().BeNull();
    }
}
