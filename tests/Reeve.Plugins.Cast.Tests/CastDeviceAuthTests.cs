using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastDeviceAuthTests
{
    private const string ConnectionNamespace = "urn:x-cast:com.google.cast.tp.connection";
    private const string DeviceAuthNamespace = "urn:x-cast:com.google.cast.tp.deviceauth";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMilliseconds(1250);

    private readonly ManualTimeProvider clock = new();
    private readonly WarningLogger logger = new();

    [Fact]
    public async Task CertifiedDevice_IsConnected()
    {
        await using var receiver = new MockCastReceiver(MockDeviceAuth.Certified);
        receiver.Start();
        await using var client = NewClient(receiver, allowUnverified: false);

        await client.StartAsync(CancellationToken.None);
        await ReceivedAsync(receiver, ConnectionNamespace);

        client.IsConnected.Should().BeTrue();
        logger.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MockDeviceAuth.Uncertified, 2, "does not chain")]
    [InlineData(MockDeviceAuth.Silent, 2, "did not answer")]
    [InlineData(MockDeviceAuth.Certified, 30, "TLS certificate")]
    public async Task DeviceFailingAuthentication_IsRejectedBeforeAnyCastTraffic(
        MockDeviceAuth deviceAuth, int tlsValidForDays, string reason)
    {
        await using var receiver = new MockCastReceiver(deviceAuth, TimeSpan.FromDays(tlsValidForDays));
        receiver.Start();
        await using var client = NewClient(receiver, allowUnverified: false);

        await client.StartAsync(CancellationToken.None);
        await ReceivedAsync(receiver, DeviceAuthNamespace);
        if (deviceAuth == MockDeviceAuth.Silent) await LetTheDeadlinePassAsync();
        await LoggedAsync("Rejected", reason);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + FirstRetryDelay);
        clock.Advance(FirstRetryDelay);
        await ReceivedAsync(receiver, DeviceAuthNamespace, times: 2);

        client.IsConnected.Should().BeFalse();
        receiver.ReceivedMessages.Should().NotContain(m => m.Namespace == ConnectionNamespace,
            "a device that has not proven it is certified Cast hardware must not receive commands");
    }

    [Theory]
    [InlineData(MockDeviceAuth.Uncertified)]
    [InlineData(MockDeviceAuth.Silent)]
    public async Task DeviceFailingAuthentication_IsConnectedWhenUnverifiedDevicesAreAllowed(MockDeviceAuth deviceAuth)
    {
        await using var receiver = new MockCastReceiver(deviceAuth);
        receiver.Start();
        await using var client = NewClient(receiver, allowUnverified: true);

        await client.StartAsync(CancellationToken.None);
        await ReceivedAsync(receiver, ConnectionNamespace);

        client.IsConnected.Should().BeTrue();
    }

    [Theory]
    [InlineData(MockDeviceAuth.Uncertified, "does not chain")]
    [InlineData(MockDeviceAuth.Silent, "did not answer")]
    public async Task DeviceAcceptedUnverified_IsLoggedWithTheReason(MockDeviceAuth deviceAuth, string reason)
    {
        await using var receiver = new MockCastReceiver(deviceAuth);
        receiver.Start();
        await using var client = NewClient(receiver, allowUnverified: true);

        await client.StartAsync(CancellationToken.None);
        await ReceivedAsync(receiver, ConnectionNamespace);
        if (deviceAuth == MockDeviceAuth.Silent) await LetTheDeadlinePassAsync();

        await LoggedAsync("Accepted unverified", reason);
    }

    [Fact]
    public async Task CommandWhileTheDeviceIsStillBeingAuthenticated_IsNotSent()
    {
        await using var receiver = new MockCastReceiver(MockDeviceAuth.Silent);
        receiver.Start();
        await using var client = NewClient(receiver, allowUnverified: false);

        await client.StartAsync(CancellationToken.None);
        await ReceivedAsync(receiver, DeviceAuthNamespace);

        var send = () => client.SendReceiverAsync("""{"type":"STOP","requestId":2}""", CancellationToken.None);

        await send.Should().ThrowAsync<InvalidOperationException>();
        receiver.ReceivedMessages.Should().ContainSingle(
            "nothing but the challenge may reach a device that has not answered it");
    }

    private CastChannelClient NewClient(MockCastReceiver receiver, bool allowUnverified) =>
        new("127.0.0.1", receiver.Port, heartbeatSeconds: 60, logger)
        {
            Authenticator = CastTestPki.Default.Authenticator(),
            AllowUnverifiedDevices = allowUnverified,
            ConnectTimeout = ConnectTimeout,
            Clock = clock,
        };

    private async Task LetTheDeadlinePassAsync()
    {
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + ConnectTimeout);
        clock.Advance(ConnectTimeout - TimeSpan.FromMilliseconds(1));
        logger.Warnings.Should().BeEmpty("the device may still answer");
        clock.Advance(TimeSpan.FromMilliseconds(1));
    }

    private static Task ReceivedAsync(MockCastReceiver receiver, string messageNamespace, int times = 1) =>
        receiver.Received.WhenAsync(() => receiver.ReceivedMessages.Count(m => m.Namespace == messageNamespace) >= times);

    private Task LoggedAsync(string outcome, string reason) =>
        logger.Logged.WhenAsync(() => logger.Warnings.Any(w =>
            w.Contains(outcome, StringComparison.Ordinal) && w.Contains(reason, StringComparison.Ordinal)));

    private sealed class WarningLogger : ILogger
    {
        private readonly ConcurrentQueue<string> warnings = new();

        public IReadOnlyCollection<string> Warnings => warnings;

        public Signal Logged { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning) return;
            warnings.Enqueue(formatter(state, exception));
            Logged.Raise();
        }
    }
}
