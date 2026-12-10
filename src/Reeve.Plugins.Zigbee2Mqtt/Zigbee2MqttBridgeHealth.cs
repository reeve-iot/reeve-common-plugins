using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Zigbee2Mqtt;

internal sealed class Zigbee2MqttBridgeHealth(Zigbee2MqttSettings settings)
{
    private PluginHealthStatus? status;
    private string? message;
    private DateTimeOffset checkedAt = DateTimeOffset.UtcNow;

    public string? Message => message;

    public PluginHealthReport? Current => status is { } bridge ? new PluginHealthReport(bridge, message, checkedAt) : null;

    public void Reported(bool isOnline, string state)
    {
        status = isOnline ? PluginHealthStatus.Healthy : PluginHealthStatus.Unhealthy;
        message = isOnline ? $"Connected to {settings.Host}:{settings.Port}." : $"Bridge state reported '{state}'.";
        checkedAt = DateTimeOffset.UtcNow;
    }

    public void Forget()
    {
        status = null;
        message = null;
        checkedAt = DateTimeOffset.UtcNow;
    }

    public void Stopped()
    {
        message = "Stopped.";
        checkedAt = DateTimeOffset.UtcNow;
    }
}
