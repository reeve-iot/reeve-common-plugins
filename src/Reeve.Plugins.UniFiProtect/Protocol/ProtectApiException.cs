namespace Reeve.Plugins.UniFiProtect.Protocol;

internal sealed class ProtectApiException(string message, Exception? inner = null, bool mayHaveRun = false)
    : Exception(message, inner)
{
    public bool MayHaveRun { get; } = mayHaveRun;
}
