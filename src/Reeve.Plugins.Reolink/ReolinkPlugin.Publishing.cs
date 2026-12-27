using System.Collections.Concurrent;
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
    private readonly Dictionary<int, ReolinkChannel> _known = [];

    private const int FirstReadings = 3;

    private ReolinkHost? _hostState;
    private readonly Dictionary<int, int> _incompleteReadings = [];
    private readonly ConcurrentDictionary<string, bool> _strangers = new(StringComparer.Ordinal);
    private DateTimeOffset _describeDue;
    private DateTimeOffset _loginNotBefore;

    private string CameraId(int channel) => ReolinkCanonical.CameraSourceId(_instanceId, _device!, channel);

    private string SirenId(int channel) => ReolinkCanonical.SirenSourceId(_instanceId, _device!, channel);

    private void ForgetPublished()
    {
        _device = null;
        _otherDeviceAnswers = false;
        _announced.Clear();
        _availability.Clear();
        _detections.Clear();
        _sirens.Clear();
        _known.Clear();
        _hostState = null;
        _incompleteReadings.Clear();
        _described = false;
    }

    private async Task DescribeAsync(ReolinkApiClient api, CancellationToken ct)
    {
        _describeNow = false;
        ReolinkHost host;
        try
        {
            host = await ReolinkReader.DescribeAsync(api, _config!.Username, _known, ct).ConfigureAwait(false);
        }
        catch (ReolinkDescriptionException ex) when (_hostState is not null)
        {
            _notice = $"The settings of the device could not be read: {ex.Message}. Reeve keeps the last known ones.";
            _describeDue = Clock.GetUtcNow() + RetryInterval;
            await PollDetectionsAsync(api, ct).ConfigureAwait(false);
            return;
        }

        var partial = host.Channels.Any(c => c.Kept.Count > 0 || c.Missing.Count > 0);
        _device = host.Identity;
        _hostState = host;
        _describeDue = Clock.GetUtcNow() + (partial ? RetryInterval : DescribeInterval);
        _notice = RtspNotice(host) ?? PartialNotice(host.Channels);

        foreach (var gone in _known.Values.Where(known => host.Channels.All(c => c.Index != known.Index)).ToList())
        {
            await LoseAsync(gone, ct).ConfigureAwait(false);
        }

        var waiting = false;
        foreach (var channel in host.Channels)
        {
            var incomplete = IsFirstReadingIncomplete(channel);
            waiting |= incomplete;
            await PublishReadingAsync(channel, incomplete, ct).ConfigureAwait(false);
        }

        _describeNow |= waiting;
        _described |= !waiting;
    }

    private bool IsFirstReadingIncomplete(ReolinkChannel channel)
    {
        if (!channel.Online || channel.Missing.Count == 0 || _announced.ContainsKey(CameraId(channel.Index)))
        {
            _incompleteReadings.Remove(channel.Index);
            return false;
        }

        var readings = _incompleteReadings.GetValueOrDefault(channel.Index) + 1;
        _incompleteReadings[channel.Index] = readings;
        return readings < FirstReadings;
    }

    private async Task PublishReadingAsync(ReolinkChannel channel, bool incomplete, CancellationToken ct)
    {
        if (!channel.Online)
        {
            await LoseAsync(channel, ct).ConfigureAwait(false);
            return;
        }

        _known[channel.Index] = channel;
        if (incomplete)
        {
            return;
        }

        var sourceId = CameraId(channel.Index);
        await AnnounceAsync(sourceId, channel, ct).ConfigureAwait(false);
        await ReportAsync(sourceId, channel.Index, channel.Detections, ct).ConfigureAwait(false);
        await PublishStateAsync(channel, ct).ConfigureAwait(false);
    }

    private async Task LoseAsync(ReolinkChannel channel, CancellationToken ct)
    {
        _detections.Remove(channel.Index);
        await PublishAvailabilityAsync(channel, online: false, ct).ConfigureAwait(false);
    }

    private async Task ReportStrangersOfflineAsync(CancellationToken ct)
    {
        foreach (var sourceId in _strangers.Keys)
        {
            await SetAvailabilityAsync(sourceId, online: false, ct).ConfigureAwait(false);
            _strangers.TryRemove(sourceId, out _);
        }
    }

    private string? RtspNotice(ReolinkHost host)
    {
        if (!host.RtspEnabled)
        {
            return "RTSP is turned off on the device, so the media plane cannot pull the picture; turn it on under Network, Advanced, Port settings.";
        }

        return host.RtspPort is { } port && port != _config!.RtspPort
            ? $"The device serves RTSP on port {port} and this instance is configured for {_config.RtspPort}, so the media plane cannot pull the picture."
            : null;
    }

    private static string? PartialNotice(IReadOnlyList<ReolinkChannel> channels)
    {
        var parts = channels.Where(c => c.Kept.Count > 0)
            .Select(c => $"{c.Name} keeps the last known answer to {string.Join(", ", c.Kept)}")
            .Concat(channels.Where(c => c.Missing.Count > 0)
                .Select(c => $"{c.Name} is shown without what {string.Join(", ", c.Missing)} would tell"))
            .ToList();
        return parts.Count == 0 ? null : $"The device failed to read some settings: {string.Join("; ", parts)}.";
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

            var sourceId = CameraId(channel.Index);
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
            _known[channel.Index] = channel;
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
                ReolinkCanonical.ToDiscoveredSiren(SirenId(channel.Index), channel), ct)
                .ConfigureAwait(false);
        }

        _announced[sourceId] = signature;
        LogAnnounced(_logger, channel.Name, channel.Index);
    }

    private async Task PublishStateAsync(ReolinkChannel channel, CancellationToken ct)
    {
        var now = Clock.GetUtcNow();
        var sourceId = CameraId(channel.Index);
        await _host.DeviceEvents.DeviceStateChangedAsync(
            sourceId, ReolinkCanonical.ToCanonical(sourceId, channel, online: true, now), null, ct).ConfigureAwait(false);
        if (channel.HasSiren && _sirens.TryGetValue(channel.Index, out var sounding))
        {
            var sirenId = SirenId(channel.Index);
            await _host.DeviceEvents.DeviceStateChangedAsync(
                sirenId,
                ReolinkCanonical.ToCanonicalSiren(sirenId, channel, online: true, sounding, now),
                null, ct).ConfigureAwait(false);
        }

        await PublishAvailabilityAsync(channel, online: true, ct).ConfigureAwait(false);
    }

    private async Task PublishAvailabilityAsync(ReolinkChannel channel, bool online, CancellationToken ct)
    {
        var sourceId = CameraId(channel.Index);
        if (!_announced.ContainsKey(sourceId))
        {
            return;
        }

        await SetAvailabilityAsync(sourceId, online, ct).ConfigureAwait(false);
        if (channel.HasSiren || _availability.ContainsKey(SirenId(channel.Index)))
        {
            await SetAvailabilityAsync(SirenId(channel.Index), online, ct)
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
