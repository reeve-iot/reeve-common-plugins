namespace Reeve.Plugins.AppleTv.Links;

internal sealed class AppleTvPairingRefusedException(string link, Exception inner)
    : Exception($"The Apple TV does not accept the {link} pairing any more. Edit the instance to pair it again.", inner);

internal sealed class AppleTvUnreachableException(string message, Exception? inner = null) : Exception(message, inner);
