namespace Reeve.Plugins.DenonAvr;

internal sealed record DenonAvrSoundModeReport(string? Mode, DenonAvrZoneReading Zone);

internal sealed record DenonAvrSoundModeCheck(
    string Mode, bool PowersOn, bool OnlyChange, bool? NewPower, string? NewSource, bool SourceSentBefore)
{
    public static DenonAvrSoundModeCheck For(
        DenonAvrCommandPlan plan, DenonAvrSoundModeStep step, DenonAvrZoneReading? zone, bool? powerOnTheWay, string? sourceOnTheWay,
        DenonAvrSourceList sources)
    {
        var switchedOffBefore = plan.Power is null && powerOnTheWay is false;
        var newPower = switchedOffBefore ? null : plan.Power ?? powerOnTheWay;
        if (powerOnTheWay is null && zone?.On is { } on && on == newPower) newPower = null;
        var newSource = plan.Source ?? sourceOnTheWay;
        if (sourceOnTheWay is null && newSource is not null && zone is not null && newSource == sources.NameOf(zone.SourceCode)) newSource = null;
        return new DenonAvrSoundModeCheck(step.Mode, PowersOn: newPower is true,
            OnlyChange: !step.ChangesReport && !switchedOffBefore && newPower is null && newSource is null,
            newPower, newSource, SourceSentBefore: plan.Source is null);
    }
}

internal sealed class DenonAvrSoundModeProof(
    DenonAvrSoundModeCheck check, DenonAvrSoundModeReport? before, DenonAvrSourceList sources, TimeSpan settleTime, TimeProvider clock)
{
    public DenonAvrSoundModeCheck Check => check;

    private long? namedSince;
    private bool onlyChange = check.OnlyChange;

    public bool Settling => namedSince is not null;

    public bool Differs { get; private set; }

    public bool IsGivenBy(DenonAvrSoundModeReport report)
    {
        var named = DenonAvrSoundModes.Names(check.Mode, report.Mode);
        var changed = before is not null && DenonAvrSoundModes.Changed(before.Mode, report.Mode);
        Differs = named || changed || before is null;
        onlyChange &= before is null || (before.Zone.On == report.Zone.On && before.Zone.SourceCode == report.Zone.SourceCode);
        if (onlyChange) return named || changed;

        namedSince = named && ShowsNewValues(report.Zone) ? namedSince ?? clock.GetTimestamp() : null;
        return namedSince is { } since && clock.GetElapsedTime(since) >= settleTime;
    }

    public string? MissingSource(DenonAvrZoneReading zone) => check.SourceSentBefore && !ShowsNewSource(zone) ? sources.NameOf(zone.SourceCode) : null;

    private bool ShowsNewValues(DenonAvrZoneReading zone) =>
        zone.On is not false && (check.NewPower is null || zone.On == check.NewPower) && ShowsNewSource(zone);

    private bool ShowsNewSource(DenonAvrZoneReading zone) =>
        check.NewSource is null || zone.SourceCode is null || sources.IsShownAs(check.NewSource, zone.SourceCode);
}

internal sealed class DenonAvrSentValue<T>(TimeProvider clock)
{
    private sealed record Sent(T Value, long At);

    private Sent? last;

    public void Note(T value) => Volatile.Write(ref last, new Sent(value, clock.GetTimestamp()));

    public T? Within(TimeSpan window) =>
        Volatile.Read(ref last) is { } sent && clock.GetElapsedTime(sent.At) < window ? sent.Value : default;
}
