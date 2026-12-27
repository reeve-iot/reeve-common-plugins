namespace Reeve.Plugins.TpLink.Discovery;

internal sealed record FoundAnswers(FoundDevice? Klap, FoundDevice? Other)
{
    public FoundDevice Any => Klap ?? Other!;

    public FoundDevice Served => Offer is null ? Any : Other!;

    public FoundDevice? Offer => Other?.Speech == DeviceSpeech.KasaTcp ? Klap : null;

    public static FoundAnswers Of(FoundDevice device) =>
        device.Speech == DeviceSpeech.Klap ? new FoundAnswers(device, null) : new FoundAnswers(null, device);

    public FoundAnswers With(FoundDevice device) =>
        device.Speech == DeviceSpeech.Klap
            ? this with { Klap = Klap ?? device }
            : this with { Other = Other is null || Rank(device.Speech) < Rank(Other.Speech) ? device : Other };

    private static int Rank(DeviceSpeech speech) => speech switch
    {
        DeviceSpeech.KasaTcp => 0,
        DeviceSpeech.Passthrough => 1,
        _ => 2,
    };
}
