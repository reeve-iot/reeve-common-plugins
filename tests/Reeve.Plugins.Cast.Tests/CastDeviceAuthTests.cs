using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastDeviceAuthTests
{
    private const string ConnectionNamespace = "urn:x-cast:com.google.cast.tp.connection";
    private const string DeviceAuthNamespace = "urn:x-cast:com.google.cast.tp.deviceauth";

    [Fact]
    public async Task CertifiedDevice_IsConnected()
    {
        await using var receiver = new MockCastReceiver(MockDeviceAuth.Certified);
        receiver.Start();
        var logger = new WarningLogger();
        await using var client = NewClient(receiver, logger, allowUnverified: false);

        await client.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => client.IsConnected, "the certified device to be connected");

        receiver.ReceivedMessages.Should().Contain(m => m.Namespace == ConnectionNamespace);
        logger.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(MockDeviceAuth.Uncertified, "does not chain")]
    [InlineData(MockDeviceAuth.Silent, "did not answer")]
    public async Task DeviceFailingAuthentication_IsRejectedBeforeAnyCastTraffic(MockDeviceAuth deviceAuth, string reason)
    {
        await using var receiver = new MockCastReceiver(deviceAuth);
        receiver.Start();
        var logger = new WarningLogger();
        await using var client = NewClient(receiver, logger, allowUnverified: false);

        await client.StartAsync(CancellationToken.None);
        await WaitUntilAsync(
            () => receiver.ReceivedMessages.Count(m => m.Namespace == DeviceAuthNamespace) >= 2,
            "the client to retry after the rejection");

        client.IsConnected.Should().BeFalse();
        receiver.ReceivedMessages.Should().NotContain(m => m.Namespace == ConnectionNamespace,
            "a device that has not proven it is certified Cast hardware must not receive commands");
        logger.Warnings.Should().Contain(w => w.Contains("Rejected", StringComparison.Ordinal) && w.Contains(reason, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(MockDeviceAuth.Uncertified)]
    [InlineData(MockDeviceAuth.Silent)]
    public async Task DeviceFailingAuthentication_IsConnectedWhenUnverifiedDevicesAreAllowed(MockDeviceAuth deviceAuth)
    {
        await using var receiver = new MockCastReceiver(deviceAuth);
        receiver.Start();
        var logger = new WarningLogger();
        await using var client = NewClient(receiver, logger, allowUnverified: true);

        await client.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => client.IsConnected, "the unverified device to be connected");

        receiver.ReceivedMessages.Should().Contain(m => m.Namespace == ConnectionNamespace);
    }

    [Fact]
    public async Task UncertifiedDeviceAcceptedUnverified_IsLogged()
    {
        await using var receiver = new MockCastReceiver(MockDeviceAuth.Uncertified);
        receiver.Start();
        var logger = new WarningLogger();
        await using var client = NewClient(receiver, logger, allowUnverified: true);

        await client.StartAsync(CancellationToken.None);

        await WaitUntilAsync(
            () => logger.Warnings.Any(w => w.Contains("Accepted unverified", StringComparison.Ordinal)),
            "the unverified acceptance to be logged");
    }

    private static CastChannelClient NewClient(MockCastReceiver receiver, ILogger logger, bool allowUnverified) =>
        new("127.0.0.1", receiver.Port, heartbeatSeconds: 5, logger)
        {
            Authenticator = CastTestPki.Default.Authenticator(),
            AllowUnverifiedDevices = allowUnverified,
            ConnectTimeout = TimeSpan.FromMilliseconds(500),
        };

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition() && DateTimeOffset.UtcNow < deadline) await Task.Delay(20);
        condition().Should().BeTrue($"expected {what}");
    }

    private sealed class WarningLogger : ILogger
    {
        private readonly ConcurrentQueue<string> warnings = new();

        public IReadOnlyCollection<string> Warnings => warnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) warnings.Enqueue(formatter(state, exception));
        }
    }
}
