using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class OnvifConfigurationTests
{
    private static Dictionary<string, string> Valid() => new()
    {
        ["CameraName"] = "Nursery",
        ["StreamUrl"] = "rtsp://192.0.2.40:8554/stream1",
    };

    [Fact]
    public void A_camera_without_an_onvif_address_has_no_pan_and_tilt()
    {
        var raw = Valid();
        raw[CameraConfiguration.OnvifHostKey] = "";

        CameraConfiguration.TryRead(raw, out var camera, out _).Should().BeTrue();
        camera!.Onvif.Should().BeNull();
        CameraConfiguration.HasOnvif(raw).Should().BeFalse();
    }

    [Fact]
    public void An_address_alone_takes_frigates_default_port_and_no_account()
    {
        var raw = Valid();
        raw[CameraConfiguration.OnvifHostKey] = " 192.0.2.40 ";

        CameraConfiguration.TryRead(raw, out var camera, out _).Should().BeTrue();
        camera!.Onvif.Should().Be(new Reeve.Plugins.Shared.Onvif.OnvifEndpoint("192.0.2.40", 8000, null, null));
        CameraConfiguration.HasOnvif(raw).Should().BeTrue();
    }

    [Fact]
    public void Reads_the_port_and_the_account_keeping_the_password_as_typed()
    {
        var raw = Valid();
        raw[CameraConfiguration.OnvifHostKey] = "onvif-camera.lan";
        raw[CameraConfiguration.OnvifPortKey] = "8899";
        raw[CameraConfiguration.OnvifUsernameKey] = "reeve";
        raw[CameraConfiguration.OnvifPasswordKey] = " pass ";

        CameraConfiguration.TryRead(raw, out var camera, out _).Should().BeTrue();
        camera!.Onvif.Should().Be(new Reeve.Plugins.Shared.Onvif.OnvifEndpoint("onvif-camera.lan", 8899, "reeve", " pass "));
    }

    [Theory]
    [InlineData("http://192.0.2.40", null, null, null, CameraConfiguration.OnvifHostKey)]
    [InlineData("192.0.2.40:8899", null, null, null, CameraConfiguration.OnvifHostKey)]
    [InlineData("192.0.2.40", "0", null, null, CameraConfiguration.OnvifPortKey)]
    [InlineData("192.0.2.40", "eighty", null, null, CameraConfiguration.OnvifPortKey)]
    [InlineData("192.0.2.40", null, "reeve", null, CameraConfiguration.OnvifUsernameKey)]
    [InlineData("192.0.2.40", null, null, "pass", CameraConfiguration.OnvifUsernameKey)]
    [InlineData("fe80::1%eth0", null, null, null, CameraConfiguration.OnvifHostKey)]
    [InlineData(null, "8899", null, null, CameraConfiguration.OnvifHostKey)]
    [InlineData(null, null, "reeve", "pass", CameraConfiguration.OnvifHostKey)]
    public void Refuses_a_half_finished_onvif_setting_naming_the_field(
        string? host, string? port, string? username, string? password, string field)
    {
        var raw = Valid();
        if (host is not null) raw[CameraConfiguration.OnvifHostKey] = host;
        if (port is not null) raw[CameraConfiguration.OnvifPortKey] = port;
        if (username is not null) raw[CameraConfiguration.OnvifUsernameKey] = username;
        if (password is not null) raw[CameraConfiguration.OnvifPasswordKey] = password;

        CameraConfiguration.TryRead(raw, out var camera, out var errors).Should().BeFalse();
        camera.Should().BeNull();
        errors.Should().ContainSingle().Which.Should().StartWith(field + ":");
    }

    [Theory]
    [InlineData("[2001:db8::40]")]
    [InlineData("2001:db8::40")]
    public void Takes_an_ipv6_literal_with_or_without_brackets(string typed)
    {
        var raw = Valid();
        raw[CameraConfiguration.OnvifHostKey] = typed;

        CameraConfiguration.TryRead(raw, out var camera, out _).Should().BeTrue();
        camera!.Onvif!.DeviceService.ToString().Should().Be("http://[2001:db8::40]:8000/onvif/device_service");
    }

    [Fact]
    public void A_refused_setting_never_quotes_the_password()
    {
        var raw = Valid();
        raw[CameraConfiguration.OnvifPasswordKey] = "hunter2";

        CameraConfiguration.TryRead(raw, out _, out var errors).Should().BeFalse();
        errors.Should().NotContain(e => e.Contains("hunter2"));
    }
}
