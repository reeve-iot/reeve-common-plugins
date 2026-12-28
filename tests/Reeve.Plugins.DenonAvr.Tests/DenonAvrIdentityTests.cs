using System.Net;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.DLNA.Tests;
using Xunit;

namespace Reeve.Plugins.DenonAvr.Tests;

public class DenonAvrIdentityTests
{
    private static readonly DeviceCommand PowerOn = TestHost.Command(DeviceCommandValue.Toggle("mediaplayer.isOn", true));

    private static void BecomeAWebServer(FakeReceiver receiver) => receiver.Intercept = (_, _) =>
        Task.FromResult<HttpResponseMessage?>(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html><body>Welcome</body></html>") });

    [Theory]
    [InlineData("AVC-X3700H", 8080, false)]
    [InlineData("AVC-X3700H", 8080, true)]
    [InlineData("AVR-X4100W", 80, false)]
    [InlineData("AVR-X4100W", 80, true)]
    [InlineData("AVR-3312", 80, false)]
    [InlineData("AVR-3312", 80, true)]
    public async Task A_command_is_not_sent_to_a_web_server_that_took_the_address(string model, int port, bool noticed)
    {
        var receiver = new RecordedReceiver(model, port);
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;
        BecomeAWebServer(receiver);
        if (noticed) await plugin.TriggerResyncAsync(default);

        var act = () => plugin.SendDeviceCommandAsync("main", PowerOn, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
        receiver.Requests.Should().NotContain(r => r.PathAndQuery.Contains("formiPhoneApp"));
    }

    [Fact]
    public async Task A_command_is_not_sent_while_the_receiver_identifies_itself_but_reports_no_state()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;
        receiver.Intercept = (request, _) => Task.FromResult(
            request.PathAndQuery == "/goform/AppCommand.xml" ? new HttpResponseMessage(HttpStatusCode.NotFound) : null);
        await plugin.TriggerResyncAsync(default);

        var act = () => plugin.SendDeviceCommandAsync("main", PowerOn, default);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not online*not sent*");
        receiver.Requests.Should().NotContain(r => r.PathAndQuery.Contains("formiPhoneApp"));
    }

    public static TheoryData<bool, string> ReceiversWithNetworkAudio => new()
    {
        { false, "/goform/Deviceinfo.xml" },
        { true, "/goform/formMainZone_MainZoneXml.xml" },
    };

    [Theory]
    [MemberData(nameof(ReceiversWithNetworkAudio))]
    public async Task Commands_within_a_second_share_one_check_of_the_receiver(bool older, string document)
    {
        var clock = new ManualTimeProvider();
        FakeReceiver receiver = older ? new RecordedReceiver("AVR-3312", 80) : new ScriptedReceiver { Source = "NET" };
        await using var plugin = await WithClockAsync(receiver, clock);
        clock.Advance(TimeSpan.FromSeconds(1));
        receiver.Intercept = (request, _) => request.PathAndQuery.Contains("formiPhoneApp", StringComparison.Ordinal)
            || request.PathAndQuery == document
                ? Task.FromResult<HttpResponseMessage?>(null)
                : Task.FromException<HttpResponseMessage?>(new InvalidOperationException("no reading during the commands"));
        receiver.ForgetRequests();
        var play = TestHost.Command(DeviceCommandValue.Enum("mediaplayer.command", MediaPlayerCommandTokens.Play));

        for (var sent = 0; sent < 5; sent++) await plugin.SendDeviceCommandAsync("main", play, default);
        receiver.Requests.Count(r => r.PathAndQuery == document).Should().Be(1);

        clock.Advance(TimeSpan.FromSeconds(1));
        await plugin.SendDeviceCommandAsync("main", play, default);
        receiver.Requests.Count(r => r.PathAndQuery == document).Should().Be(2);
        receiver.Requests.Count(r => r.PathAndQuery.EndsWith("NS9A", StringComparison.Ordinal)).Should().Be(6);
    }

    [Fact]
    public async Task A_check_is_not_reused_after_its_second_or_after_a_failed_command()
    {
        var clock = new ManualTimeProvider();
        var receiver = new ScriptedReceiver();
        await using var plugin = await WithClockAsync(receiver, clock);
        await SetVolumeAsync(plugin, 20);

        receiver.Intercept = (request, _) => Task.FromResult(
            request.PathAndQuery.Contains("formiPhoneApp", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : null);
        var refused = () => SetVolumeAsync(plugin, 21);
        await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage("*refused*");
        receiver.ForgetRequests();
        await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage("*refused*");
        receiver.Requests.Should().Contain(r => r.PathAndQuery == "/goform/Deviceinfo.xml");

        receiver.Intercept = null;
        await SetVolumeAsync(plugin, 22);
        receiver.MacAddress = "0006780000FF";
        clock.Advance(TimeSpan.FromSeconds(1));
        receiver.ForgetRequests();
        var other = () => SetVolumeAsync(plugin, 23);
        await other.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
        receiver.Requests.Should().NotContain(r => r.PathAndQuery.Contains("formiPhoneApp"));
    }

    private static async Task<DenonAvrPlugin> WithClockAsync(FakeReceiver receiver, ManualTimeProvider clock)
    {
        var plugin = new DenonAvrPlugin(
            Guid.NewGuid(), TestHost.Config(), new FakePluginHostServices().With<IHttpEgress>(receiver))
        {
            Clock = clock,
            ReadBackInterval = TimeSpan.Zero,
        };
        await plugin.StartAsync(default);
        await plugin.TriggerResyncAsync(default);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + TimeSpan.FromSeconds(3600));
        return plugin;
    }

    private static Task SetVolumeAsync(DenonAvrPlugin plugin, double volume) => plugin.SendDeviceCommandAsync(
        "main", TestHost.Command(DeviceCommandValue.Number("mediaplayer.volume", volume)), default);

    [Fact]
    public async Task A_receiver_that_takes_the_address_during_a_reading_is_not_shown()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, host) = await TestHost.StartAsync(receiver);
        await using var _ = plugin;
        receiver.Intercept = (request, _) =>
        {
            if (request.PathAndQuery != "/goform/AppCommand.xml") return Task.FromResult<HttpResponseMessage?>(null);
            receiver.MacAddress = "0006780000FF";
            receiver.Volume = "-1.0";
            return Task.FromResult<HttpResponseMessage?>(null);
        };

