namespace Reeve.Plugins.Onvif.Events;

internal sealed class SignalBoard
{
    private const int MostStates = 512;
    private const int MostInputs = 32;

    private readonly Dictionary<string, (CameraSignal Signal, string? Token, bool Active)> _states = new(StringComparer.Ordinal);
    private readonly HashSet<CameraSignal> _offered = [];
    private readonly List<string> _inputs = [];

    public bool IsFull => _states.Count >= MostStates;

    public IReadOnlyList<string> Inputs => _inputs;

    public bool Offers(CameraSignal signal) => _offered.Contains(signal);

    public void Offer(IEnumerable<CameraSignal> signals) => _offered.UnionWith(signals);

    public bool? State(CameraSignal signal, string? token = null)
    {
        bool? state = null;
        foreach (var known in _states.Values.Where(s => s.Signal == signal && (token is null || s.Token == token)))
        {
            state = known.Active || state is true;
        }

        return state;
    }

    public bool Apply(CameraReading reading)
    {
        _offered.Add(reading.Signal);
        if (reading is { Signal: CameraSignal.DigitalInput, Token: { } input } && !_inputs.Contains(input) && _inputs.Count < MostInputs)
        {
            _inputs.Add(input);
        }

        var before = _states.TryGetValue(reading.Key, out var known) ? known.Active : (bool?)null;
        if (reading.Operation == PropertyOperation.Deleted || reading.Active is not { } active)
        {
            _states.Remove(reading.Key);
            return IsCrossing(reading);
        }

        if (before is null && IsFull)
        {
            return false;
        }

        _states[reading.Key] = (reading.Signal, reading.Token, active);
        return active && before is not true && reading.Operation != PropertyOperation.Initialized;
    }

    private static bool IsCrossing(CameraReading reading) =>
        reading is { Signal: CameraSignal.LineCrossed, Active: null, Operation: PropertyOperation.Changed or PropertyOperation.None };

    public void Forget() => _states.Clear();
}
