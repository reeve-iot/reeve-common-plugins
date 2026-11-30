using AwesomeAssertions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class RtspCameraPluginPlaneIngestTests
{
    private static readonly Guid Instance = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private const string Stream = "rtsp://192.0.2.10:8554/c922";

    private static string SourceId() => $"camera-{Instance}";

    private static Dictionary<string, string> Config(
        string? username = "viewer",
        string? password = "s3cret",
        string streamUrl = Stream) =>
        new()
        {
            ["CameraName"] = "Terrace",
            ["StreamUrl"] = streamUrl,
            ["Username"] = username ?? string.Empty,
            ["Password"] = password ?? string.Empty,
        };

    private static async Task<CameraPlaneIngest?> IngestFor(
        string deviceSourceId, Dictionary<string, string>? config = null)
    {
        var host = new FakePluginHostServices();
        await using var plugin = new RtspCameraPlugin(Instance, config ?? Config(), host);
        await plugin.StartAsync(CancellationToken.None);

        return await ((ICameraPlaneIngestSource)plugin).GetPlaneIngestAsync(deviceSourceId);
    }

    [Fact]
    public async Task Offers_the_camera_for_the_plane_to_pull()
    {
        var ingest = await IngestFor(SourceId());

        ingest.Should().NotBeNull();
        ingest!.Kind.Should().Be(CameraPlaneIngestKind.Pull);
        ingest.Address.Should().Be(new Uri(Stream));
    }

    [Fact]
    public async Task Hands_over_the_cameras_own_login()
    {
        var ingest = await IngestFor(SourceId());

        ingest!.Username.Should().Be("viewer");
        ingest.Password.Should().Be("s3cret");
    }

    [Fact]
    public async Task Keeps_the_login_out_of_the_address()
    {
        var ingest = await IngestFor(SourceId());

        ingest!.Address!.UserInfo.Should().BeEmpty();
    }

    [Fact]
    public async Task Offers_a_camera_that_needs_no_login_without_one()
    {
        var ingest = await IngestFor(SourceId(), Config(username: null, password: null));

        ingest.Should().NotBeNull();
        ingest!.Username.Should().BeNull();
        ingest.Password.Should().BeNull();
    }

    public static TheoryData<string> ForeignSourceIds() =>
    [
        "camera-99999999-8888-7777-6666-555555555555",
        "CAMERA-11111111-2222-3333-4444-555555555555",
        "camera-",
        $"camera-{Instance}-sub",
        "",
        "someone-elses-camera",
    ];

    [Theory]
    [MemberData(nameof(ForeignSourceIds))]
    public async Task Does_not_offer_a_camera_of_somebody_elses(string deviceSourceId)
    {
        var ingest = await IngestFor(deviceSourceId);

        ingest.Should().BeNull();
    }

    [Fact]
    public async Task Offers_nothing_when_the_camera_was_never_configured()
    {
        var ingest = await IngestFor(SourceId(), Config(streamUrl: "http://192.0.2.10/not-rtsp"));

        ingest.Should().BeNull();
    }
}
