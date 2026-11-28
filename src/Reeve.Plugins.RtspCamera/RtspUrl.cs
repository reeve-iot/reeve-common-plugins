using System.Diagnostics.CodeAnalysis;

namespace Reeve.Plugins.RtspCamera;

public sealed record RtspUrl
{
    private RtspUrl(string value) => Value = value;

    public string Value { get; }

    public override string ToString() => Value;

    public static bool TryParse(
        string? candidate,
        [NotNullWhen(true)] out RtspUrl? url,
        [NotNullWhen(false)] out string? error)
    {
        url = null;
        error = null;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            error = "Enter the RTSP stream URL, e.g. rtsp://192.168.1.50:554/stream1.";
            return false;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            error = "This is not a valid URL. The expected format is rtsp://host[:port]/path.";
            return false;
        }

        if (!string.Equals(uri.Scheme, "rtsp", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, "rtsps", StringComparison.OrdinalIgnoreCase))
        {
            error = $"The URL must start with rtsp:// or rtsps:// (got {uri.Scheme}://).";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "The URL carries a login or a password. Enter the bare URL and put the "
                  + "credentials in the Username and Password fields — otherwise the password "
                  + "would end up in the logs.";
            return false;
        }

        if (string.IsNullOrEmpty(uri.Host))
        {
            error = "The URL has no host.";
            return false;
        }

        url = new RtspUrl(candidate);
        return true;
    }
}
