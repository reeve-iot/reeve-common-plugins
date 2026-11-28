namespace Reeve.Plugins.MideaAc.Discovery;

internal sealed class MideaDiscoveryException(string message, Exception? innerException = null)
    : Exception(message, innerException);
