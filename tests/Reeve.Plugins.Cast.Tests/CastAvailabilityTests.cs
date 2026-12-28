using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastAvailabilityTests
{
    private const string ConnectionNamespace = "urn:x-cast:com.google.cast.tp.connection";
    private static readonly TimeSpan FenceInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromMilliseconds(1250);
    private static readonly CastTestPki Other = CastTestPki.Default.AnotherDevice();

    private readonly ManualTimeProvider clock = new();
    private readonly SingleLease lease = new();
    private readonly ConcurrentQueue<bool> reported = new();
    private readonly ConcurrentQueue<bool> calls = new();
    private readonly Signal reports = new();
    private Func<bool, Task> onReport = _ => Task.CompletedTask;
    private int states;

    private CastPlugin Plugin(bool withLease = true)
    {
        var sink = Substitute.For<IDeviceEventSink>();
        sink.DeviceAvailabilityChangedAsync(default!, default, default).ReturnsForAnyArgs(async call =>
        {
            var online = call.ArgAt<bool>(1);
            calls.Enqueue(online);
            reports.Raise();
            await onReport(online);
            reported.Enqueue(online);
            reports.Raise();
        });
        sink.DeviceStateChangedAsync(default!, default(CanonicalDevice)!, default, default).ReturnsForAnyArgs(_ =>
        {
            Interlocked.Increment(ref states);
            reports.Raise();
            return Task.CompletedTask;
        });
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.DeviceEvents.Returns(sink);
        host.TryGet<IPluginConnectionOwnership>().Returns(withLease ? lease : null);
        return new CastPlugin(
            Guid.NewGuid(), new Dictionary<string, string> { ["MdnsEnabled"] = "false", ["HeartbeatSeconds"] = "600" }, host)
        {
            DeviceAuthenticator = CastTestPki.Default.Authenticator(),
            Clock = clock,
            OwnershipFenceInterval = FenceInterval,
        };
    }

    private Task ReportedAsync(int times) => reports.WhenAsync(() => reported.Count >= times);

    private static Task ReadyAsync(MockCastReceiver receiver, int times) => receiver.Received.WhenAsync(
        () => receiver.ReceivedMessages.Count(m => m.Namespace == ConnectionNamespace && m.DestinationId == "web-1") >= times);

    private async Task ConnectAsync(MockCastReceiver receiver, CastPlugin plugin)
    {
        receiver.Start();
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("tv", "127.0.0.1", receiver.Port, "TV");
        await ReadyAsync(receiver, 1);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + FenceInterval);
    }

    [Fact]
    public async Task A_replica_that_lost_the_lease_does_not_report_the_device_offline()
    {
        await using var receiver = new MockCastReceiver();
        await using var plugin = Plugin();
        await ConnectAsync(receiver, plugin);

        lease.Lose();
        clock.Advance(FenceInterval);
        await lease.Released;

        reported.Should().Equal([true], "the new lease holder reports the device from now on");
    }

    [Fact]
    public async Task A_device_that_comes_back_once_the_lease_is_lost_is_not_reported_by_its_old_holder()
    {
        await using var receiver = new MockCastReceiver();
        await using var plugin = Plugin();
        await ConnectAsync(receiver, plugin);
        receiver.BecomeAnotherDevice(MockDeviceAuth.Certified);
        await ReportedAsync(2);

        lease.Lose();
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + FirstRetryDelay);
        clock.Advance(FirstRetryDelay);
        await ReadyAsync(receiver, 2);

        reported.Should().Equal([true, false], "the new lease holder has reported the device offline already and would not repeat it");
    }

    [Fact]
    public async Task A_report_whose_lease_probe_hangs_is_made_up_for_by_the_next_probe()
    {
        await using var receiver = new MockCastReceiver();
        await using var plugin = Plugin();
        await ConnectAsync(receiver, plugin);
        var fenced = clock.GetUtcNow() + FenceInterval;

        lease.Hang();
        receiver.BecomeAnotherDevice(MockDeviceAuth.Certified, Other);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + CastDeviceConnection.LeaseProbeTimeout);
        clock.Advance(CastDeviceConnection.LeaseProbeTimeout);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + FirstRetryDelay);
        reported.Should().Equal(true);

        lease.Answer();
        clock.Advance(fenced - clock.GetUtcNow());
        await ReportedAsync(2);

        reported.Should().Equal(true, false);
        lease.Released.IsCompleted.Should().BeFalse("a probe without an answer releases nothing");
    }

    [Fact]
    public async Task Stopping_reports_the_device_offline_before_the_lease_is_released()
    {
        await using var receiver = new MockCastReceiver();
        var plugin = Plugin();
        await ConnectAsync(receiver, plugin);
        lease.OnRelease = () => reported.ToArray();

        await plugin.DisposeAsync();

        (await lease.Released).Should().Equal(true, false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_report_that_fails_is_made_up_for_with_the_state(bool withLease)
    {
        await using var receiver = new MockCastReceiver();
        await using var plugin = Plugin(withLease);
        onReport = _ => calls.Count == 1 ? Task.FromException(new InvalidOperationException("The host is busy.")) : Task.CompletedTask;
        await ConnectAsync(receiver, plugin);
        reported.Should().BeEmpty();

        clock.Advance(FenceInterval);
        await reports.WhenAsync(() => Volatile.Read(ref states) > 0);

        reported.Should().Equal(true);
    }

    [Fact]
    public async Task A_report_that_never_returns_does_not_hold_up_the_connection()
    {
        await using var receiver = new MockCastReceiver();
        await using var plugin = Plugin();
        onReport = _ => calls.Count == 1 ? new TaskCompletionSource().Task : Task.CompletedTask;
        receiver.Start();
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("tv", "127.0.0.1", receiver.Port, "TV");
        await reports.WhenAsync(() => calls.Count == 1);

        await clock.WhenArmedAtAsync(clock.GetUtcNow() + CastDeviceConnection.ReportTimeout);
        clock.Advance(CastDeviceConnection.ReportTimeout);

        await ReadyAsync(receiver, 1);
    }

    [Fact]
    public async Task A_report_that_never_returns_does_not_hold_up_the_stop()
    {
        await using var receiver = new MockCastReceiver();
        var plugin = Plugin();
        onReport = _ => new TaskCompletionSource().Task;
        receiver.Start();
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("tv", "127.0.0.1", receiver.Port, "TV");
        await reports.WhenAsync(() => calls.Count == 1);

        var stop = plugin.DisposeAsync().AsTask();
        await reports.WhenAsync(() => calls.Count == 2);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + CastDeviceConnection.ReportTimeout);
        clock.Advance(CastDeviceConnection.ReportTimeout);

        await stop.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class SingleLease : IPluginConnectionOwnership, IPluginConnectionLease
    {
        private readonly TaskCompletionSource<bool> silence = new();
        private readonly TaskCompletionSource<bool[]> released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool lost;
        private volatile bool hanging;
        private int taken;

        public Func<bool[]> OnRelease { get; set; } = () => [];

        public Task<bool[]> Released => released.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public bool IsMultiReplica => true;

        public string ResourceId => "tv";

        public void Lose() => lost = true;

        public void Hang() => hanging = true;

        public void Answer() => hanging = false;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IPluginConnectionLease?>(Interlocked.Exchange(ref taken, 1) == 0 ? this : null);

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) =>
            hanging ? silence.Task.WaitAsync(cancellationToken) : Task.FromResult(!lost);

        public ValueTask DisposeAsync()
        {
            released.TrySetResult(OnRelease());
            return ValueTask.CompletedTask;
        }
    }
}
