namespace Reeve.Plugins.Onvif;

internal sealed class SignInPause(TimeProvider clock, TimeSpan length)
{
    private long _description;
    private long _picture;

    public TimeSpan DescriptionLeft => Left(ref _description);

    public bool HoldsPicture => DescriptionLeft > TimeSpan.Zero || Left(ref _picture) > TimeSpan.Zero;

    public void RefusedDescription() => Interlocked.Exchange(ref _description, Until);

    public void RefusedPicture() => Interlocked.Exchange(ref _picture, Until);

    public void Accepted()
    {
        Interlocked.Exchange(ref _description, 0);
        Interlocked.Exchange(ref _picture, 0);
    }

    private long Until => (clock.GetUtcNow() + length).UtcTicks;

    private TimeSpan Left(ref long until)
    {
        var left = Interlocked.Read(ref until) - clock.GetUtcNow().UtcTicks;
        return left > 0 ? TimeSpan.FromTicks(left) : TimeSpan.Zero;
    }
}
