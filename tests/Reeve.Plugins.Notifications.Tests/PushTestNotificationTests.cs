using AwesomeAssertions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Notifications;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Reeve.Plugins.Notifications.Tests;

public sealed class PushTestNotificationTests
{
    private static readonly Guid User = Guid.NewGuid();

    [Fact]
    public async Task Fcm_test_asks_for_a_user_when_none_is_given()
    {
        var plugin = CreatePlugin(
            new Dictionary<string, string> { ["FcmServiceAccountJson"] = ServiceAccountJson() },
            new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)),
            devices: []);

        var results = await plugin.TestNotificationAsync("Title", "Message");

        var fcm = results.Should().ContainSingle(r => r.ChannelName == "FCM").Subject;
        fcm.Success.Should().BeFalse();
        fcm.ErrorMessage.Should().Contain("requires a valid userId");
    }

    [Fact]
    public async Task Apns_test_asks_for_a_user_when_none_is_given()
    {
        var plugin = CreatePlugin(ApnsConfig(), new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)), devices: []);

        var results = await plugin.TestNotificationAsync("Title", "Message");

        var apns = results.Should().ContainSingle(r => r.ChannelName == "APNs").Subject;
        apns.Success.Should().BeFalse();
        apns.ErrorMessage.Should().Contain("requires a valid userId");
    }

    [Fact]
    public async Task Send_reports_every_push_channel_as_failed_when_the_device_lookup_fails()
    {
        var push = Substitute.For<IPushDeviceAccess>();
        var config = ApnsConfig();
        config["FcmServiceAccountJson"] = ServiceAccountJson();
        var plugin = CreatePlugin(config, new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)), devices: [], push: push);
        push.GetPushDevicesAsync(User, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<PushDeviceInfo>>(_ => throw new InvalidOperationException("directory down"));

        var act = () => plugin.SendNotificationAsync("Title", "Message", userId: User);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("FCM: directory down").And.Contain("APNs: directory down");
    }

    [Fact]
    public async Task Fcm_test_fails_when_the_user_has_no_registered_device()
    {
        var plugin = CreatePlugin(
            new Dictionary<string, string> { ["FcmServiceAccountJson"] = ServiceAccountJson() },
            new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)),
            devices: []);

        var results = await plugin.TestNotificationAsync("Title", "Message", userId: User);

        var fcm = results.Should().ContainSingle(r => r.ChannelName == "FCM").Subject;
        fcm.Success.Should().BeFalse();
        fcm.ErrorMessage.Should().Contain("no registered push device");
    }

    [Fact]
    public async Task Fcm_test_fails_when_the_service_account_cannot_sign_in()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var plugin = CreatePlugin(
            new Dictionary<string, string> { ["FcmServiceAccountJson"] = ServiceAccountJson() },
            handler,
            devices: [new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "Android", Token = "t1" }]);

        var results = await plugin.TestNotificationAsync("Title", "Message", userId: User);

        results.Should().ContainSingle(r => r.ChannelName == "FCM").Which.Success.Should().BeFalse();
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task Apns_test_fails_when_a_required_field_is_missing()
    {
        var plugin = CreatePlugin(
            new Dictionary<string, string> { ["ApnsTeamId"] = "TEAM123456" },
            new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)),
            devices: [IosDevice()]);

        var results = await plugin.TestNotificationAsync("Title", "Message", userId: User);

        var apns = results.Should().ContainSingle(r => r.ChannelName == "APNs").Subject;
        apns.Success.Should().BeFalse();
        apns.ErrorMessage.Should().Contain("P8 key");
    }

    [Fact]
    public async Task Apns_test_fails_when_the_user_has_no_ios_device()
    {
        var plugin = CreatePlugin(
            ApnsConfig(),
            new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)),
            devices: [new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "Android", Token = "t1" }]);

        var results = await plugin.TestNotificationAsync("Title", "Message", userId: User);

        results.Should().ContainSingle(r => r.ChannelName == "APNs").Which.Success.Should().BeFalse();
    }

    [Fact]
    public async Task Apns_test_fails_when_apple_refuses_the_notification()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"reason":"BadDeviceToken"}"""),
        });
        var plugin = CreatePlugin(ApnsConfig(), handler, devices: [IosDevice()]);

        var results = await plugin.TestNotificationAsync("Title", "Message", userId: User);

        var apns = results.Should().ContainSingle(r => r.ChannelName == "APNs").Subject;
        apns.Success.Should().BeFalse();
        apns.ErrorMessage.Should().Contain("BadDeviceToken");
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task Apns_test_succeeds_when_apple_accepts_the_notification()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var plugin = CreatePlugin(ApnsConfig(), handler, devices: [IosDevice()]);

        var results = await plugin.TestNotificationAsync("Title", "Message", userId: User);

        results.Should().ContainSingle(r => r.ChannelName == "APNs").Which.Success.Should().BeTrue();
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task A_refused_push_on_the_send_path_throws_naming_apns()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.BadRequest));
        var plugin = CreatePlugin(ApnsConfig(), handler, devices: [IosDevice()]);

        var send = () => plugin.SendNotificationAsync("Title", "Message", userId: User);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("APNs");
    }

    [Fact]
    public async Task An_accepted_push_on_the_send_path_returns()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var plugin = CreatePlugin(ApnsConfig(), handler, devices: [IosDevice()]);

        await plugin.SendNotificationAsync("Title", "Message", userId: User);

        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task A_push_channel_with_no_device_to_reach_does_not_fail_a_webhook_that_delivered()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var config = ApnsConfig();
        config["WebhookUrl"] = "https://example.com/webhook";
        var plugin = CreatePlugin(config, handler, devices: [new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "Android", Token = "t1" }]);

        await plugin.SendNotificationAsync("Title", "Message", userId: User);

        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task A_push_only_send_to_a_user_without_a_device_throws()
    {
        var plugin = CreatePlugin(ApnsConfig(), new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)), devices: []);

        var send = () => plugin.SendNotificationAsync("Title", "Message", userId: User);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("no registered device");
    }

    [Fact]
    public async Task With_apns_configured_an_ios_device_is_sent_through_apns_only()
    {
        var handler = new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK));
        var config = ApnsConfig();
        config["FcmServiceAccountJson"] = ServiceAccountJson();
        var plugin = CreatePlugin(config, handler, devices: [IosDevice()]);

        await plugin.SendNotificationAsync("Title", "Message", userId: User);

        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task A_failed_fcm_push_on_the_send_path_throws_naming_fcm()
    {
        var plugin = CreatePlugin(
            new Dictionary<string, string> { ["FcmServiceAccountJson"] = ServiceAccountJson() },
            new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)),
            devices: [new PushDeviceInfo { Id = Guid.NewGuid(), Platform = "Android", Token = "t1" }]);

        var send = () => plugin.SendNotificationAsync("Title", "Message", userId: User);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("FCM");
    }

    [Fact]
    public async Task An_unregistered_apns_device_is_removed_without_failing_the_send()
    {
        var handler = new PerTokenHandler(new() { ["gone"] = HttpStatusCode.Gone, ["live"] = HttpStatusCode.OK });
        var device = IosDevice("gone");
        var push = Substitute.For<IPushDeviceAccess>();
        var plugin = CreatePlugin(ApnsConfig(), handler, devices: [device, IosDevice("live")], push: push);

        await plugin.SendNotificationAsync("Title", "Message", userId: User);

        await push.Received(1).DeletePushDeviceAsync(device.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failing_device_next_to_an_unregistered_one_still_fails_the_send()
    {
        var handler = new PerTokenHandler(new() { ["gone"] = HttpStatusCode.Gone, ["down"] = HttpStatusCode.ServiceUnavailable });
        var plugin = CreatePlugin(ApnsConfig(), handler, devices: [IosDevice("gone"), IosDevice("down")]);

        var send = () => plugin.SendNotificationAsync("Title", "Message", userId: User);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("APNs").And.Contain("503");
    }

    [Fact]
    public async Task An_unregistered_device_next_to_one_that_took_the_push_does_not_fail_the_send()
    {
        var handler = new PerTokenHandler(new() { ["gone"] = HttpStatusCode.Gone, ["live"] = HttpStatusCode.OK });
        var plugin = CreatePlugin(ApnsConfig(), handler, devices: [IosDevice("gone"), IosDevice("live")]);

        await plugin.SendNotificationAsync("Title", "Message", userId: User);

        handler.Calls.Should().Be(2);
    }

    [Fact]
    public async Task A_push_only_send_whose_every_device_is_unregistered_throws()
    {
        var plugin = CreatePlugin(ApnsConfig(), new FakeHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.Gone)), devices: [IosDevice()]);

        var send = () => plugin.SendNotificationAsync("Title", "Message", userId: User);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("unregistered");
    }

    private sealed class PerTokenHandler(Dictionary<string, HttpStatusCode> statusByToken) : HttpMessageHandler
    {
        private int calls;

        public int Calls => calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            var token = request.RequestUri!.Segments[^1];
            return Task.FromResult(new HttpResponseMessage(statusByToken[token]) { Content = new StringContent("{}") });
        }
    }

    private static NotificationsPlugin CreatePlugin(
        Dictionary<string, string> config,
        HttpMessageHandler handler,
        IReadOnlyList<PushDeviceInfo> devices,
        CapturingLogger? logger = null,
        IPushDeviceAccess? push = null)
    {
        logger ??= new CapturingLogger();
        var client = new HttpClient(handler);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        push ??= Substitute.For<IPushDeviceAccess>();
        push.GetPushDevicesAsync(User, Arg.Any<CancellationToken>()).Returns(devices);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPushDeviceAccess>().Returns(push);
        var egress = new TestHttpEgress(factory);
        return new NotificationsPlugin(
            Guid.NewGuid(),
            config,
            logger,
            new WebhookNotifier(egress, logger),
            new SmtpNotifier(logger),
            new FcmNotifier(egress, logger),
            new ApnsNotifier(egress, logger),
            host);
    }

    private static PushDeviceInfo IosDevice(string token = "ios-token") => new() { Id = Guid.NewGuid(), Platform = "iOS", Token = token };

    private static Dictionary<string, string> ApnsConfig()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new Dictionary<string, string>
        {
            ["ApnsP8Key"] = Convert.ToBase64String(key.ExportPkcs8PrivateKey()),
            ["ApnsKeyId"] = "KEY1234567",
            ["ApnsTeamId"] = "TEAM123456",
            ["ApnsBundleId"] = "com.example.app",
        };
    }

    private static string ServiceAccountJson() => JsonSerializer.Serialize(new
    {
        type = "service_account",
        project_id = "test-project",
        private_key_id = "key-123",
        private_key = "-----BEGIN RSA PRIVATE KEY-----\nNOTAKEY\n-----END RSA PRIVATE KEY-----\n",
        client_email = "sa@test-project.iam.gserviceaccount.com",
        client_id = "123456789",
        token_uri = "https://oauth2.googleapis.com/token",
    });
}
