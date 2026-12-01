namespace Reeve.Plugins.HaMqttDiscovery;

/// <summary>
/// Makes text that a device published safe to put in a log line: control characters, line breaks included, become
/// '?', and anything past the maximum length is cut off with an ellipsis.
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
        {
            for (var i = 0; i < state.Length; i++)
                buffer[i] = char.IsControl(state.Value[i]) ? '?' : state.Value[i];
            if (state.Truncated)
                buffer[^1] = '…';
        });
    }
}
