using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController;

internal sealed class HomeKitPairingStore(IObjectStorage storage, Guid instanceId)
{
    private readonly string key = $"pairing-{instanceId:N}";

    public async Task<HapPairing?> LoadAsync(CancellationToken cancellationToken)
    {
        var bytes = await storage.GetBytesAsync(key, cancellationToken).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        var stored = JsonSerializer.Deserialize(bytes, HomeKitStorageJson.Default.StoredPairing);
        if (stored is not
            {
                AccessoryPairingId: { Length: > 0 } accessoryId,
                AccessoryPublicKey: { Length: > 0 } accessoryKey,
                ControllerPairingId: { Length: > 0 } controllerId,
                ControllerPrivateKey: { Length: > 0 } privateKey,
                ControllerPublicKey: { Length: > 0 } publicKey,
            })
        {
            throw new InvalidOperationException(
                "The stored pairing is incomplete. Run the Unpair action with Forget ticked, reset the accessory and pair again.");
        }

        return new HapPairing(accessoryId, accessoryKey, controllerId, privateKey, publicKey);
    }

    public Task SaveAsync(HapPairing pairing, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new StoredPairing
            {
                AccessoryPairingId = pairing.AccessoryPairingId,
                AccessoryPublicKey = pairing.AccessoryPublicKey,
                ControllerPairingId = pairing.ControllerPairingId,
                ControllerPrivateKey = pairing.ControllerPrivateKey,
                ControllerPublicKey = pairing.ControllerPublicKey,
            },
            HomeKitStorageJson.Default.StoredPairing);
        return storage.PutBytesAsync(key, payload, new PutOptions(Sensitive: true), cancellationToken);
    }

    public Task DeleteAsync(CancellationToken cancellationToken) => storage.DeleteAsync(key, cancellationToken);
}

internal sealed class StoredPairing
{
    public string? AccessoryPairingId { get; init; }

    public byte[]? AccessoryPublicKey { get; init; }

    public string? ControllerPairingId { get; init; }

    public byte[]? ControllerPrivateKey { get; init; }

    public byte[]? ControllerPublicKey { get; init; }
}

[JsonSerializable(typeof(StoredPairing))]
internal sealed partial class HomeKitStorageJson : JsonSerializerContext;
