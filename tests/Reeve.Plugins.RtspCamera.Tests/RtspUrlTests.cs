using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class RtspUrlTests
{
    [Theory]
    [InlineData("rtsp://192.0.2.10:8554/c922")]
    [InlineData("rtsp://192.0.2.10/c922")]
    [InlineData("rtsps://cam.local:322/stream1")]
    public void Accepts_a_plain_rtsp_url(string url)
    {
        RtspUrl.TryParse(url, out var parsed, out var error).Should().BeTrue(because: error);
        parsed!.Value.Should().Be(url);
        error.Should().BeNull();
    }

    [Theory]
    [InlineData("rtsp://admin:secret@192.0.2.10:8554/c922")]
    [InlineData("rtsp://admin@192.0.2.10:8554/c922")]
    public void Rejects_credentials_in_the_url_because_only_the_password_field_is_sensitive(string url)
    {
        RtspUrl.TryParse(url, out var parsed, out var error).Should().BeFalse();
        parsed.Should().BeNull();
        error.Should().Contain("Username");
        error.Should().Contain("Password");
    }

    [Fact]
    public void Does_not_echo_the_password_in_the_error()
    {
        _ = RtspUrl.TryParse("rtsp://admin:secret@cam/s", out _, out var error);
        error.Should().NotContain("secret");
    }

    [Theory]
    [InlineData("http://192.0.2.10:8554/c922")]
    [InlineData("192.0.2.10:8554/c922")]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_anything_that_is_not_an_rtsp_url(string url)
    {
        RtspUrl.TryParse(url, out var parsed, out var error).Should().BeFalse();
        parsed.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Rejects_null()
    {
        RtspUrl.TryParse(null, out var parsed, out var error).Should().BeFalse();
        parsed.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }
}
