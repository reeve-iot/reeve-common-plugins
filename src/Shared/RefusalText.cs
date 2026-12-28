using System.Globalization;
using System.Text;

namespace Reeve.Plugins.Shared;

internal static class RefusalText
{
    public static string Clean(string? untrusted, int longest)
    {
        var printable = new StringBuilder();
        foreach (var rune in (untrusted ?? "").EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format) continue;
            printable.Append(Rune.IsControl(rune) ? " " : rune.ToString());
        }

        var line = string.Join(' ', printable.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length <= longest) return line;
        return line[..(char.IsHighSurrogate(line[longest - 1]) ? longest - 1 : longest)];
    }
}
