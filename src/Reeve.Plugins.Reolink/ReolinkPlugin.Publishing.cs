using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Plugins.Reolink.Api;

namespace Reeve.Plugins.Reolink;

public sealed partial class ReolinkPlugin
{
    private readonly SemaphoreSlim _work = new(1, 1);
    private readonly Dictionary<string, string> _announced = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _availability = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ReolinkDetections> _detections = [];
    private readonly Dictionary<int, bool> _sirens = [];

    private ReolinkHost? _hostState;
    private DateTimeOffset _describeDue;
    private DateTimeOffset _loginNotBefore;

    private void ForgetPublished()
    {
        _announced.Clear();
        _availability.Clear();
        _detections.Clear();
        _sirens.Clear();
        _hostState = null;
    }

    private async Task DescribeAsync(ReolinkApiClient api, CancellationToken ct)
    {
        _describeNow = false;
        var host = await ReolinkReader.DescribeAsync(api, _config!.Username, ct).ConfigureAwait(false);
        _hostState = host;
        _describeDue = Clock.GetUtcNow() + DescribeInterval;
        _notice = !host.RtspEnabled
            ? "RTSP is turned off on the device, so the media plane cannot pull the picture; turn it on under Network, Advanced, Port settings."
            : host.RtspPort != _config.RtspPort
                ? $"The device serves RTSP on port {host.RtspPort} and this instance is configured for {_config.RtspPort}, so the media plane cannot pull the picture."
                : null;

        foreach (var channel in host.Channels)
        {
            var sourceId = ReolinkCanonical.CameraSourceId(_instanceId, channel.Index);
            if (!channel.Online)
            {
                _detections.Remove(channel.Index);
                await PublishAvailabilityAsync(channel, online: false, ct).ConfigureAwait(false);
                continue;
            }

            await AnnounceAsync(sourceId, channel, ct).ConfigureAwait(false);
            await ReportAsync(sourceId, channel.Index, channel.Detections, ct).ConfigureAwait(false);
            await PublishStateAsync(channel, ct).ConfigureAwait(false);
        }
    }

    private async Task PollDetectionsAsync(ReolinkApiClient api, CancellationToken ct)
    {
        var host = _hostState!;
        var watched = host.Channels.Where(c => c.Online && c.EventSource != ReolinkEventSource.None).ToList();
        var requests = watched.Select(ReolinkReader.DetectionRequests).ToList();
        if (requests.Count == 0)
        {
            return;
        }

        var replies = await api.SendAsync([.. requests.SelectMany(r => r)], ct).ConfigureAwait(false);
        var offset = 0;
        for (var i = 0; i < watched.Count; i++)
        {
            var channel = watched[i];
            var detections = ReolinkReader.ReadDetections(channel, [.. replies.Skip(offset).Take(requests[i].Count)]);
            offset += requests[i].Count;

            var sourceId = ReolinkCanonical.CameraSourceId(_instanceId, channel.Index);
            await ReportAsync(sourceId, channel.Index, detections, ct).ConfigureAwait(false);
            if (detections?.Motion != channel.Detections?.Motion)
            {
                await PublishStateAsync(Replace(channel with { Detections = detections }), ct).ConfigureAwait(false);
            }
            else
            {
                Replace(channel with { Detections = detections });
            }
        }
    }

    private ReolinkChannel Replace(ReolinkChannel channel)
    {
        if (_hostState is { } host)
        {
            _hostState = host with { Channels = [.. host.Channels.Select(c => c.Index == channel.Index ? channel : c)] };
        }

        return channel;
    }

    private async Task AnnounceAsync(string sourceId, ReolinkChannel channel, CancellationToken ct)
    {
        var signature = ReolinkCanonical.Signature(channel);
        if (_announced.TryGetValue(sourceId, out var known) && known == signature)
        {
            return;
        }

        await _host.DeviceEvents.DeviceDiscoveredAsync(ReolinkCanonical.ToDiscovered(sourceId, channel), ct)
            .ConfigureAwait(false);
        if (channel.HasSiren)
        {
            await _host.DeviceEvents.DeviceDiscoveredAsync(
                ReolinkCanonical.ToDiscoveredSiren(ReolinkCanonical.SirenSourceId(_instanceId, channel.Index), channel), ct)
                .ConfigureAwait(false);
        }

        _announced[sourceId] = signature;
        LogAnnounced(_logger, channel.Name, channel.Index);
    }

