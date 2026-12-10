using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery;

internal sealed partial class HaStateReporter(Guid instanceId, IPluginHostServices hostServices, HaIngestState ingest, ILogger logger)
{

    public async Task ReportAvailabilityAsync(
        HaDeviceRegistry.AvailabilityEntry entry, string topic, string payload, CancellationToken cancellationToken)
    {
        if (HaStateIngest.Availability(entry, payload) is not { } online)
        {
            LogAvailabilityPayloadIgnored(logger, instanceId, topic);
            return;
        }
        foreach (var deviceSourceId in entry.DeviceSourceIds)
        {
            await hostServices.DeviceEvents.DeviceAvailabilityChangedAsync(deviceSourceId, online, cancellationToken);
        }
    }

    public async Task ReportStateAsync(
        IReadOnlyList<HaDeviceRegistry.StateSubscriptionEntry> entries, string payload, DateTimeOffset receivedAtUtc, bool retained,
        CancellationToken cancellationToken)
    {
        foreach (var device in entries.GroupBy(e => e.DeviceSourceId, StringComparer.OrdinalIgnoreCase))
        {
            var stateCache = ingest.DeviceStates.GetOrAdd(device.Key, _ => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
            var reportedStateKeys = retained ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string? stateJson = null;
            lock (stateCache)
            {
                var applied = false;
                foreach (var entry in device)
                    applied |= HaStateIngest.Apply(entry, payload, stateCache, reportedStateKeys);
                if (applied)
                    stateJson = BuildStateJsonLocked(stateCache);
            }

            if (stateJson is not null)
            {
                await ReportDeviceStateAsync(
                    device.Key, stateJson, receivedAtUtc, reportedStateKeys ?? HaReportedKeys.None, cancellationToken);
            }
        }
    }

    private async Task ReportDeviceStateAsync(
        string deviceSourceId, string stateJson, DateTimeOffset receivedAtUtc, IReadOnlySet<string> reportedStateKeys,
        CancellationToken cancellationToken)
    {
        if (ingest.Registry.TryGetDiscoveredDevice(deviceSourceId, out var discovered) && discovered is not null)
        {
            var canonical = HaMqttStateParser.Parse(
                discovered,
                id: Guid.Empty,
                sourceId: deviceSourceId,
                friendlyName: discovered.FriendlyName,
                rawPayload: stateJson,
                online: true,
                lastUpdateUtc: receivedAtUtc,
                reportedStateKeys: reportedStateKeys);

            if (canonical is not null)
            {
                await hostServices.DeviceEvents.DeviceStateChangedAsync(deviceSourceId, canonical, stateJson, cancellationToken);
                return;
            }
        }

        await hostServices.DeviceEvents.DeviceStateChangedAsync(deviceSourceId, stateJson, cancellationToken);
    }

    private static string BuildStateJsonLocked(Dictionary<string, string> state)
    {
        using var ms = new MemoryStream();
        using var writer = new Utf8JsonWriter(ms);
        writer.WriteStartObject();

        foreach (var (key, rawValue) in state)
        {
            writer.WritePropertyName(key);
            try
            {
                using var doc = JsonDocument.Parse(rawValue);
                doc.RootElement.WriteTo(writer);
            }
            catch (Exception)
            {
                writer.WriteStringValue(rawValue);
            }
        }

        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[HaDiscovery:{Id}] Availability payload on {Topic} matches neither available nor not-available; ignored.")]
    private static partial void LogAvailabilityPayloadIgnored(ILogger logger, Guid id, string topic);
}
