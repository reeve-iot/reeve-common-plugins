namespace Reeve.Plugins.HomeKitController.Protocol;

internal class HapProtocolException : Exception
{
    public HapProtocolException(string message) : base(message)
    {
    }

    public HapProtocolException(string message, Exception inner) : base(message, inner)
    {
    }
}

internal enum HapPairingError
{
    Unknown = 1,
    Authentication = 2,
    Backoff = 3,
    MaxPeers = 4,
    MaxTries = 5,
    Unavailable = 6,
    Busy = 7,
}

internal sealed class HapPairingException(HapPairingError error, string message) : HapProtocolException(message)
{
    public HapPairingError Error { get; } = error;
}

internal sealed class HapPairingUnconfirmedException(string message, Exception inner) : HapProtocolException(message, inner);

internal sealed class HapPairingNotHeldException(string message, Exception inner) : HapProtocolException(message, inner);

internal sealed class HapRemovalUnconfirmedException(string message, Exception inner) : HapProtocolException(message, inner);

internal sealed class HapOtherAccessoryException(string message) : HapProtocolException(message);

internal sealed class HapConnectionLostException(string message, Exception inner) : HapProtocolException(message, inner);

internal sealed class HapCharacteristicException(int status, string message) : HapProtocolException(message)
{
    public int Status { get; } = status;
}
