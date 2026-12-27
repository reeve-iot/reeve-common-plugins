using System.Text;
using AwesomeAssertions;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Tests;

public sealed class AnswerBeforeCloseTests
{
    private static readonly byte[] WriteKey = [.. Enumerable.Repeat((byte)1, HapCrypto.KeySize)];
    private static readonly byte[] ReadKey = [.. Enumerable.Repeat((byte)2, HapCrypto.KeySize)];
    private static readonly CancellationToken Cancel = TestContext.Current.CancellationToken;

    private sealed class AnswersThenCloses(byte[] answer) : Stream
    {
        private readonly TaskCompletionSource requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool answered;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await requested.Task.WaitAsync(cancellationToken);
            if (answered)
            {
                return 0;
            }

            answered = true;
            answer.CopyTo(buffer);
            return answer.Length;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            requested.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HapClient SessionAnsweredWith(string head, byte[] body)
    {
        var answer = new HapSecureChannel(ReadKey, WriteKey).Encrypt(HapCrypto.Concat(Encoding.ASCII.GetBytes(head + "\r\n\r\n"), body));
        var connection = new HapConnection(new AnswersThenCloses(answer), "192.0.2.40", TimeSpan.FromSeconds(30));
        connection.StartSecure(WriteKey, ReadKey);
        return new HapClient(connection);
    }

    [Fact]
    public async Task A_command_answered_just_before_the_connection_closes_has_succeeded()
    {
        await using var session = SessionAnsweredWith("HTTP/1.1 204 No Content", []);

        await FluentActions.Awaiting(() => session.WriteAsync([new HapWrite(new HapCharacteristicId(1, 10), HapValue.Of(true))], Cancel))
            .Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_refusal_received_just_before_the_connection_closes_is_still_the_answer()
    {
        var body = """{"characteristics":[{"aid":1,"iid":10,"status":-70404}]}"""u8.ToArray();
        await using var session = SessionAnsweredWith($"HTTP/1.1 207 Multi-Status\r\nContent-Length: {body.Length}", body);

        await FluentActions.Awaiting(() => session.WriteAsync([new HapWrite(new HapCharacteristicId(1, 10), HapValue.Of(true))], Cancel))
            .Should().ThrowAsync<HapCharacteristicException>();
    }

    [Fact]
    public async Task A_removal_confirmed_just_before_the_connection_closes_has_succeeded()
    {
        var body = new Tlv8().Add(TlvType.State, 2).Encode();
        await using var session = SessionAnsweredWith($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}", body);

        await FluentActions.Awaiting(() => session.RemovePairingAsync("controller-1", Cancel)).Should().NotThrowAsync();
    }
}
