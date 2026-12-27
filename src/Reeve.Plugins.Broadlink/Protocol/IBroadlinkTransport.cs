namespace Reeve.Plugins.Broadlink.Protocol;

internal interface IBroadlinkTransport : IAsyncDisposable
{
    ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken);

    ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken);
}