        await plugin.TriggerResyncAsync(default);

        host.Latest("main").Volume.Should().Be(45);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_receiver_at_the_address_is_neither_controlled_nor_shown(bool throughAnOutage)
    {
        var receiver = new ScriptedReceiver();
        var (plugin, host) = await TestHost.StartAsync(receiver);
        await using var _ = plugin;
        if (throughAnOutage)
        {
            receiver.Unreachable = true;
            await plugin.TriggerResyncAsync(default);
            receiver.Unreachable = false;
        }

        receiver.MacAddress = "0006780000FF";
        receiver.ModelName = "SR6012";
        receiver.Volume = "-1.0";
        var act = () => plugin.SendDeviceCommandAsync("main", PowerOn, default);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
        await plugin.TriggerResyncAsync(default);

        receiver.Requests.Should().NotContain(r => r.PathAndQuery.Contains("formiPhoneApp"));
        host.Latest("main").Volume.Should().Be(45);
        host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeFalse();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        plugin.GetHealth().Message.Should().Contain("SR6012").And.Contain("0006780000FF")
            .And.Contain("AVR-X2700H 'Cinema'").And.Contain("0005CD000001");
    }

    [Fact]
    public async Task A_receiver_that_does_not_identify_itself_does_not_replace_one_that_did()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, host) = await TestHost.StartAsync(receiver);
        await using var _ = plugin;
        var older = new RecordedReceiver("AVR-3312", 80);
        using var legacy = older.CreateHttpClient();
        receiver.Intercept = async (request, ct) => request.Method == "GET"
            ? await legacy.GetAsync($"http://192.0.2.40:{request.Port}{request.PathAndQuery}", ct)
            : new HttpResponseMessage(HttpStatusCode.NotFound);

        await plugin.TriggerResyncAsync(default);
        await plugin.TriggerResyncAsync(default);

        plugin.GetHealth().Message.Should().Contain("does not identify itself");
        host.Latest("main").Volume.Should().Be(45);
    }

    [Fact]
    public async Task The_same_receiver_is_taken_back_and_its_source_list_follows_its_device_information()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, host) = await TestHost.StartAsync(receiver);
        await using var _ = plugin;
        receiver.MacAddress = "0006780000FF";
        await plugin.TriggerResyncAsync(default);

        receiver.MacAddress = "0005CD000001";
        await plugin.TriggerResyncAsync(default);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);

        receiver.NetworkFunction = "AUX1";
        await plugin.TriggerResyncAsync(default);
        await plugin.TriggerResyncAsync(default);
        host.Discovered("main").Command.Should().BeNull();
    }
}
