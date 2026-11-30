using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Plugins.MideaAc.Discovery;

namespace Reeve.Plugins.MideaAc.Tests.Discovery;

public class MideaDiscoveryClientTests
{
    private static readonly IPAddress Target = IPAddress.Parse("192.0.2.33");

    private static byte[] RealReply => GoldenVectors.DiscoveryReply.Single().Bytes;

    [Fact]
    public async Task It_sends_exactly_the_pinned_probe_once()
    {
        var transport = new FakeDatagramTransport([RealReply]);

        await NewClient(transport).DiscoverAsync(Target, TimeSpan.FromSeconds(1), CancellationToken.None);

        transport.Sent.Should().HaveCount(1, "one probe, never a retry loop — the module must not be flooded");
        transport.Sent[0].Should().Equal(MideaDiscoveryProtocol.Probe.ToArray());
    }

    [Fact]
    public async Task It_returns_the_device_the_reply_describes()
    {
        var transport = new FakeDatagramTransport([RealReply]);

        var device = await NewClient(transport).DiscoverAsync(Target, TimeSpan.FromSeconds(1), CancellationToken.None);

        device.DeviceId.Should().Be(123456789012345);
        device.IsAirConditioner.Should().BeTrue();
    }

    [Fact]
    public async Task Silence_becomes_an_error_that_names_the_port_and_both_realistic_causes()
    {
        var transport = new FakeDatagramTransport([]);

        var act = async () => await NewClient(transport)
            .DiscoverAsync(Target, TimeSpan.FromMilliseconds(50), CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<MideaDiscoveryException>();
        thrown.Which.Message.Should().Contain("6445").And.Contain("filtered").And.Contain("192.0.2.33");
    }

    [Fact]
    public async Task A_reply_from_something_else_on_the_network_does_not_hide_the_real_one()
    {
        var transport = new FakeDatagramTransport([Convert.FromHexString("deadbeef"), RealReply]);

        var device = await NewClient(transport).DiscoverAsync(Target, TimeSpan.FromSeconds(1), CancellationToken.None);

        device.DeviceId.Should().Be(123456789012345);
    }

    [Fact]
    public async Task Nothing_but_unparseable_replies_fails_with_the_reasons_collected()
    {
        var noise = Enumerable.Range(0, 20).Select(_ => Convert.FromHexString("deadbeef")).ToArray();
        var transport = new FakeDatagramTransport(noise);

        var act = async () => await NewClient(transport)
            .DiscoverAsync(Target, TimeSpan.FromSeconds(1), CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<MideaDiscoveryException>();
        thrown.Which.Message.Should().Contain("neither 5a5a");
        transport.Received.Should().BeLessThan(noise.Length, "the receive loop must be bounded");
    }

    [Fact]
    public async Task The_caller_cancelling_is_not_reported_as_the_device_being_silent()
    {
        var transport = new FakeDatagramTransport([]);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await NewClient(transport)
            .DiscoverAsync(Target, TimeSpan.FromSeconds(30), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_socket_that_refuses_to_send_fails_as_discovery()
    {
        var transport = new FakeDatagramTransport([]) { SendFailure = SocketError.HostUnreachable };

        var act = async () => await NewClient(transport)
            .DiscoverAsync(Target, TimeSpan.FromSeconds(1), CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<MideaDiscoveryException>();
        thrown.Which.Message.Should().Contain("192.0.2.33");
        thrown.Which.InnerException.Should().BeOfType<SocketException>("the original cause must stay readable");
    }

    [Fact]
    public async Task The_transport_is_disposed_even_when_discovery_fails()
    {
        var transport = new FakeDatagramTransport([]);

        try
        {
            await NewClient(transport).DiscoverAsync(Target, TimeSpan.FromMilliseconds(20), CancellationToken.None);
        }
        catch (MideaDiscoveryException)
        {
        }

        transport.Disposed.Should().BeTrue("a leaked UDP socket outlives the plugin instance");
    }

    private static MideaDiscoveryClient NewClient(IMideaDatagramTransport transport) =>
        new(() => transport, NullLogger.Instance);

    private sealed class FakeDatagramTransport(IReadOnlyList<byte[]> replies) : IMideaDatagramTransport
    {
        private int cursor;

        public List<byte[]> Sent { get; } = [];

        public int Received { get; private set; }

        public bool Disposed { get; private set; }

        public SocketError? SendFailure { get; init; }

        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken)
        {
            Sent.Add(datagram.ToArray());

            return SendFailure is { } error
                ? throw new SocketException((int)error)
                : ValueTask.CompletedTask;
        }

        public async ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken)
        {
            if (cursor >= replies.Count)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }

            Received++;
            return replies[cursor++];
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
