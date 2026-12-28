using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class RealCameraE2ETests(ITestOutputHelper output)
{
    private static string? Variable(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    private static Dictionary<string, string> Settings()
    {
        Assert.SkipUnless(Variable("ONVIF_E2E_HOST") is not null, "Set ONVIF_E2E_HOST to run against an ONVIF camera.");
        return new[]
        {
            (Key: OnvifConfig.HostKey, Value: Variable("ONVIF_E2E_HOST")),
            (Key: OnvifConfig.PortKey, Value: Variable("ONVIF_E2E_PORT")),
            (Key: OnvifConfig.UsernameKey, Value: Variable("ONVIF_E2E_USERNAME")),
            (Key: OnvifConfig.PasswordKey, Value: Variable("ONVIF_E2E_PASSWORD")),
        }.Where(setting => setting.Value is not null).ToDictionary(setting => setting.Key, setting => setting.Value!);
    }

    [Fact]
    public async Task Reads_the_camera_and_its_stream_address()
    {
        var instance = Guid.NewGuid();
        var host = new TestHost();
        await using var plugin = new OnvifPlugin(instance, Settings(), host);
        await plugin.StartAsync(CancellationToken.None);

        var camera = $"onvif-{instance}";
        await host.Signal.UntilAsync(
            () => host.Recorded.AvailabilityChanges.Any(a => a.DeviceSourceId == camera && a.Online), "the camera online");

        output.WriteLine($"{plugin.GetHealth()}");
        output.WriteLine(string.Join('\n', host.Recorded.Discovered.Select(device => $"{device}")));
        output.WriteLine(string.Join('\n', host.Recorded.CanonicalStateChanges.Select(change => $"{change.State}")));
        host.Recorded.CanonicalStateChanges.Should().Contain(change => change.State is CameraDevice);
        var ingest = await plugin.GetPlaneIngestAsync(camera);
        output.WriteLine($"stream {ingest?.Address?.GetLeftPart(UriPartial.Path)}, still {(await plugin.GetMediaOriginAsync(camera)) is not null}");
        ingest!.Address!.Scheme.Should().BeOneOf("rtsp", "rtsps");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy, plugin.GetHealth().Message);
    }
}
