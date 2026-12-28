using AwesomeAssertions;
using Google.Protobuf;
using Reeve.Plugins.AndroidTvRemote.Protocol;
using Reeve.Plugins.AndroidTvRemote.Protocol.Remote;
using Reeve.Plugins.AndroidTvRemote.Simulator;
using Reeve.Plugins.AndroidTvRemote.Tests.Support;
using Xunit;

namespace Reeve.Plugins.AndroidTvRemote.Tests;

public sealed class HeldKeyTests
{
    private const int Home = 3;

    [Fact]
    public async Task The_connection_is_not_closed_before_a_key_up_that_is_on_its_way_has_gone_out()
    {
        await using var tv = new SimulatedTv();
        var config = await Tv.ConfigAsync(tv);
        using var certificate = ClientCertificate.TryRead(config[AndroidTvRemoteSettings.CertificateKey])!;
        var pairing = new TvPairing("127.0.0.1", certificate, config[AndroidTvRemoteSettings.TvFingerprintKey], ReadsCurrentApp: true);
        GatedStream? wire = null;
        var link = await RemoteLink.ConnectAsync(
            pairing, tv.Ports(), Tv.Links, TimeProvider.System, CancellationToken.None,
            tls => wire = new GatedStream(tls, KeyUp(Home)));
        await link.HoldAsync(Home);

        var release = link.ReleaseAsync();
        await wire!.Reached;
        var stop = link.DisposeAsync().AsTask();

        link.ReleaseAsync().IsCompleted.Should().BeFalse("the key-up has not gone out yet");
        stop.IsCompleted.Should().BeFalse();
        wire.IsClosed.Should().BeFalse();

        wire.Open();
        await release;
        await stop;

        await tv.UntilAsync(t => t.Keys.Count == 2, "the key up");
        tv.Keys.Should().Equal(new PressedKey(Home, 1), new PressedKey(Home, 2));
    }

    private static byte[] KeyUp(int key)
    {
        using var bytes = new MemoryStream();
        new RemoteMessage { Key = new KeyPress { Key = (uint)key, Action = (uint)KeyAction.Up } }.WriteDelimitedTo(bytes);
        return bytes.ToArray();
    }

    private sealed class GatedStream(Stream inner, byte[] held) : Stream
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool closed;

        public Task Reached => reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public bool IsClosed => closed;

        public void Open() => open.TrySetResult();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Span.SequenceEqual(held))
            {
                reached.TrySetResult();
                await open.Task.WaitAsync(cancellationToken);
            }

            await inner.WriteAsync(buffer, cancellationToken);
        }

        public override async ValueTask DisposeAsync()
        {
            closed = true;
            await inner.DisposeAsync();
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
