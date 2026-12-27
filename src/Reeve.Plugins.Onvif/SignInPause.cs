namespace Reeve.Plugins.Onvif;

internal sealed class SignInPause(TimeProvider clock, TimeSpan length)
{
    private long _until;

    public TimeSpan Left => new DateTimeOffset(Interlocked.Read(ref _until), TimeSpan.Zero) - clock.GetUtcNow() is var left && left > TimeSpan.Zero
        ? left
        : TimeSpan.Zero;

    public void Begin() => Interlocked.Exchange(ref _until, (clock.GetUtcNow() + length).UtcTicks);

    public void End() => Interlocked.Exchange(ref _until, 0);
}
