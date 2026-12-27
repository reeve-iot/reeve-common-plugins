using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Onvif.Simulator;
using Reeve.Plugins.Shared.Onvif;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class IdentityTests
{
    private const string Stranger = "Another camera answers at this address";

    private static Task<Rig> StartAsync(IObjectStorage storage, Action<CameraModel>? model = null) =>
        Rig.StartAsync(model, host: new TestHost().WithStorage(storage));

    private static async Task RememberAsync(IObjectStorage storage)
    {
        await using var first = await StartAsync(storage);
        await first.UntilOnlineAsync(Rig.Relay);
        await first.UntilAsync(() => first.Host.Recorded.Discovered.Count >= 4, "every device");
        first.Simulator.Report("motion", Say.Motion(true));
        await first.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "a later publication");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_camera_at_the_address_gets_no_devices_no_command_and_no_picture(bool stored)
    {
        var host = new TestHost();
        await using var rig = await Rig.StartAsync(host: stored ? host.WithStorage(TestHost.NewStorage()) : host);
        await rig.UntilOnlineAsync(Rig.Relay);
        rig.Simulator.GoDown();
        await rig.UntilOnlineAsync(online: false);

        rig.Simulator.Change(c => (c.SerialNumber, c.Model) = ("SN-0002", "Other"));
        rig.Simulator.ComeBack();

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, $"{Stranger}: Acme Other");
        rig.Availability(Rig.Camera).Should().BeFalse();
        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera)).Should().BeNull();
        var send = () => rig.SendAsync(Rig.Relay, DeviceCommandValue.Toggle("switch.channels[0].isOn", true));
        await send.Should().ThrowAsync<InvalidOperationException>();
        rig.Simulator.Count("SetRelayOutputState").Should().Be(0);

        rig.Simulator.Change(c => c.SerialNumber = "SN-0001");
        await rig.UntilOnlineAsync();
    }

    [Fact]
    public async Task A_camera_swapped_while_the_plugin_was_stopped_is_noticed_until_the_owner_accepts_it()
    {
        var storage = TestHost.NewStorage();
        await RememberAsync(storage);
        await using var rig = await StartAsync(storage, c => c.SerialNumber = "SN-0002");
        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, Stranger);
        await rig.UntilOnlineAsync(online: false);
        rig.Host.Recorded.Discovered.Should().BeEmpty();

        var flow = ((IInstanceActionFlowProvider)rig.Plugin).InstanceActionFlows.Single(f => f.ActionId == "replace-camera");
        var result = await flow.SubmitAsync(flow.StartStep.Id, new Dictionary<string, object?>(), null!, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Finish>();
        await rig.UntilOnlineAsync();
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_replica_without_the_lease_gives_no_picture_of_another_camera()
    {
        var storage = TestHost.NewStorage();
        await RememberAsync(storage);
        var host = new TestHost().WithStorage(storage).With<IPluginConnectionOwnership>(new FakeOwnership { Grant = false });
        await using var rig = await Rig.StartAsync(c => c.SerialNumber = "SN-0002", host: host);

        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera)).Should().BeNull();
        (await rig.Plugin.GetMediaOriginAsync(Rig.Camera)).Should().BeNull();
    }

    [Theory]
    [InlineData("SN-0001")]
    [InlineData(" sn0001 ")]
    public async Task A_firmware_update_that_renames_the_model_leaves_the_camera_the_same(string serial)
    {
        var storage = TestHost.NewStorage();
        await RememberAsync(storage);

        await using var rig = await StartAsync(storage, c => (c.Manufacturer, c.Model, c.SerialNumber) = ("ACME Inc.", "Dome 4 v2", serial));

        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
        await rig.UntilOnlineAsync();
    }

    [Fact]
    public async Task A_camera_that_stops_telling_its_serial_number_goes_on_working_and_the_health_says_so()
    {
        var storage = TestHost.NewStorage();
        await RememberAsync(storage);

        await using var rig = await StartAsync(storage, c => c.SerialNumber = "");

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "no longer tells its serial number");
        await rig.UntilOnlineAsync();
        await rig.SendAsync(Rig.Camera, DeviceCommandValue.OpenEnum("camera.ptzPreset", "Gate"));

        rig.Simulator.Change(c => c.SerialNumber = "SN-0001");
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_memory_that_cannot_be_read_is_not_written_over()
    {
        var storage = Substitute.For<IObjectStorage>();
        storage.GetBytesAsync(default!, default).ReturnsForAnyArgs(Task.FromException<byte[]?>(new IOException("down")));

        await using var rig = await StartAsync(storage);
        await rig.UntilOnlineAsync(Rig.Relay);

        await storage.DidNotReceiveWithAnyArgs().PutBytesAsync(default!, default, default, default);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0000-0000")]
    public async Task A_camera_without_a_serial_number_of_its_own_is_served(string serial)
    {
        await using var rig = await StartAsync(TestHost.NewStorage(), c => c.SerialNumber = serial);

        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_replica_that_takes_over_a_dead_camera_marks_the_devices_it_never_met_offline()
    {
        var storage = TestHost.NewStorage();
        await RememberAsync(storage);

        await using var rig = await StartAsync(storage, c =>
            c.Misbehaviours["GetServices"] = c.Misbehaviours["GetCapabilities"] = Misbehaviour.ServerError);

        foreach (var device in new[] { Rig.Camera, Rig.Tamper, Rig.Input, Rig.Relay })
        {
            await rig.UntilOnlineAsync(device, online: false);
        }

        rig.Simulator.Change(c => c.Misbehaviours.Clear());
        await rig.UntilOnlineAsync();
        await rig.UntilOnlineAsync(Rig.Relay);
        await rig.UntilOnlineAsync(Rig.Input);
    }

    [Fact]
    public async Task The_chosen_profile_stays_when_the_camera_lists_its_profiles_in_another_order_or_gains_a_larger_one()
    {
        await using var rig = await Rig.StartAsync(c =>
        {
            c.Profiles.Clear();
            c.Profiles.Add(new SimulatedProfile("b", "Porch", "H264", 1920, 1080));
            c.Profiles.Add(new SimulatedProfile("a", "Yard", "H264", 1920, 1080));
        });
        await rig.UntilHealthAsync(PluginHealthStatus.Healthy, "profile Yard");

        rig.Simulator.Change(c => c.Profiles.Insert(0, new SimulatedProfile("c", "Large", "H264", 3840, 2160)));
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await rig.UntilHealthAsync(PluginHealthStatus.Healthy, "Its profiles: Large, Porch, Yard");
        rig.Plugin.GetHealth().Message.Should().Contain("profile Yard");
        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera))!.Address!.AbsolutePath.Should().Be("/live/a");
    }

    [Fact]
    public void A_chosen_profile_that_is_gone_makes_room_for_the_best_of_the_rest()
    {
        var endpoint = new OnvifEndpoint("192.0.2.10", 80, null, null);
        using var http = new HttpClient();
        var reader = new CameraReader(
            new OnvifCameraClient(new OnvifSoapClient(http, endpoint, () => DateTimeOffset.UtcNow), endpoint, TimeSpan.FromSeconds(1)), null);

        reader.Pick([new("b", "B") { Encoding = "H264" }, new("a", "A") { Encoding = "H264" }], "gone")!.Token.Should().Be("a");
    }
}
