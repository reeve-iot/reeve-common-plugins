using System.Diagnostics.CodeAnalysis;
using Reeve.Plugins.RtspCamera.Onvif;

namespace Reeve.Plugins.RtspCamera;

public sealed record CameraConfiguration(
    string CameraName,
    RtspUrl StreamUrl,
    string? Username,
    string? Password,
    OnvifEndpoint? Onvif = null)
{
    public const string CameraNameKey = "CameraName";
    public const string StreamUrlKey = "StreamUrl";
    public const string UsernameKey = "Username";
    public const string PasswordKey = "Password";
    public const string OnvifHostKey = "OnvifHost";
    public const string OnvifPortKey = "OnvifPort";
    public const string OnvifUsernameKey = "OnvifUsername";
    public const string OnvifPasswordKey = "OnvifPassword";

    public const int DefaultOnvifPort = 8000;

    public string SourceId(Guid instanceId) => $"camera-{instanceId}";

    // The stream URL can carry a token in its path or query, and the password is a secret: neither may reach a log
    // line or an exception message through the compiler-generated record ToString().
    public override string ToString() =>
        $"CameraConfiguration {{ CameraName = {CameraName}, Username = {Username}, Onvif = {Onvif?.ToString() ?? "none"} }}";

    public static bool HasOnvif(IReadOnlyDictionary<string, string> config) => Trimmed(config, OnvifHostKey) is not null;

    public static bool TryRead(
        IReadOnlyDictionary<string, string> config,
        [NotNullWhen(true)] out CameraConfiguration? camera,
        out IReadOnlyList<string> errors)
    {
        camera = null;
        var problems = new List<string>();

        var name = Trimmed(config, CameraNameKey);
        if (name is null)
        {
            problems.Add($"{CameraNameKey}: enter the camera name.");
        }

        RtspUrl? stream = null;
        var rawStream = Trimmed(config, StreamUrlKey);
        if (rawStream is null)
        {
            problems.Add($"{StreamUrlKey}: enter the RTSP stream URL.");
        }
        else if (!RtspUrl.TryParse(rawStream, out stream, out var streamError))
        {
            problems.Add($"{StreamUrlKey}: {streamError}");
        }

        var onvif = ReadOnvif(config, problems);

        errors = problems;
        if (problems.Count > 0)
        {
            return false;
        }

        camera = new CameraConfiguration(
            name!,
            stream!,
            Trimmed(config, UsernameKey),
            Untrimmed(config, PasswordKey),
            onvif);
        return true;
    }

    private static OnvifEndpoint? ReadOnvif(IReadOnlyDictionary<string, string> config, List<string> problems)
    {
        var host = Trimmed(config, OnvifHostKey);
        var rawPort = Trimmed(config, OnvifPortKey);
        var username = Trimmed(config, OnvifUsernameKey);
        var password = Untrimmed(config, OnvifPasswordKey);

        if (host is null)
        {
            if (rawPort is not null || username is not null || password is not null)
            {
                problems.Add($"{OnvifHostKey}: enter the camera's ONVIF address, or clear the other ONVIF fields.");
            }

            return null;
        }

        if (host is ['[', .., ']'])
        {
            host = host[1..^1];
        }

        var valid = true;
        if (host.Contains('%') || Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            problems.Add($"{OnvifHostKey}: enter just the address, e.g. 192.0.2.10 — no http://, port or path.");
            valid = false;
        }

        var port = DefaultOnvifPort;
        if (rawPort is not null && (!int.TryParse(rawPort, out port) || port is < 1 or > 65535))
        {
            problems.Add($"{OnvifPortKey}: enter a port between 1 and 65535, or leave it empty for {DefaultOnvifPort}.");
            valid = false;
        }

        if ((username is null) != (password is null))
        {
            problems.Add($"{OnvifUsernameKey}: enter both the ONVIF username and its password, or neither.");
            valid = false;
        }

        return valid ? new OnvifEndpoint(host, port, username, password) : null;
    }

    private static string? Trimmed(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static string? Untrimmed(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) && value.Length > 0 ? value : null;
}
