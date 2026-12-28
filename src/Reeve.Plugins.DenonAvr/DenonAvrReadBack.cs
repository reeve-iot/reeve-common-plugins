using System.Globalization;

namespace Reeve.Plugins.DenonAvr;

internal sealed record DenonAvrExpectation(
    string Name, string Wanted, Func<DenonAvrZoneReading, string?> Reported, Func<DenonAvrZoneReading, bool> IsMet)
{
    public const string PowerName = "power";
    public const string SoundModeName = "sound mode";

    private const double VolumeTolerance = 0.5;

    public static DenonAvrExpectation Power(bool on) =>
        new(PowerName, PowerText(on), r => r.On is { } reported ? PowerText(reported) : null, r => r.On == on);

    public static DenonAvrExpectation Source(string name, DenonAvrSourceList sources) =>
        new("source", name, r => sources.NameOf(r.SourceCode), r => sources.IsShownAs(name, r.SourceCode));

    public static DenonAvrExpectation Volume(double decibel) =>
        new("volume", PercentText(decibel), r => r.VolumeDecibel is { } reported ? PercentText(reported) : null,
            r => r.VolumeDecibel is { } reported && Math.Abs(reported - decibel) <= VolumeTolerance);

    public static DenonAvrExpectation Mute(bool muted) =>
        new("mute", OnOff(muted), r => r.Muted is { } reported ? OnOff(reported) : null, r => r.Muted == muted);

    private static string PowerText(bool on) => on ? "on" : "standby";

    private static string OnOff(bool on) => on ? "on" : "off";

    private static string PercentText(double decibel) => DenonAvrZoneState.ToPercent(decibel).ToString(CultureInfo.InvariantCulture);
}

internal sealed record DenonAvrUnconfirmed(string Text, bool Refused, Exception? Cause = null);

internal sealed class DenonAvrReadBack(
    Func<CancellationToken, Task<DenonAvrZoneReading>> read, TimeSpan interval, TimeProvider clock, CancellationToken stopping)
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, int> latest = new(StringComparer.Ordinal);
    private Task<DenonAvrZoneReading>? waiting;
    private Task running = Task.CompletedTask;
    private long? lastStarted;

    public DenonAvrSentValue<bool?> SentPower { get; } = new(clock);

    public DenonAvrSentValue<string> SentSource { get; } = new(clock);

    public void NoteSent(DenonAvrCommandPlan plan)
    {
        if (plan.Power is { } power) SentPower.Note(power);
        if (plan.Source is { } source) SentSource.Note(source);
    }

    public int Claim(string name)
    {
        lock (gate) return latest[name] = latest.GetValueOrDefault(name) + 1;
    }

    public bool IsLatest(string name, int claim)
    {
        lock (gate) return latest.GetValueOrDefault(name) == claim;
    }

    public Task<DenonAvrZoneReading> NextAsync()
    {
        lock (gate) return waiting ??= Task.Run(ReadAfterTheRunningOneAsync, CancellationToken.None);
    }

    private async Task<DenonAvrZoneReading> ReadAfterTheRunningOneAsync()
    {
        Task previous;
        long? started;
        lock (gate) (previous, started) = (running, lastStarted);
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (started is { } at && interval - clock.GetElapsedTime(at) is { Ticks: > 0 } rest)
            await Task.Delay(rest, clock, stopping);

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (gate)
        {
            waiting = null;
            running = done.Task;
            lastStarted = clock.GetTimestamp();
        }

        try
        {
            return await read(stopping);
        }
        finally
        {
            done.SetResult();
        }
    }
}
