namespace Reeve.Plugins.Onvif;

internal sealed class SignInPause(TimeProvider clock, TimeSpan whenDoubtful, TimeSpan whenRefused)
{
    private readonly Lock _gate = new();
    private readonly Side _description = new();
    private readonly Side _picture = new();

    private sealed class Side
    {
        public int Refusals { get; set; }

        public DateTimeOffset Until { get; set; }
    }

    public TimeSpan DescriptionLeft
    {
        get { lock (_gate) { return Left(_description); } }
    }

    public bool HoldsPicture
    {
        get { lock (_gate) { return Left(_description) > TimeSpan.Zero || Left(_picture) > TimeSpan.Zero; } }
    }

    public bool IsDescriptionRefused
    {
        get { lock (_gate) { return IsRefused(_description); } }
    }

    public TimeSpan RefusedDescription(bool isListening)
    {
        lock (_gate)
        {
            var pause = Count(_description);
            if (!isListening)
            {
                _description.Until = clock.GetUtcNow() + pause;
            }

            return pause;
        }
    }

    public void RefusedPicture()
    {
        lock (_gate)
        {
            _picture.Until = clock.GetUtcNow() + Count(_picture);
        }
    }

    public void AcceptedDescription()
    {
        lock (_gate)
        {
            Clear(_description);
            Clear(_picture);
        }
    }

    public void AcceptedPicture()
    {
        lock (_gate)
        {
            Clear(_picture);
        }
    }

    private static bool IsRefused(Side side) => side.Refusals > 1;

    private TimeSpan Count(Side side)
    {
        side.Refusals++;
        return IsRefused(side) ? whenRefused : whenDoubtful;
    }

    private static void Clear(Side side) => (side.Refusals, side.Until) = (0, default);

    private TimeSpan Left(Side side) =>
        side.Until - clock.GetUtcNow() is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero;
}
