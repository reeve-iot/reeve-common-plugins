using System.Net;

namespace Reeve.Plugins.TpLink.Discovery;

internal enum DeviceSpeech
{
    KasaTcp,
    Klap,
    Passthrough,
    Unsupported,
}

internal sealed record FoundDevice(string Mac, IPEndPoint EndPoint, DeviceSpeech Speech, bool SpeaksKasa, int LoginVersion, string Model)
{
    public string SourceId => $"tplink-{Mac}";

    public bool ProvesNothing => Speech is DeviceSpeech.KasaTcp or DeviceSpeech.Passthrough;
}
