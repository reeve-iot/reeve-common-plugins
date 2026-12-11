using System.Globalization;
using System.Text;

namespace Reeve.Plugins.HaMqttDiscovery;

/// <summary>
/// Makes text that a device published safe to put in a log line: control characters (line breaks included), the
/// Unicode line and paragraph separators, format characters (bidirectional controls, zero-width joiners, tag
/// characters) and lone surrogates become '?', and anything past the maximum length is cut off with an ellipsis.
/// </summary>
internal static class HaLogText
{
    public const int DefaultMaxLength = 128;

    public static string Safe(string? value, int maxLength = DefaultMaxLength)
    {
        if (string.IsNullOrEmpty(value))
            return value ?? string.Empty;
        var truncated = value.Length > maxLength;
        var length = truncated ? maxLength : value.Length;
        return string.Create(length + (truncated ? 1 : 0), (Value: value, Length: length, Truncated: truncated), static (buffer, state) =>
            Fill(buffer, state.Value, state.Length, state.Truncated));
    }

    private static void Fill(Span<char> buffer, string value, int length, bool truncated)
    {
        var i = 0;
        while (i < length)
        {
            var width = UnitsAt(value, i, out var unsafeHere);
            var cut = i + width > length;
            for (var j = 0; j < width && i + j < length; j++)
                buffer[i + j] = unsafeHere || cut ? '?' : value[i + j];
            i += width;
        }
        if (truncated)
            buffer[^1] = '…';
    }

    /// <summary>Whether <paramref name="value"/> holds a character <see cref="Safe"/> would replace.</summary>
    public static bool HasUnsafeCharacter(string value)
    {
        var i = 0;
        while (i < value.Length)
        {
            i += UnitsAt(value, i, out var unsafeHere);
            if (unsafeHere)
                return true;
        }
        return false;
    }

    /// <summary>
    /// The number of UTF-16 units of the character at <paramref name="index"/> (two for a surrogate pair), and whether
    /// it is a control character, a line or paragraph separator or a format character (Unicode category Cf, such as
    /// bidirectional controls, zero-width joiners and tag characters). A lone surrogate counts as unsafe.
    /// </summary>
    private static int UnitsAt(string value, int index, out bool isUnsafe)
    {
        if (Rune.TryGetRuneAt(value, index, out var rune))
        {
            isUnsafe = Rune.IsControl(rune)
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format;
            return rune.Utf16SequenceLength;
        }
        isUnsafe = true;
        return 1;
    }
}
