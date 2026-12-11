using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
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

    private sealed class Rig : IAsyncDisposable
    {
        private readonly SemaphoreSlim attemptSignal = new(0);
        private int attempts;

        public Rig(Func<int, MqttClientConnectResult> onConnect)
        {
            Time = new ManualTimeProvider();
            var client = Substitute.For<IMqttClient>();
            client.IsConnected.Returns(_ => Connected);
            client.ConnectAsync(Arg.Any<MqttClientOptions>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                try
                {
                    var result = onConnect(attempt);
                    Connected = result.ResultCode == MqttClientConnectResultCode.Success;
                    return Task.FromResult(result);
                }
                finally
                {
                    attemptSignal.Release();
                }
            });
            Connection = new MqttNetConnection(
                new MqttConnectionOptions("test", "localhost", 1883), "client", NullLogger.Instance, null, client, Time);
        }

        public ManualTimeProvider Time { get; }

        public MqttNetConnection Connection { get; }

        public volatile bool Connected;

        public int Attempts => Volatile.Read(ref attempts);

        public Task NextAttemptAsync() => attemptSignal.WaitAsync(TimeSpan.FromSeconds(5));

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }
}
