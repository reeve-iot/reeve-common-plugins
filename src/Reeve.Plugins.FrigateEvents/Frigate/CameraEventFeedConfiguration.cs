using System.Globalization;
using System.Text;

namespace Reeve.Plugins.FrigateEvents.Frigate;

public sealed record CameraEventFeedConfiguration(
    string MqttHost,
    int MqttPort,
    string? MqttUsername,
    string? MqttPassword,
    bool MqttUseTls,
    string TopicPrefix,
    string CameraKey,
    bool SoundDetection = false,
    bool ReportMotion = false,
    bool UseMqtt5 = false)
{
    public const string MqttHostKey = "MqttHost";
    public const string MqttPortKey = "MqttPort";
    public const string MqttUsernameKey = "MqttUsername";
    public const string MqttPasswordKey = "MqttPassword";
    public const string MqttUseTlsKey = "MqttUseTls";
    public const string UseMqtt5Key = "UseMqtt5";
    public const string TopicPrefixKey = "TopicPrefix";
    public const string CameraKeyKey = "FrigateCameraName";
    public const string SoundDetectionKey = "SoundDetection";
    public const string ReportMotionKey = "ReportMotion";

    /// <summary>Prints every member but the broker password, which shows only whether one is set.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture,
            $"MqttHost = {MqttHost}, MqttPort = {MqttPort}, MqttUsername = {MqttUsername}, ");
        builder.Append(MqttPassword is null ? "MqttPassword = , " : "MqttPassword = ***, ");
        builder.Append(CultureInfo.InvariantCulture,
            $"MqttUseTls = {MqttUseTls}, TopicPrefix = {TopicPrefix}, CameraKey = {CameraKey}, SoundDetection = {SoundDetection}, ReportMotion = {ReportMotion}, UseMqtt5 = {UseMqtt5}");
        return true;
    }

    public const int DefaultMqttPort = 1883;
    public const string DefaultTopicPrefix = "frigate";

    private static readonly string[] OwnKeys =
    [
        MqttHostKey, MqttPortKey, MqttUsernameKey, MqttPasswordKey, TopicPrefixKey, CameraKeyKey,
    ];

    public static bool TryRead(
        IReadOnlyDictionary<string, string> config,
        out CameraEventFeedConfiguration? feed,
        out IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(config);

        feed = null;
        errors = Array.Empty<string>();

        var switchProblems = new List<string>();
        var sound = ReadSwitch(config, SoundDetectionKey, switchProblems);
        var reportMotion = ReadSwitch(config, ReportMotionKey, switchProblems);
        var useTls = ReadSwitch(config, MqttUseTlsKey, switchProblems);
        var useMqtt5 = ReadSwitch(config, UseMqtt5Key, switchProblems);

        if (!OwnKeys.Any(key => Trimmed(config, key) is not null))
        {
            switchProblems.AddRange(MissingBroker(sound, reportMotion, useTls, useMqtt5));

            errors = switchProblems;
            return switchProblems.Count == 0;
        }

        var problems = new List<string>(switchProblems);

        var host = Trimmed(config, MqttHostKey);
        if (host is null)
        {
            problems.Add($"{MqttHostKey}: enter the address of the broker your Frigate publishes to. "
                       + "Everything this plugin reports arrives over it, so there is nothing to do without one.");
        }
        else if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            problems.Add($"{MqttHostKey}: enter just the broker's address, e.g. 192.0.2.30 — no mqtt://, port "
                       + $"or path. The port goes in {MqttPortKey}.");
        }

        var cameraKey = ReadCameraKey(config, problems);
        var port = ReadPort(config, problems);
        var prefix = ReadTopicPrefix(config, problems);

        errors = problems;
        if (problems.Count > 0)
        {
            return false;
        }

        feed = new CameraEventFeedConfiguration(
            host is ['[', .., ']'] ? host[1..^1] : host!,
            port ?? DefaultMqttPort,
            Trimmed(config, MqttUsernameKey),
            Secret(config, MqttPasswordKey),
            useTls ?? false,
            prefix ?? DefaultTopicPrefix,
            cameraKey!,
            sound ?? false,
            reportMotion ?? false,
            useMqtt5 ?? false);
        return true;
    }

    private static string? ReadCameraKey(IReadOnlyDictionary<string, string> config, List<string> problems)
    {
        var raw = Trimmed(config, CameraKeyKey);
        if (raw is null)
        {
            problems.Add($"{CameraKeyKey}: enter the camera's key as it appears in your Frigate's "
                       + "configuration — it is the topic segment the detections arrive under.");
            return null;
        }

        if (raw.AsSpan().IndexOfAny('/', '+', '#') >= 0)
        {
            problems.Add($"{CameraKeyKey}: the name becomes one segment of an MQTT topic, so it cannot "
                       + "contain /, + or #.");
            return null;
        }

        return raw;
    }

    private static int? ReadPort(IReadOnlyDictionary<string, string> config, List<string> problems)
    {
        var raw = Trimmed(config, MqttPortKey);
        if (raw is null)
        {
            return null;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            problems.Add($"{MqttPortKey}: enter a port between 1 and 65535, or leave it empty for "
                       + $"{DefaultMqttPort}.");
            return null;
        }

        return port;
    }

    private static IEnumerable<string> MissingBroker(bool? sound, bool? reportMotion, bool? useTls, bool? useMqtt5)
    {
        if (sound == true)
        {
            yield return $"{SoundDetectionKey}: this needs a Frigate to listen to — enter the address of "
                       + "the broker it publishes to, or turn this back off.";
        }

        if (reportMotion == true)
        {
            yield return $"{ReportMotionKey}: this needs a Frigate to listen to — enter the address of "
                       + "the broker it publishes to, or turn this back off.";
        }


        if (useTls == true)
        {
            yield return $"{MqttUseTlsKey}: this describes a broker, and this camera names none — enter the "
                       + "address of the one your Frigate publishes to, or turn this back off.";
        }

        if (useMqtt5 == true)
        {
            yield return $"{UseMqtt5Key}: this describes a broker, and this camera names none — enter the "
                       + "address of the one your Frigate publishes to, or turn this back off.";
        }
    }

    private static bool? ReadSwitch(
        IReadOnlyDictionary<string, string> config, string key, List<string> problems)
    {
        var raw = Trimmed(config, key);
        if (raw is null)
        {
            return null;
        }

        if (!bool.TryParse(raw, out var value))
        {
            problems.Add($"{key}: enter true or false.");
            return null;
        }

        return value;
    }

    private static string? ReadTopicPrefix(IReadOnlyDictionary<string, string> config, List<string> problems)
    {
        var raw = Trimmed(config, TopicPrefixKey);
        if (raw is null)
        {
            return null;
        }

        if (raw.AsSpan().IndexOfAny('+', '#') >= 0)
        {
            problems.Add($"{TopicPrefixKey}: + and # are MQTT wildcards, so a prefix containing them "
                       + "would subscribe to topics this camera does not own.");
            return null;
        }

        return raw;
    }

    private static string? Trimmed(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static string? Secret(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) && value.Length > 0 ? value : null;
}
