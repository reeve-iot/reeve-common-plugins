using System.Net.Http;

namespace Reeve.Plugins.Sonos;

internal sealed record SonosMove(string Uid, Uri From, Uri? To);

internal sealed class SonosMovedException(string message) : InvalidOperationException(message);

internal static class SonosFailure
{
    public static string Describe(Exception failure) => failure switch
    {
        TimeoutException => "it did not answer in time",
        HttpRequestException { StatusCode: { } status } => $"it answered HTTP {(int)status}",
        HttpRequestException => "it cannot be reached",
        SonosUpnpException upnp => $"it refused a request with UPnP error {upnp.ErrorCode}",
        SonosMovedException or InvalidDataException => failure.Message.TrimEnd('.'),
        _ => "it could not be read",
    };
}
