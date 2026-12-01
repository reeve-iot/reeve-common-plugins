using System.Diagnostics;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Plugins.MideaAc.Protocol;

namespace Reeve.Plugins.MideaAc.Tests.Protocol;

public class MideaConnectionTests
{
    private const ulong DeviceId = 153_931_628_395_233;

    private static readonly byte[] Token = RandomNumberGenerator.GetBytes(64);

    private const string StateReplyFrameHex = "aa22ac00000000000303c00146507f7f003000000065670000000000000000008bbc94";
    private const string CapabilitiesReplyFrameHex = "aa29ac00000000000303b5071202010113020101140201011502010116020101170201001a020101dedb";

    [Fact]
    public async Task A_successful_handshake_authenticates_the_connection()
    {
        var (connection, transport, _) = await OpenAsync();

        connection.IsAuthenticated.Should().BeTrue();
        connection.IsFaulted.Should().BeFalse();
        transport.IsConnected.Should().BeTrue();

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task The_handshake_sends_the_raw_token_in_an_unencrypted_type_0_envelope()
    {
        var (connection, transport, _) = await OpenAsync();

        var handshake = transport.Writes[0];
        (handshake[5] & 0x0F).Should().Be(Midea8370MessageType.HandshakeRequest);

        Midea8370Codec.TryDecode(handshake, [], out var message, out _, out var error)
            .Should().Be(Midea8370DecodeStatus.Ok, error);
        message.Payload.Should().Equal(Token);

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task A_rejected_token_surfaces_as_an_authentication_error_not_a_protocol_error()
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var transport = new FakeMideaTransport { OnWrite = _ => [FakeMideaDevice.RejectedHandshakeReply(key)] };
        await using var connection = NewConnection(transport, key);

        var act = () => connection.OpenAsync(CancellationToken.None);

        await act.Should().ThrowAsync<MideaAuthenticationException>();
        connection.IsFaulted.Should().BeTrue();
        connection.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task A_device_that_hangs_up_during_the_handshake_is_a_protocol_error()
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var transport = new FakeMideaTransport { OnWrite = _ => [] };
        await using var connection = NewConnection(transport, key);

        var act = () => connection.OpenAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<MideaProtocolException>()).WithMessage("*closed by the device*");
        connection.IsFaulted.Should().BeTrue();
    }

