namespace Reeve.Plugins.HomeKitController.Protocol;

internal sealed record HapPairing(
    string AccessoryPairingId,
    byte[] AccessoryPublicKey,
    string ControllerPairingId,
    byte[] ControllerPrivateKey,
    byte[] ControllerPublicKey);
