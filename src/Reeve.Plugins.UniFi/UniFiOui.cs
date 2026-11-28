namespace Reeve.Plugins.UniFi;

internal static class UniFiOui
{
    public static string FromMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return string.Empty;
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        return hex.Length >= 6 ? hex[..6] : string.Empty;
    }
}
