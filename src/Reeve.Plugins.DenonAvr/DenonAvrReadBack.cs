using System.Globalization;

namespace Reeve.Plugins.DenonAvr;

internal sealed record DenonAvrExpectation(
    string Name, string Wanted, Func<DenonAvrZoneReading, string?> Reported, Func<DenonAvrZoneReading, bool> IsMet)
{
    public const string PowerName = "power";
    public const string SourceName = "source";
    public const string SoundModeName = "sound mode";

    private const double VolumeTolerance = 0.5;

    public bool IsPowerOff => Name == PowerName && Wanted == PowerText(false);

    public static DenonAvrExpectation Power(bool on) =>
        new(PowerName, PowerText(on), r => r.On is { } reported ? PowerText(reported) : null, r => r.On == on);

    public static DenonAvrExpectation Source(string name, DenonAvrSourceList sources) =>
        new(SourceName, name, r => sources.NameOf(r.SourceCode), r => sources.IsShownAs(name, r.SourceCode));

    public static DenonAvrExpectation Volume(double decibel) =>
        new("volume", PercentText(decibel), r => r.VolumeDecibel is { } reported ? PercentText(reported) : null,
            r => r.VolumeDecibel is { } reported && Math.Abs(reported - decibel) <= VolumeTolerance);

    public static DenonAvrExpectation Mute(bool muted) =>
        new("mute", OnOff(muted), r => r.Muted is { } reported ? OnOff(reported) : null, r => r.Muted == muted);

    public static string PowerText(bool on) => on ? "on" : "standby";

    private static string OnOff(bool on) => on ? "on" : "off";

    private static string PercentText(double decibel) => DenonAvrZoneState.ToPercent(decibel).ToString(CultureInfo.InvariantCulture);
}

internal sealed record DenonAvrUnconfirmed(string Text, bool Refused, Exception? Cause = null, int Values = 1);

internal sealed record DenonAvrZoneReport(long StartedAt, DenonAvrZoneReading? Reading, Exception? Failure);

internal sealed class DenonAvrReadBack(
    Func<CancellationToken, Task<DenonAvrZoneReading>> read, TimeSpan interval, TimeProvider clock, CancellationToken stopping)
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, int> latest = new(StringComparer.Ordinal);
    private Task<DenonAvrZoneReport>? waiting;
    private Task running = Task.CompletedTask;
    private long? lastStarted;

    public DenonAvrSentValues Sent { get; } = new(clock);

    public int Claim(string name)
    {
        lock (gate) return latest[name] = latest.GetValueOrDefault(name) + 1;
    }

    public bool IsLatest(string name, int claim)
    {
        lock (gate) return latest.GetValueOrDefault(name) == claim;
    }

    public DenonAvrValueProof ProofOf(
        DenonAvrExpectation value, DenonAvrZoneReading shown, TimeSpan window, TimeSpan settleTime, object sender)
    {
        var others = Sent.Others(value.Name, window, sender);
        var other = others.LastOrDefault(o => o.Wanted != value.Wanted);
        var shownBefore = value.Reported(shown) is null || value.IsMet(shown) || others.Any(o => o.Wanted == value.Wanted);
        return new DenonAvrValueProof(value, Claim(value.Name), shownBefore && other is not null && !Sent.IsSeen(other) ? other : null, settleTime, clock);
    }

    public Task<DenonAvrZoneReport> NextAsync()
    {
        lock (gate) return waiting ??= Task.Run(ReadAfterTheRunningOneAsync, CancellationToken.None);
    }

    private async Task<DenonAvrZoneReport> ReadAfterTheRunningOneAsync()
    {
        Task previous;
        long? started;
        lock (gate) (previous, started) = (running, lastStarted);
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (started is { } at && interval - clock.GetElapsedTime(at) is { Ticks: > 0 } rest)
            await Task.Delay(rest, clock, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedAt = clock.GetTimestamp();
        lock (gate)
        {
            waiting = null;
            running = done.Task;
            lastStarted = startedAt;
        }

        try
        {
            return new DenonAvrZoneReport(startedAt, await read(stopping), null);
        }
        catch (Exception ex) when (stopping.IsCancellationRequested
            || ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            return new DenonAvrZoneReport(startedAt, null, ex);
        }
        finally
        {
            done.SetResult();
        }
    }
}
