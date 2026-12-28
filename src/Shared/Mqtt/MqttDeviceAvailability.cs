using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Shared.Mqtt;

internal sealed partial class MqttDeviceAvailability(
    Guid instanceId,
    IPluginHostServices host,
    Func<IReadOnlyCollection<string>> knownDevices,
    Func<string, bool> followsAvailability)
{
    private const int MaxRemembered = 16384;

    private readonly ConcurrentDictionary<string, bool> _reported = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _isLinkDown;
    private volatile bool _isBridgeDown;

    public bool IsLinkDown => _isLinkDown;

    public bool IsBridgeDown => _isBridgeDown;

    public async Task ReportAsync(string deviceSourceId, bool online, bool isLiveMessage, CancellationToken cancellationToken)
    {
        if (_reported.ContainsKey(deviceSourceId) || _reported.Count < MaxRemembered)
            _reported[deviceSourceId] = online;
        if (IsUnreachable(isLiveMessage)) return;
        await host.DeviceEvents.DeviceAvailabilityChangedAsync(deviceSourceId, online, cancellationToken);
        if (_isLinkDown) await TrySendAsync(deviceSourceId, online: false, cancellationToken);
    }

    public Task KeepOfflineAsync(string deviceSourceId, bool isLiveMessage, CancellationToken cancellationToken) =>
        IsUnreachable(isLiveMessage) || (!isLiveMessage && IsReportedOffline(deviceSourceId))
            ? TrySendAsync(deviceSourceId, online: false, cancellationToken)
            : Task.CompletedTask;

    public async Task LinkLostAsync(CancellationToken cancellationToken)
    {
        _isLinkDown = true;
        await ReportAllOfflineAsync("The broker cannot be reached", cancellationToken);
    }

    public async Task LinkRestoredAsync(CancellationToken cancellationToken)
    {
        _isLinkDown = false;
        if (!_isBridgeDown) await ReportAllReturnedAsync(cancellationToken);
    }

    public async Task BridgeLostAsync(CancellationToken cancellationToken)
    {
        if (_isBridgeDown) return;
        _isBridgeDown = true;
        await ReportAllOfflineAsync("The bridge is offline", cancellationToken);
    }

    public async Task BridgeRestoredAsync(CancellationToken cancellationToken)
    {
        if (!_isBridgeDown) return;
        _isBridgeDown = false;
        if (!_isLinkDown) await ReportAllReturnedAsync(cancellationToken);
    }

    public void MoveReport(string fromId, string toId)
    {
        if (!string.Equals(fromId, toId, StringComparison.OrdinalIgnoreCase) && _reported.TryRemove(fromId, out var online))
            _reported[toId] = online;
    }

    public void Forget(string deviceSourceId) => _reported.TryRemove(deviceSourceId, out _);

    public void ForgetAll()
    {
        _reported.Clear();
        _isLinkDown = false;
        _isBridgeDown = false;
    }

    private bool IsUnreachable(bool isLiveMessage) => _isLinkDown || (_isBridgeDown && !isLiveMessage);

    private async Task ReportAllOfflineAsync(string cause, CancellationToken cancellationToken)
    {
        var devices = knownDevices();
        if (devices.Count == 0) return;
        LogDevicesUnavailable(host.Logger, instanceId, cause, devices.Count);
        foreach (var device in devices)
            await TrySendAsync(device, online: false, cancellationToken);
    }

    private async Task ReportAllReturnedAsync(CancellationToken cancellationToken)
    {
        foreach (var device in knownDevices().Where(device => !IsReportedOffline(device)))
            await TrySendAsync(device, online: true, cancellationToken);
    }

    private bool IsReportedOffline(string deviceSourceId) =>
        _reported.TryGetValue(deviceSourceId, out var online) && !online && followsAvailability(deviceSourceId);

    private async Task TrySendAsync(string deviceSourceId, bool online, CancellationToken cancellationToken)
    {
        try
        {
            await host.DeviceEvents.DeviceAvailabilityChangedAsync(deviceSourceId, online, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            host.Logger.LogWarning(ex, "[Mqtt:{InstanceId}] Could not report a device {Availability}.", instanceId, online ? "available" : "unavailable");
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[Mqtt:{InstanceId}] {Cause}: {DeviceCount} device(s) are unavailable until it returns.")]
    private static partial void LogDevicesUnavailable(ILogger logger, Guid instanceId, string cause, int deviceCount);
}
