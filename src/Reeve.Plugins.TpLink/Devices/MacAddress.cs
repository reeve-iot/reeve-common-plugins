namespace Reeve.Plugins.TpLink.Devices;

internal static class MacAddress
{
    private const int DigitCount = 12;

    public static string? Normalise(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var digits = string.Concat(text.Where(c => c is not (':' or '-'))).ToLowerInvariant();
        return digits.Length == DigitCount && digits.All(char.IsAsciiHexDigit) ? digits : null;
    }
}
