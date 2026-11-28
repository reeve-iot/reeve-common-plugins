namespace Reeve.Plugins.MideaAc.Cloud;

internal class MideaCloudException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal sealed class MideaCloudApiException(int errorCode, string apiMessage, string context)
    : MideaCloudException($"The Midea cloud rejected the request ({context}): errorCode {errorCode}, \"{apiMessage}\".")
{
    public const int EndpointRetiredCode = 3004;

    public int ErrorCode { get; } = errorCode;

    public bool EndpointRetired => ErrorCode == EndpointRetiredCode;
}
