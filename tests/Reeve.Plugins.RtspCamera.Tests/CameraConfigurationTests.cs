using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class CameraConfigurationTests
{
    private static Dictionary<string, string> Valid() => new()
    {
        ["CameraName"] = "Terrace",
        ["StreamUrl"] = "rtsp://192.0.2.10:8554/c922",
    };

    [Fact]
    public void Reads_the_minimal_camera()
    {
        CameraConfiguration.TryRead(Valid(), out var config, out var errors).Should().BeTrue();
        config!.CameraName.Should().Be("Terrace");
        config.StreamUrl.Value.Should().Be("rtsp://192.0.2.10:8554/c922");
        config.Username.Should().BeNull();
        config.Password.Should().BeNull();
        errors.Should().BeEmpty();
    }

    [Fact]
    public void Reads_the_optional_fields()
    {
        var raw = Valid();
        raw["Username"] = "admin";
        raw["Password"] = "secret";

        CameraConfiguration.TryRead(raw, out var config, out _).Should().BeTrue();
        config!.Username.Should().Be("admin");
        config.Password.Should().Be("secret");
    }

    [Fact]
    public void ToString_reveals_neither_the_password_nor_the_stream_url()
    {
        var raw = Valid();
        raw["StreamUrl"] = "rtsp://192.0.2.10:8554/live?token=stream-secret";
        raw["Password"] = "camera-secret";
        raw[CameraConfiguration.OnvifHostKey] = "192.0.2.40";
        raw[CameraConfiguration.OnvifUsernameKey] = "admin";
        raw[CameraConfiguration.OnvifPasswordKey] = "onvif-secret";

        CameraConfiguration.TryRead(raw, out var config, out _).Should().BeTrue();
        var text = config!.ToString();

        text.Should().Contain("Terrace");
        text.Should().NotContain("stream-secret").And.NotContain("camera-secret").And.NotContain("onvif-secret")
            .And.NotContain("rtsp://");
    }

    [Fact]
    public void Treats_a_blank_optional_field_as_absent()
    {
        var raw = Valid();
        raw["Username"] = "   ";

        CameraConfiguration.TryRead(raw, out var config, out _).Should().BeTrue();
        config!.Username.Should().BeNull();
    }

    [Fact]
    public void Reports_every_problem_at_once_rather_than_the_first()
    {
        var raw = new Dictionary<string, string>
        {
            ["CameraName"] = "",
            ["StreamUrl"] = "http://not-rtsp/x",
        };

        CameraConfiguration.TryRead(raw, out var config, out var errors).Should().BeFalse();
        config.Should().BeNull();
        errors.Should().HaveCount(2);
        errors.Should().Contain(e => e.Contains("CameraName"));
        errors.Should().Contain(e => e.Contains("StreamUrl"));
    }

    [Fact]
    public void Never_puts_the_password_in_an_error_message()
    {
        var raw = Valid();
        raw["StreamUrl"] = "rtsp://admin:secret@cam/s";

        CameraConfiguration.TryRead(raw, out _, out var errors).Should().BeFalse(
            "a URL carrying credentials is refused, which is what puts one in front of the error writer");
        errors.Should().NotContain(e => e.Contains("secret"));
    }

    [Fact]
    public void Derives_a_source_id_that_survives_a_plugin_restart()
    {
        var instance = Guid.Parse("11111111-2222-3333-4444-555555555555");

        CameraConfiguration.TryRead(Valid(), out var first, out _);
        CameraConfiguration.TryRead(Valid(), out var second, out _);

        first!.SourceId(instance).Should().Be(second!.SourceId(instance));
        first.SourceId(instance).Should().Be("camera-11111111-2222-3333-4444-555555555555");
    }
}
