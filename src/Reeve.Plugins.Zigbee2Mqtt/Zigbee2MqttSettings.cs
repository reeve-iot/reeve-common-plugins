namespace Reeve.Plugins.Zigbee2Mqtt;

internal sealed class Zigbee2MqttSettings
{
    public string? Host { get; private init; }
    public string? ConfigurationError { get; private init; }
    public int Port { get; private init; }
    public string TopicPrefix { get; private init; } = string.Empty;
    public string? Username { get; private init; }
    public string? Password { get; private init; }
    public bool UseTls { get; private init; }
    public bool UseMqtt5 { get; private init; }
    public string? CaFilePath { get; private init; }
    public int? CommandExpirySeconds { get; private init; }
    public TimeSpan RemovalGracePeriod { get; private init; }

    internal static Zigbee2MqttSettings Read(IReadOnlyDictionary<string, string> config)
    {
        var host = ReadBrokerHost(config, out var configurationError);
        var useTls = ReadFlag(config, "UseTls");
        return new Zigbee2MqttSettings
        {
            Host = host,
            ConfigurationError = configurationError,
            Port = config.TryGetValue("Port", out var p) && int.TryParse(p, out var portVal) ? portVal : DefaultPort(useTls),
            TopicPrefix = (config.TryGetValue("TopicPrefix", out var tp) ? tp : "zigbee2mqtt").Trim('/'),
            Username = ReadOptionalText(config, "Username"),
            Password = ReadOptionalText(config, "Password"),
            UseTls = useTls,
            UseMqtt5 = ReadFlag(config, "UseMqtt5"),
            CaFilePath = ReadOptionalText(config, "CaFile"),
            CommandExpirySeconds = ReadCommandExpirySeconds(config),
            RemovalGracePeriod = ReadRemovalGracePeriod(config),
        };
    }

    private static int DefaultPort(bool useTls) => useTls ? 8883 : 1883;

    private static TimeSpan ReadRemovalGracePeriod(IReadOnlyDictionary<string, string> config) =>
        config.TryGetValue("RemovalGraceMinutes", out var grace) && int.TryParse(grace, out var minutes) && minutes > 0
            ? TimeSpan.FromMinutes(minutes)
            : TimeSpan.FromMinutes(10);

    private static int? ReadCommandExpirySeconds(IReadOnlyDictionary<string, string> config)
    {
        if (!config.TryGetValue("CommandExpirySeconds", out var ce) || !int.TryParse(ce, out var ceVal))
        {
            return 60;
        }

        return ceVal > 0 ? ceVal : null;
    }

    private static bool ReadFlag(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var raw) && bool.TryParse(raw, out var value) && value;

    private static string? ReadOptionalText(IReadOnlyDictionary<string, string> config, string key) =>
        config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static string? ReadBrokerHost(IReadOnlyDictionary<string, string> config, out string? error)
    {
        var raw = config.TryGetValue(Zigbee2MqttPluginFactory.HostKey, out var value) ? value?.Trim() : null;
        if (string.IsNullOrEmpty(raw))
        {
            error = $"{Zigbee2MqttPluginFactory.HostKey}: enter the address of the MQTT broker your Zigbee2MQTT bridge publishes to.";
            return null;
        }

        if (Uri.CheckHostName(raw) == UriHostNameType.Unknown)
        {
            error = $"{Zigbee2MqttPluginFactory.HostKey}: enter just the broker's address, with no mqtt://, port or path. The port goes in Port.";
            return null;
        }

        error = null;
        return raw is ['[', .., ']'] ? raw[1..^1] : raw;
    }
}
