using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.FrigateEvents.Frigate.Tests;

public class FrigateCameraActivityTests
{
    [Fact]
    public void Reads_camera_motion_from_a_live_0_18_2_capture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "frigate-camera-activity-0.18.2.json");
        var fixture = File.ReadAllText(path);
        FrigateCameraActivity.IsMoving(fixture, "terrace").Should().BeTrue();
        foreach (var camera in new[] { "garage", "unknown" })
            FrigateCameraActivity.IsMoving(fixture, camera).Should().BeFalse();
    }

    [Fact]
    public void A_disabled_camera_and_one_with_no_activity_yet_are_not_moving()
    {
        const string payload = "{\"cellar\":{\"enabled\":false,\"motion\":0,\"objects\":[]},\"porch\":{\"config\":{\"enabled\":true}}}";
        foreach (var camera in new[] { "cellar", "porch" })
            FrigateCameraActivity.IsMoving(payload, camera).Should().BeFalse();
    }

    [Theory]
    [InlineData("not-json", "terrace")]
    [InlineData("", "terrace")]
    [InlineData("[]", "terrace")]
    [InlineData("{\"terrace\":{\"motion\":0}}", "terrace")]
    [InlineData("{\"terrace\":{\"motion\":\"true\"}}", "terrace")]
    [InlineData("{\"terrace\":{\"motion\":null}}", "terrace")]
    public void Invalid_or_non_true_values_are_not_moving(string payload, string camera)
        => FrigateCameraActivity.IsMoving(payload, camera).Should().BeFalse();
}
