namespace Reeve.Plugins.FrigateEvents.Frigate;

public readonly record struct FrigateAudioOutcome(
    string? SoundStarted = null,
    bool DetectionStateChanged = false);

public sealed class FrigateAudioState
{
    private static readonly HashSet<string> ReservedSuffixes =
        new(StringComparer.OrdinalIgnoreCase) { "state", "set", "all", "dBFS", "rms", "transcription" };


    private const int MaxSounding = 64;

    /// <summary>The longest sound label read from a topic; Frigate's labels are single short words.</summary>
    public const int MaxLabelLength = 64;

    private readonly object _gate = new();
    private readonly List<string> _sounding = new(MaxSounding);
    private bool? _detection;

    public bool? Detection
    {
        get
        {
            lock (_gate)
            {
                return _detection;
            }
        }
    }

    public FrigateAudioOutcome Apply(string suffix, string payload)
    {
        var value = payload?.Trim() ?? string.Empty;

        lock (_gate)
        {
            if (ReservedSuffixes.Contains(suffix))
            {
                return ApplyReserved(suffix, value);
            }

            if (suffix.Length is 0 or > MaxLabelLength)
            {
                return default;
            }

            return OnOff(value) switch
            {
                true => Started(suffix),
                false => Ended(suffix),
                _ => default,
            };
        }
    }

    private FrigateAudioOutcome ApplyReserved(string suffix, string value)
    {
        if (string.Equals(suffix, "state", StringComparison.OrdinalIgnoreCase))
        {
            if (OnOff(value) is not { } detection || detection == _detection)
            {
                return default;
            }

            _detection = detection;
            return new FrigateAudioOutcome(DetectionStateChanged: true);
        }

        return default;
    }

    private FrigateAudioOutcome Started(string label)
    {
        if (_sounding.Contains(label))
        {
            return default;
        }

        if (_sounding.Count >= MaxSounding)
        {
            // Forget the sound that started longest ago rather than refusing the new one: labels a publisher
            // turns on and never off must not silence real sounds.
            _sounding.RemoveAt(0);
        }

        _sounding.Add(label);
        return new FrigateAudioOutcome(SoundStarted: label);
    }

    private FrigateAudioOutcome Ended(string label)
    {
        _sounding.Remove(label);
        return default;
    }

    private static bool? OnOff(string value) => value.ToUpperInvariant() switch
    {
        "ON" => true,
        "OFF" => false,
        _ => null,
    };
}
