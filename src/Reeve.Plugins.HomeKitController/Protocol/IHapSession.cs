using System.Threading.Channels;
using Reeve.Plugins.HomeKitController.Model;

namespace Reeve.Plugins.HomeKitController.Protocol;

internal readonly record struct HapEndpoint(string Host, int Port, bool HasAuthenticationCoprocessor = false, string? AnnouncedId = null);

internal sealed record HapReading(
    IReadOnlyDictionary<HapCharacteristicId, HapValue> Values, IReadOnlySet<HapCharacteristicId> Unreachable);

internal readonly record struct HapWrite(HapCharacteristicId Id, HapValue Value);

internal interface IHapSession : IAsyncDisposable
{
    ChannelReader<IReadOnlyDictionary<HapCharacteristicId, HapValue>> Events { get; }

    Task<IReadOnlyList<HapAccessory>> GetAccessoriesAsync(CancellationToken cancellationToken);

    Task<HapReading> ReadAsync(
        IReadOnlyCollection<HapCharacteristicId> ids, CancellationToken cancellationToken);

    Task WriteAsync(IReadOnlyCollection<HapWrite> writes, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<HapCharacteristicId, int>> SubscribeAsync(IReadOnlyCollection<HapCharacteristicId> ids, CancellationToken cancellationToken);

    Task RemovePairingAsync(string controllerPairingId, CancellationToken cancellationToken);
}

internal interface IHapConnector
{
    Task<HapPairing> PairAsync(
        HapEndpoint endpoint, string setupCode, string controllerPairingId, Func<HapPairing, Task> keepUnconfirmed, CancellationToken cancellationToken);

    Task<IHapSession> ConnectAsync(HapEndpoint endpoint, HapPairing pairing, CancellationToken cancellationToken);
}
