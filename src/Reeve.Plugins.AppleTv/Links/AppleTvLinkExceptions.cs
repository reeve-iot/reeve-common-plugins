namespace Reeve.Plugins.AppleTv.Links;

internal sealed class AppleTvPairingRefusedException(string link, Exception inner)
    : Exception($"The Apple TV does not accept the {link} pairing any more. Edit the instance to pair it again.", inner);

internal sealed class AppleTvUnreachableException(string message, Exception? inner = null) : Exception(message, inner)
{
    public static AppleTvUnreachableException OtherDevice(string host, Exception inner) => new(
        $"The device at {host} is not the Apple TV this instance is paired with. Another device has the address now, or the Apple TV was reset. " +
        "Give the Apple TV its address back in the router, or edit the instance to enter the new address and pair again.", inner);
}

internal sealed class AppleTvIdentityException(Exception inner) : Exception(inner.Message, inner);
