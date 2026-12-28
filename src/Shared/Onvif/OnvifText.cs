namespace Reeve.Plugins.Shared.Onvif;

internal static class OnvifText
{
    public static string Printable(string text, int longest)
    {
        var clean = string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c)).Trim();
        return clean.Length <= longest ? clean : $"{clean[..longest]}…";
    }
}
