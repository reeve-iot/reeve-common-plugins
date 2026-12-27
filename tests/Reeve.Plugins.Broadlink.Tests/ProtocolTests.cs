using AwesomeAssertions;
using Reeve.Plugins.Broadlink.Devices;
using Reeve.Plugins.Broadlink.Protocol;

namespace Reeve.Plugins.Broadlink.Tests;

public sealed class ProtocolTests
{
    private sealed class ScriptedTransport : IBroadlinkTransport
    {
        private readonly System.Threading.Channels.Channel<byte[]> inbound =
            System.Threading.Channels.Channel.CreateUnbounded<byte[]>();

        public List<byte[]> Sent { get; } = [];

        public Func<byte[], IEnumerable<byte[]>> Respond { get; set; } = _ => [];

        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken)
        {
            var copy = datagram.ToArray();
            Sent.Add(copy);
            foreach (var reply in Respond(copy))
            {
                inbound.Writer.TryWrite(reply);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken) => inbound.Reader.ReadAsync(cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static byte[] HelloReply()
    {
        var reply = new byte[0x80];
        reply[0x34] = 0x20;
        reply[0x35] = 0x27;
        return reply;
    }

    [Fact]
    public async Task A_request_is_sent_again_while_the_device_stays_silent_and_then_answered()
    {
        var transport = new ScriptedTransport();
        transport.Respond = _ => transport.Sent.Count >= 3 ? [HelloReply()] : [];
        await using var session = new BroadlinkSession(() => transport)
        {
            ResendInterval = TimeSpan.FromMilliseconds(10), Timeout = TimeSpan.FromSeconds(10),
        };

        var hello = await session.HelloAsync(CancellationToken.None);

        hello.DeviceType.Should().Be(0x2720);
        transport.Sent.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_device_that_never_answers_ends_in_a_timeout_that_names_the_wait()
    {
        await using var session = new BroadlinkSession(() => new ScriptedTransport())
        {
            ResendInterval = TimeSpan.FromMilliseconds(5), Timeout = TimeSpan.FromMilliseconds(40),
        };

        var act = () => session.HelloAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<BroadlinkTimeoutException>()).WithMessage("*did not answer*");
    }

    [Fact]
    public async Task A_datagram_that_is_no_hello_reply_is_ignored()
    {
        var transport = new ScriptedTransport { Respond = _ => [new byte[12], HelloReply()] };
        await using var session = new BroadlinkSession(() => transport);

        (await session.HelloAsync(CancellationToken.None)).DeviceType.Should().Be(0x2720);
    }

    [Fact]
    public async Task A_caller_that_gives_up_cancels_the_wait_instead_of_timing_out()
    {
        await using var session = new BroadlinkSession(() => new ScriptedTransport()) { Timeout = TimeSpan.FromSeconds(30) };
        using var cancel = new CancellationTokenSource();

        var pending = session.HelloAsync(cancel.Token);
        await cancel.CancelAsync();

        await ((Func<Task>)(() => pending)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void An_rf_capture_that_began_inside_a_pulse_loses_its_first_timing()
    {
        var capture = Convert.FromHexString("b1c00d009e9a0600" + "05" + "0d" + "00012c" + "0d" + "00012c");

        var realigned = BroadlinkCodes.RealignRfCapture(capture);

        Convert.ToHexString(realigned).ToLowerInvariant().Should().Be("b1c00c009e9a0600" + "0d" + "00012c" + "0d" + "00012c");
    }

    [Fact]
    public void An_rf_capture_whose_gaps_sit_on_off_times_is_left_alone()
    {
        var capture = Convert.FromHexString("b1c00c009e9a0600" + "0d" + "00012c" + "0d" + "00012c");

        BroadlinkCodes.RealignRfCapture(capture).Should().Equal(capture);
    }

    [Fact]
    public void An_infrared_capture_is_never_realigned()
    {
        var capture = Convert.FromBase64String("JgAMAAABKJMTEhM3EwANBQ==");

        BroadlinkCodes.RealignRfCapture(capture).Should().Equal(capture);
    }

    [Fact]
    public void A_meter_reply_with_a_non_decimal_digit_is_refused()
    {
        var reply = new byte[16];
        reply[5] = 0xAB;

        var act = () => BroadlinkPayloads.Sp3sEnergy(reply);

        act.Should().Throw<BroadlinkProtocolException>().WithMessage("*0xAB*");
    }

    [Fact]
    public void A_reply_that_is_too_short_is_refused()
    {
        var act = () => BroadlinkPayloads.A1Sensors(new byte[4]);

        act.Should().Throw<BroadlinkProtocolException>().WithMessage("*4 bytes*");
    }
}