    [Fact]
    public async Task Opening_an_already_authenticated_connection_is_refused()
    {
        var (connection, _, _) = await OpenAsync();

        var act = () => connection.OpenAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*open a new one*");

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task The_settle_delay_is_actually_awaited_after_the_handshake()
    {
        var settle = TimeSpan.FromMilliseconds(250);
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var plain = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var transport = new FakeMideaTransport { OnWrite = _ => [FakeMideaDevice.HandshakeReply(key, plain)] };

        await using var connection = NewConnection(transport, key, o => o with { HandshakeSettleDelay = settle });

        var stopwatch = Stopwatch.StartNew();
        await connection.OpenAsync(CancellationToken.None);
        stopwatch.Stop();

        stopwatch.Elapsed.Should().BeGreaterThan(settle * 0.7);
    }

    [Fact]
    public async Task A_request_returns_the_parsed_reply_frame()
    {
        var (connection, transport, sessionKey) = await OpenAsync();
        transport.OnWrite = _ => [FakeMideaDevice.Reply(sessionKey, DeviceId, Convert.FromHexString(StateReplyFrameHex))];

        var reply = await connection.RequestAsync(MideaFrameType.Query, 0x41, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        reply.CommandId.Should().Be(0xC0);
        reply.DeviceType.Should().Be(MideaFrame.AirConditionerDeviceType);
        connection.LastExchangeUtc.Should().NotBeNull("a successful exchange is the only trustworthy liveness signal");

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task A_message_left_over_from_an_earlier_reply_is_not_taken_as_the_next_reply()
    {
        var (connection, transport, sessionKey) = await OpenAsync();
        var stateReply = FakeMideaDevice.Reply(sessionKey, DeviceId, Convert.FromHexString(StateReplyFrameHex));
        var extra = FakeMideaDevice.Reply(sessionKey, DeviceId, Convert.FromHexString(StateReplyFrameHex));
        transport.EndStreamWhenDrained = false;
        transport.OnWrite = _ => [[.. stateReply, .. extra]];

        var first = await connection.RequestAsync(MideaFrameType.Query, 0x41, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        first.CommandId.Should().Be(0xC0);

        transport.OnWrite = _ => [FakeMideaDevice.Reply(sessionKey, DeviceId, Convert.FromHexString(CapabilitiesReplyFrameHex))];
        var second = await connection.RequestAsync(MideaFrameType.Query, 0xB5, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        second.CommandId.Should().Be(0xB5, "the buffered state report arrived before the request and cannot answer it");

        await connection.DisposeAsync();
    }

    public static TheoryData<string> StaleArrivals => ["separate-read", "split-across-reads"];

    [Theory]
    [MemberData(nameof(StaleArrivals))]
    public async Task A_stale_report_still_in_flight_is_skipped_for_a_reply_with_the_expected_command(string arrival)
    {
        var (connection, transport, sessionKey) = await OpenAsync();
        var stateReply = FakeMideaDevice.Reply(sessionKey, DeviceId, Convert.FromHexString(StateReplyFrameHex));
        var extra = FakeMideaDevice.Reply(sessionKey, DeviceId, Convert.FromHexString(StateReplyFrameHex));
        transport.EndStreamWhenDrained = false;
        transport.OnWrite = _ => arrival == "separate-read"
            ? [stateReply, extra]
            : [[.. stateReply, .. extra[..10]], extra[10..]];

        var first = await connection.RequestAsync(
            MideaFrameType.Query, 0x41, ReadOnlyMemory<byte>.Empty, CancellationToken.None, expectedReplyCommandId: 0xC0);
        first.CommandId.Should().Be(0xC0);

        transport.OnWrite = _ => [FakeMideaDevice.Reply(sessionKey, DeviceId, Convert.FromHexString(CapabilitiesReplyFrameHex))];
        var second = await connection.RequestAsync(
            MideaFrameType.Query, 0xB5, ReadOnlyMemory<byte>.Empty, CancellationToken.None, expectedReplyCommandId: 0xB5);

        second.CommandId.Should().Be(0xB5);
        connection.IsFaulted.Should().BeFalse();

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Replies_with_the_wrong_command_do_not_extend_the_response_timeout()
    {
        var (connection, transport, sessionKey) = await OpenAsync(o => o with { ResponseTimeout = TimeSpan.FromMilliseconds(300) });
        var unrelated = FakeMideaDevice.Reply(sessionKey, DeviceId, Convert.FromHexString(StateReplyFrameHex));
        transport.EndStreamWhenDrained = false;
        transport.OnWrite = _ => Enumerable.Repeat(unrelated, 50);

        var act = () => connection.RequestAsync(
            MideaFrameType.Query, 0xB5, ReadOnlyMemory<byte>.Empty, CancellationToken.None, expectedReplyCommandId: 0xB5);

        (await act.Should().ThrowAsync<MideaProtocolException>()).WithMessage("*did not answer*");

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task A_request_before_the_handshake_is_refused()
    {
        var transport = new FakeMideaTransport();
        await using var connection = NewConnection(transport, RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength));

        var act = () => connection.RequestAsync(MideaFrameType.Query, 0x41, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }


    [Fact]
    public async Task A_stream_that_dies_in_the_middle_of_a_reply_faults_the_connection()
    {
        var (connection, transport, sessionKey) = await OpenAsync();
        var reply = FakeMideaDevice.Reply(sessionKey, DeviceId, Convert.FromHexString(StateReplyFrameHex));
        transport.OnWrite = _ => [reply[..(reply.Length / 2)]];

        var act = () => connection.RequestAsync(MideaFrameType.Query, 0x41, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        (await act.Should().ThrowAsync<MideaProtocolException>()).WithMessage("*middle of a message*");
        connection.IsFaulted.Should().BeTrue();

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task A_faulted_connection_refuses_every_further_request()
    {
        var (connection, transport, sessionKey) = await OpenAsync();
        var reply = FakeMideaDevice.Reply(sessionKey, DeviceId, Convert.FromHexString(StateReplyFrameHex));
        transport.OnWrite = _ => [reply[..10]];

        await Assert.ThrowsAsync<MideaProtocolException>(
            () => connection.RequestAsync(MideaFrameType.Query, 0x41, ReadOnlyMemory<byte>.Empty, CancellationToken.None));

        transport.OnWrite = _ => [FakeMideaDevice.Reply(sessionKey, DeviceId, Convert.FromHexString(StateReplyFrameHex))];

        var act = () => connection.RequestAsync(MideaFrameType.Query, 0x41, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        (await act.Should().ThrowAsync<MideaProtocolException>()).WithMessage("*resynchronise*");

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task A_reply_whose_frame_checksum_is_wrong_faults_the_connection()
    {
        var (connection, transport, sessionKey) = await OpenAsync();
        var frame = Convert.FromHexString(StateReplyFrameHex);
        frame[^1] ^= 0xFF;
        transport.OnWrite = _ => [FakeMideaDevice.Reply(sessionKey, DeviceId, frame)];

        var act = () => connection.RequestAsync(MideaFrameType.Query, 0x41, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        (await act.Should().ThrowAsync<MideaProtocolException>()).WithMessage("*checksum*");
        connection.IsFaulted.Should().BeTrue();

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task A_reply_encrypted_under_a_different_session_key_faults_the_connection()
    {
        var (connection, transport, _) = await OpenAsync();
        var wrongKey = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        transport.OnWrite = _ => [FakeMideaDevice.Reply(wrongKey, DeviceId, Convert.FromHexString(StateReplyFrameHex))];

        var act = () => connection.RequestAsync(MideaFrameType.Query, 0x41, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        await act.Should().ThrowAsync<MideaProtocolException>();
        connection.IsFaulted.Should().BeTrue();

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task A_device_that_never_answers_faults_the_connection_at_the_timeout()
    {
        var (connection, transport, _) = await OpenAsync(o => o with { ResponseTimeout = TimeSpan.FromMilliseconds(150) });
        transport.EndStreamWhenDrained = false;
        transport.OnWrite = _ => [];

        var act = () => connection.RequestAsync(MideaFrameType.Query, 0x41, ReadOnlyMemory<byte>.Empty, CancellationToken.None);

        (await act.Should().ThrowAsync<MideaProtocolException>()).WithMessage("*did not answer*");
        connection.IsFaulted.Should().BeTrue();

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Caller_cancellation_is_not_reported_as_a_protocol_failure()
    {
        var (connection, transport, _) = await OpenAsync(o => o with { ResponseTimeout = TimeSpan.FromMinutes(5) });
        transport.EndStreamWhenDrained = false;
        transport.OnWrite = _ => [];

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var act = () => connection.RequestAsync(MideaFrameType.Query, 0x41, ReadOnlyMemory<byte>.Empty, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();

        await connection.DisposeAsync();
    }

    [Fact]
    public async Task Disposing_closes_the_transport_and_blocks_further_use()
    {
        var (connection, transport, _) = await OpenAsync();

        await connection.DisposeAsync();

        transport.IsDisposed.Should().BeTrue();
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => connection.RequestAsync(MideaFrameType.Query, 0x41, ReadOnlyMemory<byte>.Empty, CancellationToken.None));
    }

    [Theory]
    [InlineData(16, MideaSecurity.SessionKeyLength)]
    [InlineData(64, 16)]
    public async Task Credentials_of_the_wrong_length_are_refused_at_construction(int tokenLength, int keyLength)
    {
        var act = () => new MideaConnection(
            new FakeMideaTransport(),
            new MideaConnectionOptions
            {
                DeviceId = DeviceId,
                Token = new byte[tokenLength],
                Key = new byte[keyLength],
            },
            NullLogger.Instance);

        act.Should().Throw<ArgumentException>();
        await Task.CompletedTask;
    }

    private static MideaConnection NewConnection(
        FakeMideaTransport transport,
        byte[] key,
        Func<MideaConnectionOptions, MideaConnectionOptions>? tweak = null)
    {
        var options = new MideaConnectionOptions
        {
            DeviceId = DeviceId,
            Token = Token,
            Key = key,
            HandshakeSettleDelay = TimeSpan.Zero,
            ResponseTimeout = TimeSpan.FromSeconds(5),
        };

        return new MideaConnection(transport, tweak?.Invoke(options) ?? options, NullLogger.Instance);
    }

    private static async Task<(MideaConnection Connection, FakeMideaTransport Transport, byte[] SessionKey)> OpenAsync(
        Func<MideaConnectionOptions, MideaConnectionOptions>? tweak = null)
    {
        var key = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var plain = RandomNumberGenerator.GetBytes(MideaSecurity.SessionKeyLength);
        var transport = new FakeMideaTransport { OnWrite = _ => [FakeMideaDevice.HandshakeReply(key, plain)] };

        var connection = NewConnection(transport, key, tweak);
        await connection.OpenAsync(CancellationToken.None);

        return (connection, transport, FakeMideaDevice.SessionKeyFor(key, plain));
    }
}
