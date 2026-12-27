using System.Threading.Channels;
using Reeve.Plugins.HomeKitController.Model;

namespace Reeve.Plugins.HomeKitController.Protocol;

internal readonly record struct HapEndpoint(string Host, int Port);

internal readonly record struct HapWrite(HapCharacteristicId Id, HapValue Value);

internal interface IHapSession : IAsyncDisposable
{
    Task Closed { get; }

    ChannelReader<IReadOnlyDictionary<HapCharacteristicId, HapValue>> Events { get; }

    Task<IReadOnlyList<HapAccessory>> GetAccessoriesAsync(CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<HapCharacteristicId, HapValue>> ReadAsync(
        IReadOnlyCollection<HapCharacteristicId> ids, CancellationToken cancellationToken);

    Task WriteAsync(IReadOnlyCollection<HapWrite> writes, CancellationToken cancellationToken);

    Task SubscribeAsync(IReadOnlyCollection<HapCharacteristicId> ids, CancellationToken cancellationToken);

    Task RemovePairingAsync(string controllerPairingId, CancellationToken cancellationToken);
}

internal interface IHapConnector
{
    Task<HapPairing> PairAsync(HapEndpoint endpoint, string setupCode, string controllerPairingId, CancellationToken cancellationToken);

    Task<IHapSession> ConnectAsync(HapEndpoint endpoint, HapPairing pairing, CancellationToken cancellationToken);
}
