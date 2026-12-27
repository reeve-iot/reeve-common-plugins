namespace Reeve.Plugins.UniFiProtect.Protocol;

internal sealed class ProtectApiException(string message, Exception? inner = null) : Exception(message, inner);
