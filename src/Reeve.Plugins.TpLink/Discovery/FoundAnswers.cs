namespace Reeve.Plugins.TpLink.Discovery;

internal sealed record FoundAnswers(IReadOnlyList<FoundDevice> Klaps, FoundDevice? Other)
{
    public const int MaxKlaps = 8;

    public FoundDevice Any => Klaps.Count > 0 ? Klaps[0] : Other!;

    public IEnumerable<FoundDevice> All => Other is null ? Klaps : Klaps.Append(Other);

    public bool HasTooManyKlaps => Klaps.Count > MaxKlaps;

    public static FoundAnswers Of(FoundDevice device) =>
        device.Speech == DeviceSpeech.Klap ? new FoundAnswers([device], null) : new FoundAnswers([], device);

    public FoundAnswers With(FoundDevice device)
    {
        if (device.Speech != DeviceSpeech.Klap)
        {
            return this with { Other = Other is null || Rank(device.Speech) < Rank(Other.Speech) ? device : Other };
        }

        return HasTooManyKlaps || Klaps.Any(known => known.EndPoint.Equals(device.EndPoint)) ? this : this with { Klaps = [.. Klaps, device] };
    }

    private static int Rank(DeviceSpeech speech) => speech switch
    {
        DeviceSpeech.KasaTcp => 0,
        DeviceSpeech.Passthrough => 1,
        _ => 2,
    };
}