    private async Task PublishStateAsync(ReolinkChannel channel, CancellationToken ct)
    {
        var now = Clock.GetUtcNow();
        var sourceId = ReolinkCanonical.CameraSourceId(_instanceId, channel.Index);
        await _host.DeviceEvents.DeviceStateChangedAsync(
            sourceId, ReolinkCanonical.ToCanonical(sourceId, channel, online: true, now), null, ct).ConfigureAwait(false);
        if (channel.HasSiren && _sirens.TryGetValue(channel.Index, out var sounding))
        {
            var sirenId = ReolinkCanonical.SirenSourceId(_instanceId, channel.Index);
            await _host.DeviceEvents.DeviceStateChangedAsync(
                sirenId,
                ReolinkCanonical.ToCanonicalSiren(sirenId, channel, online: true, sounding, now),
                null, ct).ConfigureAwait(false);
        }

        await PublishAvailabilityAsync(channel, online: true, ct).ConfigureAwait(false);
    }

    private async Task PublishAvailabilityAsync(ReolinkChannel channel, bool online, CancellationToken ct)
    {
        var sourceId = ReolinkCanonical.CameraSourceId(_instanceId, channel.Index);
        if (!_announced.ContainsKey(sourceId))
        {
            return;
        }

        await SetAvailabilityAsync(sourceId, online, ct).ConfigureAwait(false);
        if (channel.HasSiren || _availability.ContainsKey(ReolinkCanonical.SirenSourceId(_instanceId, channel.Index)))
        {
            await SetAvailabilityAsync(ReolinkCanonical.SirenSourceId(_instanceId, channel.Index), online, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task SetAvailabilityAsync(string sourceId, bool online, CancellationToken ct)
    {
        if (_availability.TryGetValue(sourceId, out var known) && known == online)
        {
            return;
        }

        await _host.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, online, ct).ConfigureAwait(false);
        _availability[sourceId] = online;
    }

    private async Task MarkAllOfflineAsync(CancellationToken ct)
    {
        _detections.Clear();
        foreach (var sourceId in _availability.Where(known => known.Value).Select(known => known.Key).ToList())
        {
            await SetAvailabilityAsync(sourceId, online: false, ct).ConfigureAwait(false);
        }
    }

    private async Task ReportAsync(string sourceId, int channel, ReolinkDetections? now, CancellationToken ct)
    {
        if (now is null)
        {
            _detections.Remove(channel);
            return;
        }

        _detections.TryGetValue(channel, out var before);
        _detections[channel] = now;
        var at = Clock.GetUtcNow();

        if (now.Motion is true)
        {
            await EmitAsync(sourceId, DeviceEventTypeTokens.CameraMotionDetected, new DeviceEventPayload(), at, ct)
                .ConfigureAwait(false);
        }

        if (before is null)
        {
            return;
        }

        foreach (var vendorClass in now.ActiveAi.Except(before.ActiveAi))
        {
            if (ReolinkCanonical.ObjectClasses.TryGetValue(vendorClass, out var objectClass))
            {
                await EmitAsync(sourceId, DeviceEventTypeTokens.CameraObjectDetected,
                    new DeviceEventPayload(ObjectClass: objectClass), at, ct).ConfigureAwait(false);
            }
        }

        if (now.Visitor && !before.Visitor)
        {
            await EmitAsync(sourceId, DeviceEventTypeTokens.CameraDoorbellPressed, new DeviceEventPayload(), at, ct)
                .ConfigureAwait(false);
        }
    }

    private Task EmitAsync(string sourceId, string eventType, DeviceEventPayload payload, DateTimeOffset at, CancellationToken ct) =>
        _host.DeviceEvents.DeviceEventOccurredAsync(
            sourceId, new DeviceEventOccurredEvent(Guid.Empty, eventType, payload, at), rawPayload: null, observedAtUtc: at, ct);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reolink camera {Name} on channel {Channel} is declared.")]
    private static partial void LogAnnounced(ILogger logger, string name, int channel);
}
