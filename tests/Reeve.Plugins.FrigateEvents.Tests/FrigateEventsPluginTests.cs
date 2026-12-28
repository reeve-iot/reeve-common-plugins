using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Shared.Mqtt;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.FrigateEvents.Frigate.Tests;

namespace Reeve.Plugins.FrigateEvents.Tests;

public class FrigateEventsPluginTests
{
    private static readonly Guid CameraId = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    private static Dictionary<string, string> Config(bool withCamera = true, bool withBroker = true)
    {
        var config = new Dictionary<string, string>();
        if (withCamera)
        {
            config["CameraDeviceId"] = CameraId.ToString();
        }

        if (withBroker)
        {
            config["MqttHost"] = "192.0.2.30";
            config["FrigateCameraName"] = "terrace";
        }

        return config;
    }

    private static FrigateEventsPlugin Plugin(IPluginHostServices host, IReadOnlyDictionary<string, string>? config = null)
        => new(Guid.NewGuid(), config ?? Config(), host);

    private static FakePluginHostServices Host(
        FakeEvents? events = null, FakeDevices? devices = null, FakeMqttAccess? mqtt = null)
    {
        var host = new FakePluginHostServices();
        host.With<IMqttBroker>(mqtt ?? new FakeMqttAccess());
        host.With<IDeviceReadAccess>(devices ?? FakeDevices.WithCamera());
        host.With<IDeviceEventContribution>(events ?? new FakeEvents());
        return host;
    }

    [Fact]
    public async Task Without_a_camera_it_says_which_field_is_missing()
    {
        await using var plugin = Plugin(Host(), Config(withCamera: false));
        await plugin.StartAsync(CancellationToken.None);

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("CameraDeviceId");
    }

    [Fact]
    public async Task A_device_id_that_is_not_an_id_is_refused_out_loud()
    {
        var config = Config();
        config["CameraDeviceId"] = "the terrace one";

        await using var plugin = Plugin(Host(), config);
        await plugin.StartAsync(CancellationToken.None);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
    }

    [Fact]
    public async Task Without_a_broker_there_is_nothing_for_this_plugin_to_do()
    {
        await using var plugin = Plugin(Host(), Config(withBroker: false));
        await plugin.StartAsync(CancellationToken.None);

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("MqttHost");
    }

