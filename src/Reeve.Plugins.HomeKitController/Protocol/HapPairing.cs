namespace Reeve.Plugins.HomeKitController.Protocol;

internal sealed record HapPairing(
    string AccessoryPairingId,
    byte[] AccessoryPublicKey,
    string ControllerPairingId,
    byte[] ControllerPrivateKey,
    byte[] ControllerPublicKey)
{
    public bool IsConfirmed => AccessoryPublicKey.Length > 0;

    public static HapPairing Unconfirmed(string? announcedId, string controllerPairingId, byte[] privateKey, byte[] publicKey) =>
        new(announcedId ?? string.Empty, [], controllerPairingId, privateKey, publicKey);
}
