using System.Text.Json.Nodes;
using AwesomeAssertions;

namespace Reeve.Plugins.Meross.Tests;

public sealed class RecordedRequestTests
{
    [Theory]
    [InlineData("mss310r")]
    [InlineData("mss310-toggle")]
    [InlineData("mrs100")]
    [InlineData("msg100")]
    [InlineData("msl320cpr")]
    [InlineData("mts200b")]
    [InlineData("msh300")]
    public async Task Every_question_the_plugin_asks_is_one_the_real_device_was_asked(string fixture)
    {
        await using var rig = await Rig.StartedAsync(fixture);

        var asked = rig.Device.Requests.Where(request => request.Method == "GET").ToList();
        var recorded = rig.Device.RecordedGets;

        asked.Should().NotBeEmpty();
        asked.Where(request => request.Namespace != "Appliance.System.Ability")
            .Should().OnlyContain(request => recorded.Any(known =>
                known.Namespace == request.Namespace && JsonNode.DeepEquals(known.Payload, request.Payload)));
    }
}
