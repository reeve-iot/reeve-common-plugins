namespace Reeve.Plugins.Shared;

internal static class ColorSpace
{
    private const double D65X = 0.3127;
    private const double D65Y = 0.3290;

    public static (byte Red, byte Green, byte Blue) FromXy(double x, double y)
    {
        if (y <= 0)
            return (255, 255, 255);

        var z = 1.0 - x - y;
        var bigX = x / y;
        var bigZ = z / y;

        var r = (bigX * 3.2404542) - 1.5371385 - (bigZ * 0.4985314);
        var g = (-bigX * 0.9692660) + 1.8760108 + (bigZ * 0.0415560);
        var b = (bigX * 0.0556434) - 0.2040259 + (bigZ * 1.0572252);

        r = Math.Max(0, r);
        g = Math.Max(0, g);
        b = Math.Max(0, b);
        var max = Math.Max(r, Math.Max(g, b));
        if (max > 1)
        {
            r /= max;
            g /= max;
            b /= max;
        }

        return (ToByte(Compand(r)), ToByte(Compand(g)), ToByte(Compand(b)));
    }

    public static (double X, double Y) ToXy(byte red, byte green, byte blue)
    {
        var r = Linearize(red / 255.0);
        var g = Linearize(green / 255.0);
        var b = Linearize(blue / 255.0);

        var bigX = (r * 0.4124564) + (g * 0.3575761) + (b * 0.1804375);
        var bigY = (r * 0.2126729) + (g * 0.7151522) + (b * 0.0721750);
        var bigZ = (r * 0.0193339) + (g * 0.1191920) + (b * 0.9503041);
        var sum = bigX + bigY + bigZ;
        if (sum <= 0)
            return (D65X, D65Y);

        return (Math.Round(bigX / sum, 4), Math.Round(bigY / sum, 4));
    }

    public static (byte Red, byte Green, byte Blue) FromHueSaturation(double hueDegrees, double saturationPercent)
    {
        var h = ((hueDegrees % 360) + 360) % 360 / 60.0;
        var s = Math.Clamp(saturationPercent / 100.0, 0, 1);
        var sector = (int)Math.Floor(h);
        var f = h - sector;
        var p = 1 - s;
        var q = 1 - (s * f);
        var t = 1 - (s * (1 - f));
        var (r, g, b) = sector switch
        {
            0 => (1.0, t, p),
            1 => (q, 1.0, p),
            2 => (p, 1.0, t),
            3 => (p, q, 1.0),
            4 => (t, p, 1.0),
            _ => (1.0, p, q),
        };
        return (ToByte(r), ToByte(g), ToByte(b));
    }

    public static (double Hue, double Saturation) ToHueSaturation(byte red, byte green, byte blue)
    {
        var r = red / 255.0;
        var g = green / 255.0;
        var b = blue / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        if (max <= 0 || delta <= 0)
            return (0, 0);

        double hue;
        if (max == r)
            hue = 60 * (((g - b) / delta) % 6);
        else if (max == g)
            hue = 60 * (((b - r) / delta) + 2);
        else
            hue = 60 * (((r - g) / delta) + 4);
        if (hue < 0)
            hue += 360;

        return (Math.Round(hue, 1), Math.Round(delta / max * 100, 1));
    }

    private static double Linearize(double channel) =>
        channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);

    private static double Compand(double channel) =>
        channel <= 0.0031308 ? channel * 12.92 : (1.055 * Math.Pow(channel, 1 / 2.4)) - 0.055;

    private static byte ToByte(double channel) =>
        (byte)Math.Clamp(Math.Round(channel * 255, MidpointRounding.AwayFromZero), 0, 255);
}
