namespace Reeve.Plugins.DenonAvr;

internal sealed record DenonAvrSoundModeReport(string? Mode, DenonAvrZoneReading Zone);

internal sealed class DenonAvrSoundModeProof(
    DenonAvrSoundModeCheck check, DenonAvrSoundModeReport? before, DenonAvrSourceList sources, TimeSpan settleTime, TimeProvider clock)
{
    private long? namedSince;

    public bool Settling => namedSince is not null;

    public bool Differs { get; private set; }

    public bool IsGivenBy(DenonAvrSoundModeReport report)
    {
        var named = DenonAvrSoundModes.Names(check.Mode, report.Mode);
        var changed = before is not null && DenonAvrSoundModes.Changed(before.Mode, report.Mode);
        Differs = named || changed || before is null;
        if (check.OnlyChange) return named || changed;

        namedSince = named && ShowsNewValues(report.Zone) ? namedSince ?? clock.GetTimestamp() : null;
        return namedSince is { } since && clock.GetElapsedTime(since) >= settleTime;
    }

    private bool ShowsNewValues(DenonAvrZoneReading zone) =>
        (check.NewPower is null || zone.On == check.NewPower)
        && (check.NewSource is null || zone.SourceCode is null || sources.IsShownAs(check.NewSource, zone.SourceCode));
}
