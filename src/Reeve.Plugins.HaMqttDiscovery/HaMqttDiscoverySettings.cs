using System.Globalization;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed class HaMqttDiscoverySettings
{
    private const int DefaultCommandExpirySeconds = 60;
    private static readonly TimeSpan DefaultRetainedSettleQuiet = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultRetainedSettleMaximum = TimeSpan.FromSeconds(30);

    public required string Host { get; init; }

    public required int Port { get; init; }

    public required string DiscoveryPrefix { get; init; }

    public string? Problem { get; init; }

    public string? Username { get; init; }

    public string? Password { get; init; }

    public bool UseTls { get; init; }

    public bool UseMqtt5 { get; init; }

    public string? CaFilePath { get; init; }

    public int? CommandExpirySeconds { get; init; }

    public HaCommandTopicPolicy? CommandTopics { get; init; }

    public TimeSpan RetainedSettleQuiet { get; init; }

    public TimeSpan RetainedSettleMaximum { get; init; }

    public string StatusTopic => $"{DiscoveryPrefix}/status";

    public static HaMqttDiscoverySettings Read(IReadOnlyDictionary<string, string> config)
    {
        var configuredHost = config.TryGetValue("Host", out var h) ? h.Trim() : string.Empty;
        var host = configuredHost is ['[', .., ']'] ? configuredHost[1..^1] : configuredHost;
        var discoveryPrefix = (config.TryGetValue("DiscoveryPrefix", out var dp) ? dp : "homeassistant").Trim('/');
        var commandTopics = HaCommandTopicPolicy.Create(
            config.GetValueOrDefault(HaCommandTopicPolicy.ConfigKey), discoveryPrefix, out var commandTopicsProblem);
        var useTls = Flag(config, "UseTls");
        return new HaMqttDiscoverySettings
        {
            Host = host,
            Problem = HostProblem(configuredHost, host) ?? DiscoveryPrefixProblem(discoveryPrefix) ?? commandTopicsProblem,
            DiscoveryPrefix = discoveryPrefix,
            CommandTopics = commandTopics,
            Username = Text(config, "Username"),
            Password = Text(config, "Password"),
            UseTls = useTls,
            UseMqtt5 = Flag(config, "UseMqtt5"),
            CaFilePath = Text(config, "CaFile"),
            Port = Integer(config, "Port") ?? (useTls ? 8883 : 1883),
            CommandExpirySeconds = CommandExpiry(Integer(config, "CommandExpirySeconds")),
            RetainedSettleQuiet = Seconds(config, "RetainedConfigSettleSeconds") ?? DefaultRetainedSettleQuiet,
            RetainedSettleMaximum = Seconds(config, "RetainedConfigSettleMaximumSeconds") ?? DefaultRetainedSettleMaximum,
        };
    }

    internal static string? DiscoveryPrefixProblem(string prefix) =>
        prefix.IndexOfAny(['+', '#', '\0']) >= 0 || prefix.StartsWith('$')
            ? "DiscoveryPrefix: enter a plain topic prefix such as homeassistant, without the MQTT wildcards + or # and not starting with $."
            : null;

    private static string? HostProblem(string configuredHost, string host)
    {
        if (configuredHost.Length == 0)
            return "Host: enter the address of the MQTT broker your devices publish to.";
        return Uri.CheckHostName(host) == UriHostNameType.Unknown
            ? "Host: enter just the broker's address, e.g. 192.168.1.20, with no mqtt://, port or path. The port goes in Port."
            : null;
    }

    private static int? CommandExpiry(int? configured)
    {
        if (configured is not { } seconds)
            return DefaultCommandExpirySeconds;
        return seconds > 0 ? seconds : null;
    }

    private static string? Text(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static bool Flag(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var value) && bool.TryParse(value, out var flag) && flag;

    private static int? Integer(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static TimeSpan? Seconds(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var value)
        && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : null;
}
