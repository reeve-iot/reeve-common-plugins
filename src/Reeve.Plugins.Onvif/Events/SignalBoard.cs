namespace Reeve.Plugins.Onvif.Events;

internal sealed class SignalBoard
{
    private const int MostStates = 512;
    private const int MostInputs = 32;

    private static readonly TimeSpan RingPause = TimeSpan.FromSeconds(10);

    private readonly Dictionary<string, Known> _states = new(StringComparer.Ordinal);
    private readonly HashSet<CameraSignal> _offered = [];

    private sealed record Known(CameraSignal Signal, string? Token, bool Active, DateTimeOffset ConfirmedAt, DateTimeOffset? OccurredAt)
    {
        public bool EndIsAssumed { get; init; }
    }

    private readonly List<string> _inputs = [];

    private HashSet<string> _ringsLastHeard = [];
    private DateTimeOffset? _lastHeard;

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

    public bool HasActive => _states.Values.Any(known => known.Active);

    public bool ForgetUnconfirmed(DateTimeOffset confirmedBefore)
    {
        var stale = _states.Where(state => state.Value is { Active: true } known && known.ConfirmedAt < confirmedBefore
            && known.Signal is not (CameraSignal.DigitalInput or CameraSignal.Relay or CameraSignal.Tamper)).ToList();
        foreach (var (key, known) in stale)
        {
            if (known.Signal == CameraSignal.Doorbell)
            {
                _states[key] = known with { Active = false, EndIsAssumed = true };
            }
            else
            {
                _states.Remove(key);
            }
        }

        return stale.Count > 0;
    }

    public void EndRingsNotRepeatedSince(DateTimeOffset asked)
    {
        foreach (var (key, known) in _states.Where(state =>
            state.Value is { Signal: CameraSignal.Doorbell, Active: true } ring && ring.ConfirmedAt < asked).ToList())
        {
            _states[key] = known with { Active = false, EndIsAssumed = true };
        }
    }

    public void Heard(DateTimeOffset now)
    {
        _lastHeard = now;
        _ringsLastHeard = [.. _states.Where(state => state.Value is { Signal: CameraSignal.Doorbell } ring && (ring.Active || ring.EndIsAssumed))
            .Select(state => state.Key)];
    }

    public bool WasSilentSince(CameraReading reading, DateTimeOffset since) =>
        reading.Signal == CameraSignal.Doorbell && _lastHeard >= since && !_ringsLastHeard.Contains(reading.Key);

    public bool Apply(CameraReading reading, DateTimeOffset now, ReadingPhase phase = ReadingPhase.Listening, bool isNew = false)
    {
        _offered.Add(reading.Signal);
        if (reading is { Signal: CameraSignal.DigitalInput, Token: { } input } && !_inputs.Contains(input) && _inputs.Count < MostInputs)
        {
            _inputs.Add(input);
        }

        var before = _states.GetValueOrDefault(reading.Key);
        if (reading.Operation == PropertyOperation.Deleted || reading.Active is not { } active)
        {
            _states.Remove(reading.Key);
            return IsCrossing(reading);
        }

        if (before is null && IsFull)
        {
            return false;
        }

        _states[reading.Key] = new Known(reading.Signal, reading.Token, active, now, reading.OccurredAt);
        return active && (isNew || !IsBaseline(reading, before, phase))
            && (before is not { Active: true } || (phase == ReadingPhase.Listening && IsNextRing(reading, before)));
    }

    private static bool IsBaseline(CameraReading reading, Known? before, ReadingPhase phase) =>
        before is null && (reading.Operation == PropertyOperation.Initialized || phase == ReadingPhase.Settling);

    private static bool IsNextRing(CameraReading reading, Known before) =>
        reading is { Signal: CameraSignal.Doorbell, Operation: PropertyOperation.None }
        && reading.OccurredAt - before.OccurredAt >= RingPause;

    private static bool IsCrossing(CameraReading reading) =>
        reading is { Signal: CameraSignal.LineCrossed, Active: null, Operation: PropertyOperation.Changed or PropertyOperation.None };

    public void Forget() => _states.Clear();
}
