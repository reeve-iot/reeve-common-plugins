namespace Reeve.Plugins.MideaAc.Discovery;

internal interface IMideaDatagramTransport : IAsyncDisposable
{
    ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken);

    ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken);
}
