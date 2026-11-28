using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using MsEventId = Microsoft.Extensions.Logging.EventId;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Reeve.Plugins.ESPHome.Tests;

internal sealed class DeviceEventLog
{
    private readonly ConcurrentQueue<TypedDiscoveredDevice> discovered = new();
    private readonly ConcurrentQueue<(string SourceId, CanonicalDevice Device, string RawJson)> states = new();

    public IReadOnlyList<(string SourceId, CanonicalDevice Device, string RawJson)> States => states.ToArray();
    public IReadOnlyList<TypedDiscoveredDevice> Discovered => discovered.ToArray();

    public static DeviceEventLog AttachTo(IPluginHostServices host)
    {
        var log = new DeviceEventLog();
        host.DeviceEvents
            .When(e => e.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()))
            .Do(call => log.discovered.Enqueue(call.ArgAt<TypedDiscoveredDevice>(0)));
        host.DeviceEvents
            .When(e => e.DeviceStateChangedAsync(
                Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => log.states.Enqueue(
                (call.ArgAt<string>(0), call.ArgAt<CanonicalDevice>(1), call.ArgAt<string>(2))));
        return log;
    }

    public Task WaitForDiscoveryAsync(Func<TypedDiscoveredDevice, bool> match, string what) =>
        TestWaits.WaitUntilAsync(() => discovered.Any(match), what);

    public Task WaitForStateAsync(string sourceId, Func<string, bool>? rawMatches = null) =>
        TestWaits.WaitUntilAsync(
            () => states.Any(s => s.SourceId == sourceId && (rawMatches is null || rawMatches(s.RawJson))),
            $"a canonical state for {sourceId}");
}

internal sealed class LogSignal(string marker) : ILogger
{
    private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Reached => reached.Task;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(MsLogLevel logLevel) => true;

    public void Log<TState>(
        MsLogLevel logLevel, MsEventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (formatter(state, exception).Contains(marker, StringComparison.Ordinal))
        {
            reached.TrySetResult();
        }
    }
}
