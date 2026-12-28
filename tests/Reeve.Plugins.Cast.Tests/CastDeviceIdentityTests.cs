using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastDeviceIdentityTests
{
    private const string ConnectionNamespace = "urn:x-cast:com.google.cast.tp.connection";
    private const string DeviceAuthNamespace = "urn:x-cast:com.google.cast.tp.deviceauth";
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMilliseconds(1250);
    private static readonly TimeSpan SecondRetryDelay = TimeSpan.FromMilliseconds(2500);
    private static readonly CastTestPki Other = CastTestPki.Default.AnotherDevice();

    private static readonly DeviceCommand HalfVolume =
        DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Number("mediaplayer.volume", 50));

    private readonly ManualTimeProvider clock = new();
    private readonly FakePluginHostServices host = new();

    private CastPlugin Plugin(bool allowUnverified, string staticDevices = "") => new(
        Guid.NewGuid(),
        new Dictionary<string, string> { ["MdnsEnabled"] = "false", ["AllowUnverifiedDevices"] = allowUnverified.ToString(), ["HeartbeatSeconds"] = "600", ["StaticDevices"] = staticDevices },
        host)
    {
        DeviceAuthenticator = CastTestPki.Default.Authenticator(),
        Clock = clock,
    };

    private static int Count(MockCastReceiver receiver, string messageNamespace) =>
        receiver.ReceivedMessages.Count(m => m.Namespace == messageNamespace && m.DestinationId == "receiver-0");

    private static Task ReceivedAsync(MockCastReceiver receiver, string messageNamespace, int times) =>
        receiver.Received.WhenAsync(() => Count(receiver, messageNamespace) >= times);

    private async Task RetryAsync(TimeSpan delay)
    {
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + delay);
        clock.Advance(delay);
    }

    private static async Task ConnectedAsync(MockCastReceiver receiver, CastPlugin plugin)
    {
        receiver.Start();
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("tv", "127.0.0.1", receiver.Port, "TV");
        await ReceivedAsync(receiver, ConnectionNamespace, 1);
        await receiver.Received.WhenAsync(() => receiver.ReceivedMessages.Any(m => m.DestinationId == "web-1"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_same_device_is_taken_back_after_its_connection_broke(bool allowUnverified)
    {
        await using var receiver = new MockCastReceiver();
        await using var plugin = Plugin(allowUnverified);
        await ConnectedAsync(receiver, plugin);

        receiver.BecomeAnotherDevice(MockDeviceAuth.Certified);
        await RetryAsync(FirstRetryDelay);

        await ReceivedAsync(receiver, ConnectionNamespace, 2);
    }

    [Theory]
    [InlineData(false, MockDeviceAuth.Certified)]
    [InlineData(true, MockDeviceAuth.Certified)]
    public async Task Another_device_at_the_address_gets_nothing_but_the_challenge(bool allowUnverified, MockDeviceAuth auth)
    {
        await using var receiver = new MockCastReceiver();
        await using var plugin = Plugin(allowUnverified);
        await ConnectedAsync(receiver, plugin);

        receiver.BecomeAnotherDevice(auth, Other);
        await RetryAsync(FirstRetryDelay);
        await ReceivedAsync(receiver, DeviceAuthNamespace, 2);
        await RetryAsync(SecondRetryDelay);
        await ReceivedAsync(receiver, DeviceAuthNamespace, 3);

        Count(receiver, ConnectionNamespace).Should().Be(1);
        var play = () => plugin.SendDeviceCommandAsync("tv", HalfVolume, default);
        await play.Should().ThrowAsync<InvalidOperationException>();
        host.DeviceEventSink.AvailabilityChanges.Last().Online.Should().BeFalse();
    }

    [Fact]
    public async Task A_device_whose_proof_cannot_be_read_any_more_is_taken_back_when_unverified_devices_are_allowed()
    {
        await using var receiver = new MockCastReceiver();
        await using var plugin = Plugin(allowUnverified: true);
        await ConnectedAsync(receiver, plugin);

        receiver.BecomeAnotherDevice(MockDeviceAuth.Uncertified);
        await RetryAsync(FirstRetryDelay);

        await ReceivedAsync(receiver, ConnectionNamespace, 2);
    }

    [Fact]
    public async Task A_group_that_discovery_reports_at_its_new_leader_connects_there_at_once()
    {
        await using var leader = new MockCastReceiver();
        await using var newLeader = new MockCastReceiver();
        await using var plugin = Plugin(allowUnverified: false);
        await ConnectedAsync(leader, plugin);
        newLeader.BecomeAnotherDevice(MockDeviceAuth.Certified, Other);
        newLeader.Start();

        await plugin.ConnectToDeviceAsync("tv", "127.0.0.1", newLeader.Port, "TV");

        await ReceivedAsync(newLeader, ConnectionNamespace, 1).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_listed_device_is_whatever_answers_at_the_listed_address(bool allowUnverified)
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        await using var plugin = Plugin(allowUnverified, $"127.0.0.1:{receiver.Port}");
        await plugin.StartAsync(default);
        await receiver.Received.WhenAsync(() => receiver.ReceivedMessages.Any(m => m.DestinationId == "web-1"));

        receiver.BecomeAnotherDevice(MockDeviceAuth.Certified, Other);
        await RetryAsync(FirstRetryDelay);

        await ReceivedAsync(receiver, ConnectionNamespace, 2).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_device_that_discovery_reports_again_at_the_address_is_accepted()
    {
        await using var receiver = new MockCastReceiver();
        await using var plugin = Plugin(allowUnverified: false);
        await ConnectedAsync(receiver, plugin);
        receiver.BecomeAnotherDevice(MockDeviceAuth.Certified, Other);
        await RetryAsync(FirstRetryDelay);
        await ReceivedAsync(receiver, DeviceAuthNamespace, 2);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + SecondRetryDelay);

        await plugin.ConnectToDeviceAsync("tv", "127.0.0.1", receiver.Port, "TV");
        clock.Advance(SecondRetryDelay);

        await ReceivedAsync(receiver, ConnectionNamespace, 2);
    }

    [Fact]
    public async Task A_report_by_discovery_before_the_swap_does_not_accept_another_device()
    {
        await using var receiver = new MockCastReceiver();
        await using var plugin = Plugin(allowUnverified: false);
        await ConnectedAsync(receiver, plugin);
        await plugin.ConnectToDeviceAsync("tv", "127.0.0.1", receiver.Port, "TV");

        receiver.BecomeAnotherDevice(MockDeviceAuth.Certified, Other);
        await RetryAsync(FirstRetryDelay);
        await ReceivedAsync(receiver, DeviceAuthNamespace, 2);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + SecondRetryDelay);

        Count(receiver, ConnectionNamespace).Should().Be(1);
    }
}