    [Fact]
    public async Task It_reports_onto_the_camera_without_asking_which_plugin_owns_it()
    {
        var events = new FakeEvents();
        var mqtt = new FakeMqttAccess();

        await using var plugin = Plugin(Host(events, devices: FakeDevices.WithCamera(), mqtt: mqtt));
        await plugin.StartAsync(CancellationToken.None);

        await mqtt.Connection.DeliverAsync("frigate/events",
            """{"type":"new","after":{"id":"1.1-a","camera":"terrace","label":"person","score":0.8}}""");

        await Eventually(() => events.Count(DeviceEventTypeTokens.CameraObjectDetected) == 1,
            "a tracked object is an event on the camera");
        events.Reported[0].DeviceId.Should().Be(CameraId);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_login_the_broker_refuses_is_named_in_the_health(bool heardBefore)
    {
        var mqtt = new FakeMqttAccess();
        await using var plugin = Plugin(Host(new FakeEvents(), devices: FakeDevices.WithCamera(), mqtt: mqtt));
        await plugin.StartAsync(CancellationToken.None);
        if (heardBefore) await mqtt.Connection.DeliverAsync("frigate/available", "online");
        mqtt.Connection.ConnectRefusal = MqttConnectRefusal.Login;

        var health = plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().Contain("refuses the login");
    }

    [Theory]
    [InlineData("true", "does not accept MQTT 5. Turn \"Use MQTT 5\" off.")]
    [InlineData("false", "does not accept MQTT 3.1.1. Turn \"Use MQTT 5\" on.")]
    public async Task A_broker_that_refuses_the_mqtt_version_is_named_with_the_setting_that_helps(string useMqtt5, string advice)
    {
        var mqtt = new FakeMqttAccess();
        await using var plugin = Plugin(
            Host(new FakeEvents(), devices: FakeDevices.WithCamera(), mqtt: mqtt),
            new Dictionary<string, string>(Config()) { ["UseMqtt5"] = useMqtt5 });
        await plugin.StartAsync(CancellationToken.None);
        mqtt.Connection.Disconnect();
        mqtt.Connection.ConnectRefusal = MqttConnectRefusal.ProtocolVersion;

        var health = plugin.GetHealth();

        mqtt.Requested.Should().ContainSingle().Which.UseMqtt5.Should().Be(bool.Parse(useMqtt5));
        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().Contain(advice);
    }

    [Fact]
    public async Task Subscriptions_the_broker_refuses_are_named_in_the_health()
    {
        var mqtt = new FakeMqttAccess();
        await using var plugin = Plugin(Host(new FakeEvents(), devices: FakeDevices.WithCamera(), mqtt: mqtt));
        await plugin.StartAsync(CancellationToken.None);
        mqtt.Connection.RefusedSubscriptions = 2;

        var health = plugin.GetHealth();

        health.Status.Should().Be(PluginHealthStatus.Degraded);
        health.Message.Should().Contain("refuses 2 subscription(s)");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_broker_that_cannot_be_reached_is_not_reported_as_connected(bool heardBefore)
    {
        var mqtt = new FakeMqttAccess();
        await using var plugin = Plugin(Host(new FakeEvents(), devices: FakeDevices.WithCamera(), mqtt: mqtt));
        await plugin.StartAsync(CancellationToken.None);
        if (heardBefore) await mqtt.Connection.DeliverAsync("frigate/available", "online");
        mqtt.Connection.Disconnect();

        var lost = plugin.GetHealth();
        await mqtt.Connection.ConnectAsync(CancellationToken.None);
        await mqtt.Connection.DeliverAsync("frigate/available", "online");

        lost.Status.Should().Be(PluginHealthStatus.Degraded);
        lost.Message.Should().StartWith("Connecting to MQTT broker");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_camera_id_nothing_answers_to_names_the_id_it_could_not_find()
    {
        await using var plugin = Plugin(Host(devices: FakeDevices.Empty()));
        await plugin.StartAsync(CancellationToken.None);

        plugin.GetHealth().Message.Should().Contain(CameraId.ToString());
    }

    [Fact]
    public async Task A_device_that_is_not_a_camera_is_refused_by_this_plugin_too()
    {
        await using var plugin = Plugin(Host(devices: FakeDevices.WithCamera(deviceType: "Light")));
        await plugin.StartAsync(CancellationToken.None);

        plugin.GetHealth().Message.Should().Contain("not a camera");
    }

    [Fact]
    public async Task A_host_that_will_not_take_the_report_becomes_a_reason_on_the_health_report()
    {
        var events = new FakeEvents(accepts: false);
        var mqtt = new FakeMqttAccess();

        await using var plugin = Plugin(Host(events, mqtt: mqtt));
        await plugin.StartAsync(CancellationToken.None);

        await mqtt.Connection.DeliverAsync("frigate/events",
            """{"type":"new","after":{"id":"1.1-a","camera":"terrace","label":"person","score":0.8}}""");

        await Eventually(() => plugin.GetHealth().Status == PluginHealthStatus.Degraded,
            "a refused report is the only signal the operator gets");
        plugin.GetHealth().Message.Should().Contain(CameraId.ToString());
    }

    [Fact]
    public async Task Without_the_permission_to_report_events_it_says_so_instead_of_going_quiet()
    {
        var host = new FakePluginHostServices();
        var mqtt = new FakeMqttAccess();
        host.With<IMqttBroker>(mqtt);
        host.With<IDeviceReadAccess>(FakeDevices.WithCamera());

        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);

        await mqtt.Connection.DeliverAsync("frigate/events",
            """{"type":"new","after":{"id":"1.1-a","camera":"terrace","label":"person","score":0.8}}""");

        await Eventually(() => plugin.GetHealth().Message?.Contains("report events") == true,
            "a missing grant is the operator's to fix, so it has to be named");
    }

    [Fact]
    public async Task Objects_and_sounds_are_reported_and_motion_is_not()
    {
        var events = new FakeEvents();
        var mqtt = new FakeMqttAccess();
        var config = Config();
        config["SoundDetection"] = "true";

        await using var plugin = Plugin(Host(events, mqtt: mqtt), config);
        await plugin.StartAsync(CancellationToken.None);

        await mqtt.Connection.DeliverAsync("frigate/terrace/motion", "ON");
        await mqtt.Connection.DeliverAsync("frigate/events",
            """{"type":"new","after":{"id":"1.1-a","camera":"terrace","label":"person","score":0.8}}""");
        await mqtt.Connection.DeliverAsync("frigate/terrace/audio/crying", "ON");

        await Eventually(() => events.Count(DeviceEventTypeTokens.CameraObjectDetected) == 1, "an object");
        await Eventually(() => events.Count(DeviceEventTypeTokens.CameraSoundDetected) == 1, "a sound");
        events.Reported.Should().NotBeEmpty().And.OnlyContain(r => r.DeviceId == CameraId);
        events.Reported.Should().HaveCount(2, "motion is state, and this plugin reports events");
    }

    [Fact]
    public async Task A_plate_read_after_the_object_was_announced_is_still_reported()
    {
        var events = new FakeEvents();
        var mqtt = new FakeMqttAccess();

        await using var plugin = Plugin(Host(events, mqtt: mqtt));
        await plugin.StartAsync(CancellationToken.None);

        await mqtt.Connection.DeliverAsync("frigate/events",
            """{"type":"new","after":{"id":"2.2-b","camera":"terrace","label":"car","score":0.9}}""");
        await mqtt.Connection.DeliverAsync("frigate/events",
            """{"type":"update","after":{"id":"2.2-b","camera":"terrace","label":"car","score":0.9,"recognized_license_plate":"WX12345","recognized_license_plate_score":0.77}}""");
        await mqtt.Connection.DeliverAsync("frigate/events",
            """{"type":"update","after":{"id":"2.2-b","camera":"terrace","label":"car","score":0.9,"recognized_license_plate":"WX12345","recognized_license_plate_score":0.79}}""");

        await Eventually(() => events.Count(DeviceEventTypeTokens.CameraPlateRecognized) == 1,
            "the plate is reported once, however many updates carry it");
        var plate = events.Reported.Single(r => r.Event.EventType == DeviceEventTypeTokens.CameraPlateRecognized);
        plate.Event.Payload.Plate.Should().Be("WX12345");
        plate.Event.Payload.PlateScore.Should().Be(0.77);
        plate.Event.Payload.ObjectClass.Should().Be("car");
    }

    [Fact]
    public async Task Each_detection_and_its_plate_carry_the_id_frigate_gave_that_object()
    {
        const string person = "1786874002.027616-splwt1";
        const string car = "1786874010.504133-qx7k2m";
        var events = new FakeEvents();
        var mqtt = new FakeMqttAccess();

        await using var plugin = Plugin(Host(events, mqtt: mqtt));
        await plugin.StartAsync(CancellationToken.None);

        await mqtt.Connection.DeliverAsync("frigate/events",
            $$$"""{"type":"new","after":{"id":"{{{person}}}","camera":"terrace","label":"person","score":0.8}}""");
        await mqtt.Connection.DeliverAsync("frigate/events",
            $$$"""{"type":"new","after":{"id":"{{{car}}}","camera":"terrace","label":"car","score":0.9}}""");
        await mqtt.Connection.DeliverAsync("frigate/events",
            $$$"""{"type":"update","after":{"id":"{{{car}}}","camera":"terrace","label":"car","score":0.9,"recognized_license_plate":"WX12345","recognized_license_plate_score":0.77}}""");

        await Eventually(() => events.Count(DeviceEventTypeTokens.CameraObjectDetected) == 2
            && events.Count(DeviceEventTypeTokens.CameraPlateRecognized) == 1, "two objects and a plate");
        events.Reported.Where(r => r.Event.EventType == DeviceEventTypeTokens.CameraObjectDetected)
            .Select(r => r.Event.Payload.EventId).Should().BeEquivalentTo([person, car]);
        events.Reported.Single(r => r.Event.EventType == DeviceEventTypeTokens.CameraPlateRecognized)
            .Event.Payload.EventId.Should().Be(car, "the plate was read off that vehicle, so its media is that object's");
    }

    [Fact]
    public async Task A_corrected_plate_is_contributed_with_a_different_observed_at_than_the_first_reading()
    {
        const string car = "1786874010.504133-qx7k2m";
        var events = new FakeEvents();
        var mqtt = new FakeMqttAccess();

        await using var plugin = Plugin(Host(events, mqtt: mqtt));
        await plugin.StartAsync(CancellationToken.None);

        await mqtt.Connection.DeliverAsync("frigate/events",
            $$$"""{"type":"update","after":{"id":"{{{car}}}","camera":"terrace","label":"car","score":0.9,"frame_time":1786874011.2,"recognized_license_plate":"WX12345","recognized_license_plate_score":0.61}}""");
        await mqtt.Connection.DeliverAsync("frigate/events",
            $$$"""{"type":"update","after":{"id":"{{{car}}}","camera":"terrace","label":"car","score":0.9,"frame_time":1786874011.4,"recognized_license_plate":"WX12845","recognized_license_plate_score":0.83}}""");

        await Eventually(() => events.Count(DeviceEventTypeTokens.CameraPlateRecognized) == 2,
            "a plate and its correction");
        var observed = events.Reported.Where(r => r.Event.EventType == DeviceEventTypeTokens.CameraPlateRecognized)
            .Select(r => r.ObservedAtUtc).ToArray();
        observed.Should().NotContainNulls().And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task A_replica_without_the_lease_reports_nothing()
    {
        var events = new FakeEvents();
        var mqtt = new FakeMqttAccess();

        var host = Host(events, mqtt: mqtt);
        host.With<Reeve.PluginAbstractions.Cluster.IPluginConnectionOwnership>(new FakeOwnership(heldByPeer: true));

        await using var plugin = Plugin(host);
        await plugin.StartAsync(CancellationToken.None);

        await mqtt.Connection.DeliverAsync("frigate/events",
            """{"type":"new","after":{"id":"1.1-a","camera":"terrace","label":"person","score":0.8}}""");

        await Task.Delay(30);
        events.Reported.Should().BeEmpty("another replica holds the lease");
    }

    [Fact]
    public async Task A_command_addressed_here_is_refused_rather_than_silently_swallowed()
    {
        await using var plugin = Plugin(Host());

        var deliver = () => plugin.SendDeviceCommandAsync(
            "camera-somebody-else", "camera.motionDetection.set", "{}", CancellationToken.None);

        await deliver.Should().ThrowAsync<NotSupportedException>(
            "a task that completes is read by the host as a command that went out");
    }

    private static async Task Eventually(Func<bool> condition, string because)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(5);
        }

        condition().Should().BeTrue(because);
    }
}
