namespace Reeve.Plugins.HaMqttDiscovery;

/// <summary>Converts between 0 to 100 percent and the vendor values that stand for them.</summary>
public sealed record HaPercentScale(double Zero, double Full)
{
    /// <summary>Whether a value above <see cref="Full"/> is already a percentage, as Home Assistant bridges send it.</summary>
    public bool PercentAboveFull { get; init; }

    /// <summary>The scale of a fan's speed range, whose steps start one above the value that stands for zero percent.</summary>
    public static HaPercentScale OfSpeedRange(double? min, double? max) => Of((min ?? 1) - 1, max ?? 100) with { PercentAboveFull = true };

    /// <summary>The scale between two vendor values, or plain percent when they do not span a range.</summary>
    public static HaPercentScale Of(double zero, double full) =>
        Math.Abs(full - zero) >= 1 ? new HaPercentScale(zero, full) : new HaPercentScale(0, 100);

    public int ToPercent(double value)
    {
        var percent = PercentAboveFull && value > Full ? value : (value - Zero) * 100 / (Full - Zero);
        return (int)Math.Clamp(Math.Round(percent, MidpointRounding.AwayFromZero), 0, 100);
    }

    /// <summary>The nearest whole vendor value; any percentage above zero is at least one step away from <see cref="Zero"/>.</summary>
    public double FromPercent(double percent)
    {
        var share = Math.Clamp(percent, 0, 100) / 100;
        var step = Math.Round(share * Math.Abs(Full - Zero), MidpointRounding.AwayFromZero);
        return Zero + (Math.Sign(Full - Zero) * (share > 0 ? Math.Max(step, 1) : 0));
    }
}
