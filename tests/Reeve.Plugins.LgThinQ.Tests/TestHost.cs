using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.LgThinQ.Simulator;

namespace Reeve.Plugins.LgThinQ.Tests;

internal sealed class Signal
{
    private TaskCompletionSource changed = New();

    public void Raise() => Interlocked.Exchange(ref changed, New()).TrySetResult();

    public async Task UntilAsync(Func<bool> holds, string what)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var next = Volatile.Read(ref changed).Task;
            if (holds())
            {
                return;
            }

            try
            {
                await next.WaitAsync(patience.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Never observed: {what}.");
            }
        }
    }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class ShiftedClock : TimeProvider
{
    private readonly DateTimeOffset origin = System.GetUtcNow();
    private long shift;

    public DateTimeOffset Start { get; init; } = new(2024, 10, 10, 13, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref shift, by.Ticks);

    public override DateTimeOffset GetUtcNow() => Start + (System.GetUtcNow() - origin) + TimeSpan.FromTicks(Interlocked.Read(ref shift));
}

internal sealed class StoredSettings : ISettingsStoreAccess, IIntegrationSettingsStore
{
    public ConcurrentDictionary<string, object?> Values { get; } = new();

    public Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct) => action(this, ct);

    public Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct) => action(this, ct);

    public Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task SaveInstanceConfigAsync(
        Guid instanceId, IReadOnlyDictionary<string, string> config, IEnumerable<string>? sensitiveFieldNames, DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task DeleteInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task SaveValueAsync<TValue>(
        string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
    {
        Values[$"{integrationKey}/{settingKey}"] = value;
        return Task.CompletedTask;
    }

    public Task SaveValueAsync<TValue>(
        string integrationKey, string settingKey, TValue value, JsonTypeInfo<TValue> typeInfo, DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken) => SaveValueAsync(integrationKey, settingKey, value, updatedAtUtc, cancellationToken);

    public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken) =>
        Task.FromResult((TValue?)Values.GetValueOrDefault($"{integrationKey}/{settingKey}"));

    public Task<TValue?> GetValueAsync<TValue>(
        string integrationKey, string settingKey, JsonTypeInfo<TValue> typeInfo, CancellationToken cancellationToken) =>
        GetValueAsync<TValue>(integrationKey, settingKey, cancellationToken);
}

internal sealed class SignallingSink(RecordingDeviceEventSink inner, Signal signal) : IDeviceEventSink
{
    public bool Broken { get; set; }

    public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken) =>
        After(inner.DeviceDiscoveredAsync(device, cancellationToken));

    public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken) =>
        After(inner.DeviceRemovedAsync(deviceSourceId, cancellationToken));

    public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task DeviceStateChangedAsync(string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken) =>
        After(inner.DeviceStateChangedAsync(deviceSourceId, state, rawVendorPayload, cancellationToken));

    public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken) =>
        After(inner.DeviceAvailabilityChangedAsync(deviceSourceId, online, cancellationToken));

    public Task DeviceEventOccurredAsync(
        string deviceSourceId, DeviceEventOccurredEvent occurred, string? rawPayload = null, DateTimeOffset? observedAtUtc = null,
        CancellationToken cancellationToken = default) =>
        After(inner.DeviceEventOccurredAsync(deviceSourceId, occurred, rawPayload, observedAtUtc, cancellationToken));

    private async Task After(Task recorded)
    {
        if (Broken)
        {
            throw new InvalidOperationException("The device store is down.");
        }

        await recorded;
        signal.Raise();
    }
}

internal sealed class RecordingLogger(Signal signal) : ILogger
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        Lines.Enqueue($"{formatter(state, exception)} {exception}");
        signal.Raise();
    }
}

internal sealed class SimulatedOwnership(Signal signal) : IPluginConnectionOwnership
{
    private Lease? held;

    public bool Grant { get; set; } = true;

    public int Attempts { get; private set; }

    public int Released { get; private set; }

    public List<string> Forwarded { get; } = [];

    public bool IsMultiReplica => true;

    public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        Attempts++;
        signal.Raise();
        held = Grant ? new Lease(this, resourceId) : null;
        return Task.FromResult<IPluginConnectionLease?>(held);
    }

    public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        Forwarded.Add(deviceSourceId);
        return Task.CompletedTask;
    }

    private sealed class Lease(SimulatedOwnership owner, string resourceId) : IPluginConnectionLease
    {
        public string ResourceId => resourceId;

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => Task.FromResult(owner.Grant);

        public ValueTask DisposeAsync()
        {
            owner.Released++;
            owner.RaiseReleased();
            return ValueTask.CompletedTask;
        }
    }

    private void RaiseReleased() => signal.Raise();
}

internal sealed class TestHost : IPluginHostServices, IHttpEgress, IHostTlsTrust
{
    private readonly FakePluginHostServices inner = new();
    private readonly SimulatedThinQCloud cloud;

    public TestHost(SimulatedThinQCloud cloud, Signal signal, StoredSettings? settings, IPluginConnectionOwnership? ownership, bool grantHttp = true)
    {
        this.cloud = cloud;
        Log = new RecordingLogger(signal);
        Events = new SignallingSink(inner.DeviceEventSink, signal);
        inner.With<IHostTlsTrust>(this);
        if (grantHttp)
        {
            inner.With<IHttpEgress>(this);
        }

        if (settings is not null)
        {
            inner.With<ISettingsStoreAccess>(settings);
        }

        if (ownership is not null)
        {
            inner.With(ownership);
        }
    }

    public RecordingLogger Log { get; }

    public RecordingDeviceEventSink Recorded => inner.DeviceEventSink;

    public ILogger Logger => Log;

    public SignallingSink Events { get; }

    public IDeviceEventSink DeviceEvents => Events;

    public IPluginAuditSink AuditSink => inner.AuditSink;

    public IMemoryCache Cache => inner.Cache;

    public IPluginIssueRegistry IssueRegistry => inner.IssueRegistry;

    public IPluginDataProtector DataProtector { get; init; } = new ReversingProtector();

    public string ReplicaId => inner.ReplicaId;

    public IReadOnlyCollection<string> GrantedPermissions => inner.GrantedPermissions;

    public PluginDeviceTypeScope GrantedDeviceTypes => inner.GrantedDeviceTypes;

    public RemoteCertificateValidationCallback ValidationCallback => (_, certificate, _, _) => SimulatedPushServer.Trusts(certificate);

    public bool IsTrusted(X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors) => SimulatedPushServer.Trusts(certificate);

    public T? TryGet<T>()
        where T : class => inner.TryGet<T>();

    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) => new(cloud, disposeHandler: false);
}

internal sealed class ReversingProtector : IPluginDataProtector
{
    private static readonly byte[] Mark = Encoding.ASCII.GetBytes("sealed");

    public byte[] Protect(byte[] plaintext) => [.. Mark, .. plaintext.Reverse()];

    public byte[] Unprotect(byte[] protectedData) => protectedData.AsSpan().StartsWith(Mark)
        ? [.. protectedData.Skip(Mark.Length).Reverse()]
        : throw new System.Security.Cryptography.CryptographicException("Not sealed by this key.");
}
