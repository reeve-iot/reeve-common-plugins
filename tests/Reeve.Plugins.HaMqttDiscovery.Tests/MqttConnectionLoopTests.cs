using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Formatter;
using NSubstitute;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class MqttConnectionLoopTests
{
    private static readonly TimeSpan PastFirstBackoff = TimeSpan.FromSeconds(11);

    [Fact]
    public async Task A_failed_connect_is_retried_after_a_backoff()
    {
        await using var rig = new Rig(attempt => attempt == 1
            ? throw new InvalidOperationException("broker unreachable")
            : new MqttClientConnectResult());

        await rig.Connection.ConnectAsync(CancellationToken.None);
        await rig.NextAttemptAsync();
        await rig.Time.WhenAnyTimerArmedAsync();
        rig.Attempts.Should().Be(1);

        rig.Time.Advance(PastFirstBackoff);
        await rig.NextAttemptAsync();

        rig.Attempts.Should().Be(2);
        rig.Connection.IsConnected.Should().BeTrue();
    }

    [Fact]
    public async Task A_refused_connection_is_retried_after_a_backoff()
    {
        await using var rig = new Rig(attempt => attempt == 1
            ? new MqttClientConnectResult { ResultCode = MqttClientConnectResultCode.NotAuthorized }
            : new MqttClientConnectResult());

        await rig.Connection.ConnectAsync(CancellationToken.None);
        await rig.NextAttemptAsync();
        await rig.Time.WhenAnyTimerArmedAsync();

        rig.Time.Advance(PastFirstBackoff);
        await rig.NextAttemptAsync();

        rig.Attempts.Should().Be(2);
    }

    [Theory]
    [InlineData(MqttClientConnectResultCode.NotAuthorized, nameof(MqttConnectRefusal.Login))]
    [InlineData(MqttClientConnectResultCode.BadUserNameOrPassword, nameof(MqttConnectRefusal.Login))]
    [InlineData(MqttClientConnectResultCode.UnsupportedProtocolVersion, nameof(MqttConnectRefusal.ProtocolVersion))]
    [InlineData((MqttClientConnectResultCode)1, nameof(MqttConnectRefusal.ProtocolVersion))]
    [InlineData(MqttClientConnectResultCode.ServerUnavailable, nameof(MqttConnectRefusal.None))]
    public async Task A_refused_login_or_version_is_told_apart_from_other_failures_and_only_until_the_next_attempt(
        MqttClientConnectResultCode refusal, string expected)
    {
        await using var rig = new Rig(attempt => attempt switch
        {
            1 or 3 => new MqttClientConnectResult { ResultCode = refusal },
            2 => throw new InvalidOperationException("broker unreachable"),
            _ => new MqttClientConnectResult(),
        });
        await rig.Connection.ConnectAsync(CancellationToken.None);

        foreach (var refused in new[] { expected, nameof(MqttConnectRefusal.None), expected, nameof(MqttConnectRefusal.None) })
        {
            await rig.NextAttemptAsync();
            await rig.Time.WhenAnyTimerArmedAsync();
            rig.Connection.ConnectRefusal.ToString().Should().Be(refused);
            rig.Time.Advance(TimeSpan.FromSeconds(66));
        }
    }

    [Fact]
    public async Task A_login_that_stays_refused_is_tried_ever_more_rarely()
    {
        await using var rig = new Rig(_ => new MqttClientConnectResult { ResultCode = MqttClientConnectResultCode.NotAuthorized });
        await rig.Connection.ConnectAsync(CancellationToken.None);

        var waits = new List<TimeSpan>();
        for (var i = 0; i < 8; i++)
        {
            await rig.NextAttemptAsync();
            await rig.Time.WhenAnyTimerArmedAsync();
            var wait = rig.Time.NextDueAt!.Value - rig.Time.GetUtcNow();
            waits.Add(wait);
            rig.Time.Advance(wait);
        }

        waits[0].Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(5));
        waits[^1].Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(60));
    }

    [Theory]
    [InlineData(false, MqttProtocolVersion.V311)]
    [InlineData(true, MqttProtocolVersion.V500)]
    public async Task The_client_speaks_the_version_the_setting_names(bool useMqtt5, MqttProtocolVersion expected)
    {
        await using var rig = new Rig(_ => new MqttClientConnectResult(), useMqtt5);

        await rig.Connection.ConnectAsync(CancellationToken.None);
        await rig.NextAttemptAsync();

        rig.Options!.ProtocolVersion.Should().Be(expected);
    }

    [Theory]
    [InlineData(MqttClientPublishReasonCode.NotAuthorized, true)]
    [InlineData(MqttClientPublishReasonCode.Success, false)]
    [InlineData(MqttClientPublishReasonCode.NoMatchingSubscribers, false)]
    public async Task A_message_the_broker_does_not_allow_fails(MqttClientPublishReasonCode answer, bool fails)
    {
        await using var rig = new Rig(_ => new MqttClientConnectResult(), useMqtt5: true);
        rig.Client.PublishAsync(Arg.Any<MqttApplicationMessage>(), Arg.Any<CancellationToken>())
            .Returns(new MqttClientPublishResult(null, answer, string.Empty, []));

        var publish = () => rig.Connection.PublishAsync(new MqttOutboundMessage("a/set", "ON", MqttReliability.AtLeastOnce), CancellationToken.None);

        if (fails) await publish.Should().ThrowAsync<MqttPublishRefusedException>().WithMessage("*NotAuthorized*");
        else await publish.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Refused_subscriptions_are_counted_until_the_broker_grants_them_or_they_are_dropped()
    {
        var refused = new HashSet<string> { "a", "b", "c" };
        await using var rig = new Rig(_ => new MqttClientConnectResult());
        rig.Client.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var filter = call.Arg<MqttClientSubscribeOptions>().TopicFilters.Single();
            var code = refused.Contains(filter.Topic) ? MqttClientSubscribeResultCode.NotAuthorized : MqttClientSubscribeResultCode.GrantedQoS1;
            return new MqttClientSubscribeResult(0, [new MqttClientSubscribeResultItem(filter, code)], string.Empty, []);
        });
        rig.Connected = true;
        Task SubscribeAsync(string filter) => rig.Connection.SubscribeAsync(
            new MqttSubscription(filter, MqttReliability.AtLeastOnce, (_, _) => Task.CompletedTask), CancellationToken.None);

        await SubscribeAsync("granted");
        foreach (var filter in refused)
            await FluentActions.Awaiting(() => SubscribeAsync(filter)).Should().ThrowAsync<InvalidOperationException>();
        rig.Connection.RefusedSubscriptions.Should().Be(3);

        refused.Remove("a");
        await SubscribeAsync("a");
        await rig.Connection.UnsubscribeAsync("b", CancellationToken.None);

        rig.Connection.RefusedSubscriptions.Should().Be(1);
    }

    [Fact]
    public async Task A_connection_that_drops_before_it_is_stable_waits_before_reconnecting()
    {
        await using var rig = new Rig(_ => new MqttClientConnectResult());

        await rig.Connection.ConnectAsync(CancellationToken.None);
        await rig.NextAttemptAsync();
        await rig.Time.WhenAnyTimerArmedAsync();

        rig.Connected = false;
        rig.Time.Advance(TimeSpan.FromSeconds(6));
        await rig.Time.WhenAnyTimerArmedAsync();
        rig.Attempts.Should().Be(1);

        rig.Time.Advance(PastFirstBackoff);
        await rig.NextAttemptAsync();

        rig.Attempts.Should().Be(2);
    }

    [Fact]
    public async Task A_connection_that_was_stable_reconnects_without_waiting()
    {
        await using var rig = new Rig(_ => new MqttClientConnectResult());

        await rig.Connection.ConnectAsync(CancellationToken.None);
        await rig.NextAttemptAsync();
        await rig.Time.WhenAnyTimerArmedAsync();

        rig.Connected = false;
        rig.Time.Advance(TimeSpan.FromSeconds(40));
        await rig.NextAttemptAsync();

        rig.Attempts.Should().Be(2);
    }

    [Fact]
    public async Task A_connection_that_stays_up_does_not_reconnect()
    {
        await using var rig = new Rig(_ => new MqttClientConnectResult());

        await rig.Connection.ConnectAsync(CancellationToken.None);
        await rig.NextAttemptAsync();
        await rig.Time.WhenAnyTimerArmedAsync();

        rig.Time.Advance(TimeSpan.FromSeconds(40));
        await rig.Time.WhenAnyTimerArmedAsync();

        rig.Attempts.Should().Be(1);
    }

    [Fact]
    public async Task A_dropped_link_that_returns_at_once_is_not_reported_lost()
    {
        await using var rig = new Rig(_ => new MqttClientConnectResult());
        await DropAfterStableConnectionAsync(rig);

        await rig.NextAttemptAsync();
        await rig.Time.WhenAnyTimerArmedAsync();

        rig.LinkReports.Should().BeEmpty();
    }

    [Fact]
    public async Task A_link_that_cannot_be_restored_is_reported_lost_once_and_restored_before_the_subscriptions()
    {
        await using var rig = new Rig(attempt => attempt is 2 or 3
            ? throw new InvalidOperationException("broker unreachable")
            : new MqttClientConnectResult());
        await rig.Connection.SubscribeAsync(new MqttSubscription("a", MqttReliability.AtLeastOnce, (_, _) => Task.CompletedTask), CancellationToken.None);
        rig.Client.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            rig.LinkReports.Enqueue("subscribed");
            return new MqttClientSubscribeResult(0, [], string.Empty, []);
        });
        await DropAfterStableConnectionAsync(rig);

        for (var attempt = 2; attempt <= 4; attempt++)
        {
            await rig.NextAttemptAsync();
            await rig.Time.WhenAnyTimerArmedAsync();
            if (attempt < 4) rig.LinkReports.Should().Equal("lost");
            rig.Time.Advance(TimeSpan.FromSeconds(16));
        }

        rig.LinkReports.Should().Equal("lost", "restored", "subscribed");
    }

    private static async Task DropAfterStableConnectionAsync(Rig rig)
    {
        await rig.Connection.ConnectAsync(CancellationToken.None);
        await rig.NextAttemptAsync();
        await rig.Time.WhenAnyTimerArmedAsync();
        rig.LinkReports.Clear();
        rig.Connected = false;
        rig.Time.Advance(TimeSpan.FromSeconds(40));
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly SemaphoreSlim attemptSignal = new(0);
        private int attempts;

        public Rig(Func<int, MqttClientConnectResult> onConnect, bool useMqtt5 = false)
        {
            Time = new ManualTimeProvider();
            var client = Substitute.For<IMqttClient>();
            Client = client;
            client.IsConnected.Returns(_ => Connected);
            Func<MqttClientConnectedEventArgs, Task>? connected = null;
            client.When(c => c.ConnectedAsync += Arg.Any<Func<MqttClientConnectedEventArgs, Task>>())
                .Do(call => connected = call.Arg<Func<MqttClientConnectedEventArgs, Task>>());
            client.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                Options = call.Arg<MqttClientOptions>();
                var attempt = Interlocked.Increment(ref attempts);
                try
                {
                    var result = onConnect(attempt);
                    Connected = result.ResultCode == MqttClientConnectResultCode.Success;
                    if (Connected && connected is not null) await connected(new MqttClientConnectedEventArgs(result));
                    return result;
                }
                finally
                {
                    attemptSignal.Release();
                }
            });
            Connection = new MqttNetConnection(
                new MqttConnectionOptions("test", "localhost", 1883, UseMqtt5: useMqtt5,
                    LinkLost: _ => ReportAsync("lost"), LinkRestored: _ => ReportAsync("restored")), "client", NullLogger.Instance, null, client, Time);
        }

        public System.Collections.Concurrent.ConcurrentQueue<string> LinkReports { get; } = new();

        private Task ReportAsync(string change)
        {
            LinkReports.Enqueue(change);
            return Task.CompletedTask;
        }

        public ManualTimeProvider Time { get; }

        public MqttNetConnection Connection { get; }

        public IMqttClient Client { get; }

        public MqttClientOptions? Options { get; private set; }

        public volatile bool Connected;

        public int Attempts => Volatile.Read(ref attempts);

        public Task NextAttemptAsync() => attemptSignal.WaitAsync(TimeSpan.FromSeconds(5));

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }
}
