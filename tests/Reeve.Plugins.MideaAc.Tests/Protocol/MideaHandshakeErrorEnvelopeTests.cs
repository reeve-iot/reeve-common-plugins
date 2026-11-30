using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Plugins.MideaAc.Protocol;

namespace Reeve.Plugins.MideaAc.Tests.Protocol;

public class MideaHandshakeErrorEnvelopeTests
{
    private static readonly byte[] Token = Enumerable.Repeat((byte)0xAB, 64).ToArray();
    private static readonly byte[] Key = Enumerable.Repeat((byte)0xCD, 32).ToArray();

    [Fact]
    public async Task An_error_envelope_answering_the_handshake_is_an_authentication_failure()
    {
        var transport = new ScriptedTransport(ErrorEnvelope());

        var act = async () => await OpenAsync(transport);

        var thrown = await act.Should().ThrowAsync<MideaAuthenticationException>();
        thrown.Which.Message.Should().Contain("0x0F");
    }

    [Fact]
    public async Task Any_other_unexpected_reply_type_stays_a_protocol_error()
    {
        var transport = new ScriptedTransport(EnvelopeOfType(Midea8370MessageType.HandshakeRequest));

        var act = async () => await OpenAsync(transport);

        await act.Should().ThrowAsync<MideaProtocolException>();
    }

    [Fact]
    public async Task The_connection_is_faulted_afterwards_and_refuses_reuse()
    {
        var transport = new ScriptedTransport(ErrorEnvelope());
        var connection = NewConnection(transport);

        try
        {
            await connection.OpenAsync(CancellationToken.None);
        }
        catch (MideaAuthenticationException)
        {
        }

        connection.IsFaulted.Should().BeTrue("re-handshaking on a dead connection is never correct here");
    }

    private static async Task OpenAsync(ScriptedTransport transport) =>
        await NewConnection(transport).OpenAsync(CancellationToken.None);

    private static MideaConnection NewConnection(ScriptedTransport transport) =>
        new(transport,
            new MideaConnectionOptions
            {
                DeviceId = 123456789012345,
                Token = Token,
                Key = Key,
                HandshakeSettleDelay = TimeSpan.Zero,
            },
            NullLogger.Instance);

    private static byte[] ErrorEnvelope() => EnvelopeOfType(Midea8370MessageType.Error);

    private static byte[] EnvelopeOfType(byte messageType) =>
        Midea8370Codec.Encode([0x00], messageType, correlation: 0, sessionKey: []);

    private sealed class ScriptedTransport(byte[] reply) : IMideaTransport
    {
        private int offset;

        public ValueTask ConnectAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (offset >= reply.Length)
            {
                return ValueTask.FromResult(0);
            }

            var count = Math.Min(buffer.Length, reply.Length - offset);
            reply.AsSpan(offset, count).CopyTo(buffer.Span);
            offset += count;
            return ValueTask.FromResult(count);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
