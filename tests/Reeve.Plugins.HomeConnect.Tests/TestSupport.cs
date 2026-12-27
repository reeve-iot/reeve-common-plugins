using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.HomeConnect.Tests;

internal static class Awaiting
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    public static async Task<T> Eventually<T>(Func<T?> probe, string what)
        where T : class
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < Limit)
        {
            if (probe() is { } found)
            {
                return found;
            }

            await Task.Delay(5);
        }

        throw new TimeoutException($"Timed out waiting for {what}.");
    }

    public static async Task Eventually(Func<bool> condition, string what)
        => await Eventually(() => condition() ? what : null, what);
}

internal sealed class LoopbackEgress(Uri simulator) : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
        => new(new Redirecting(simulator)) { Timeout = options?.Timeout ?? TimeSpan.FromSeconds(100) };

    private sealed class Redirecting(Uri simulator) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var asked = request.RequestUri!;
            if (asked.Scheme != Uri.UriSchemeHttps || !new HomeConnectPluginFactory().RequestedHosts.Contains(asked.Host))
            {
                throw new InvalidOperationException($"{asked.Host} is not a host the plugin requested.");
            }

            request.Headers.Add("X-Original-Host", asked.Host);
            request.RequestUri = new Uri(simulator, asked.PathAndQuery);
            return base.SendAsync(request, cancellationToken);
        }
    }
}

internal sealed class InMemorySettings : ISettingsStoreAccess, IIntegrationSettingsStore
{
    public Dictionary<Guid, Dictionary<string, string>> Configs { get; } = [];

    public ConcurrentDictionary<(string Integration, string Setting), JsonElement> Values { get; } = new();

    public List<string> SensitiveNames { get; } = [];

    public bool RefuseWrites { get; set; }

    public int Saves { get; private set; }

    public Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct) => action(this, ct);

    public Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct)
        => action(this, ct);

    public Task<IReadOnlyDictionary<string, string>> GetInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        lock (Configs)
        {
            return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(Configs[instanceId]));
        }
    }

    public Task SaveInstanceConfigAsync(
        Guid instanceId, IReadOnlyDictionary<string, string> config, IEnumerable<string>? sensitiveFieldNames,
        DateTimeOffset updatedAtUtc, CancellationToken cancellationToken = default)
    {
        lock (Configs)
        {
            if (RefuseWrites)
            {
                throw new IOException("the database is away");
            }

            Configs[instanceId] = new Dictionary<string, string>(config);
            SensitiveNames.AddRange(sensitiveFieldNames ?? []);
            Saves++;
        }

        return Task.CompletedTask;
    }

    public Task DeleteInstanceConfigAsync(Guid instanceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public bool RefuseValues { get; set; }

    public Task SaveValueAsync<TValue>(
        string integrationKey, string settingKey, TValue value, DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
    {
        if (RefuseValues)
        {
            throw new IOException("the database is away");
        }

        Values[(integrationKey, settingKey)] = JsonSerializer.SerializeToElement(value);
        return Task.CompletedTask;
    }

    public Task<TValue?> GetValueAsync<TValue>(string integrationKey, string settingKey, CancellationToken cancellationToken)
        => Task.FromResult(Values.TryGetValue((integrationKey, settingKey), out var value) ? value.Deserialize<TValue>() : default);
}

internal sealed class RecordingLogger : ILogger
{
    private readonly ConcurrentQueue<string> _lines = new();

    public IReadOnlyCollection<string> Lines => _lines.ToArray();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => _lines.Enqueue($"{formatter(state, exception)} {exception}");
}

internal sealed class SwitchableOwnership(bool grants) : IPluginConnectionOwnership
{
    private volatile bool _grants = grants;
    private volatile Lease? _held;

    public bool IsMultiReplica => true;

    public ConcurrentQueue<string> Forwarded { get; } = new();

    public void Grant() => _grants = true;

    public void Revoke()
    {
        _grants = false;
        _held?.Revoke();
    }

    public void Lose()
    {
        _grants = false;
        _held!.Expire();
    }

    public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
        => Task.FromResult<IPluginConnectionLease?>(_grants ? _held = new Lease(resourceId) : null);

    public Task SendDeviceCommandToHolderAsync(
        string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        Forwarded.Enqueue(deviceSourceId);
        return Task.CompletedTask;
    }

    private sealed class Lease(string resourceId) : IPluginConnectionLease
    {
        private readonly CancellationTokenSource _lost = new();

        public string ResourceId => resourceId;

        public CancellationToken Lost => _lost.Token;

        private volatile bool _expired;

        public void Revoke() => _lost.Cancel();

        public void Expire() => _expired = true;

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(!_expired && !_lost.IsCancellationRequested);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class Rig : IAsyncDisposable
{
    private static readonly TimeSpan Creep = TimeSpan.FromMilliseconds(500);

    private readonly bool _ownsSimulator;

    private Rig(HomeConnectSimulator simulator) => (Simulator, _ownsSimulator) = (simulator, true);

    private Rig(Rig first)
        => (Simulator, Clock, Settings, InstanceId) = (first.Simulator, first.Clock, first.Settings, first.InstanceId);

    public HomeConnectSimulator Simulator { get; }

    public ManualClock Clock { get; } = new();

    public RecordingLogger Logger { get; } = new();

    public InMemorySettings Settings { get; } = new();

    public Guid InstanceId { get; } = Guid.NewGuid();

    public FakePluginHostServices Host { get; private set; } = null!;

    public HomeConnectPlugin Plugin { get; private set; } = null!;

    public RecordingDeviceEventSink Events => Host.DeviceEventSink;

    public Dictionary<string, string> SavedConfig => Settings.Configs[InstanceId];

    public static async Task<Rig> StartAsync(
        string[] types, Action<Rig>? prepare = null, IPluginConnectionOwnership? ownership = null, bool connect = true)
    {
        var rig = new Rig(await HomeConnectSimulator.StartAsync(types));
        rig.Settings.Configs[rig.InstanceId] = new Dictionary<string, string>
        {
            [HomeConnectSettings.RegionKey] = "world",
            [HomeConnectSettings.ClientIdKey] = HomeConnectSimulator.ClientId,
            [HomeConnectSettings.ClientSecretKey] = HomeConnectSimulator.ClientSecret,
            [HomeConnectSettings.RefreshTokenKey] = HomeConnectSimulator.FirstRefreshToken,
            [HomeConnectSettings.AccessTokenKey] = rig.Simulator.GrantAccessToken(),
            [HomeConnectSettings.AccessTokenExpiresKey] = (rig.Clock.GetUtcNow() + TimeSpan.FromHours(20)).ToString("O", CultureInfo.InvariantCulture),
        };
        prepare?.Invoke(rig);
        rig.Offer(ownership);
        await rig.StartPluginAsync();
        if (connect)
        {
            await rig.ConnectedAsync();
        }

        return rig;
    }

    public async Task<Rig> AddReplicaAsync(IPluginConnectionOwnership ownership)
    {
        var replica = new Rig(this);
        replica.Offer(ownership);
        await replica.StartPluginAsync();
        return replica;
    }

    private void Offer(IPluginConnectionOwnership? ownership)
    {
        Host = new FakePluginHostServices(Logger)
            .With<IHttpEgress>(new LoopbackEgress(Simulator.Address)).With<ISettingsStoreAccess>(Settings);
        if (ownership is not null)
        {
            Host.With(ownership);
        }
    }

    public Task ConnectedAsync() => Until(
        () => Plugin.GetHealth().Message is { } message && message.StartsWith("Connected", StringComparison.Ordinal)
            && !message.Contains("being read", StringComparison.Ordinal), "the connection and the first read");

    public Task StreamOpenAsync(int count)
        => Until(() => Simulator.StreamsOpened == count && Simulator.StreamsOpen == 1, "the stream");

    public async Task RestartAsync()
    {
        await Plugin.DisposeAsync();
        await StartPluginAsync();
    }

    private Task StartPluginAsync()
    {
        Plugin = new HomeConnectPlugin(InstanceId, SavedConfig, Host, Clock);
        return Plugin.StartAsync(CancellationToken.None);
    }

    public Task Until(Func<bool> condition, string what) => Awaiting.Eventually(
        () =>
        {
            if (condition())
            {
                return true;
            }

            Clock.Advance(Creep);
            return condition();
        },
        what);

    public string Id(string type) => Simulator.IdOf(type);

    public T? Latest<T>(string sourceId)
        where T : CanonicalDevice
        => Events.CanonicalStateChanges.LastOrDefault(change => change.DeviceSourceId == sourceId)?.State as T;

    public T Declared<T>(string sourceId)
        where T : TypedDiscoveredDevice
        => Events.Discovered.OfType<T>().Last(device => device.SourceId == sourceId);

    public bool? ReportedOnline(string sourceId)
        => Events.AvailabilityChanges.LastOrDefault(change => change.DeviceSourceId == sourceId)?.Online;

    public async Task<ApplianceDevice> ApplianceAfterAsync(string type, string kind, params (string Key, object? Value)[] items)
    {
        var (id, marker) = (Id(type), $"marker{Guid.NewGuid():N}");
        await Simulator.SendAsync(type, kind, items);
        await Simulator.SendAsync(type, "EVENT", ("Test.Event.Marker", marker));
        return await Awaiting.Eventually(
            () => Latest<ApplianceDevice>(id) is { } state && state.Property("Test.Event.Marker") == marker ? state : null,
            $"{kind} to be applied");
    }

    public async Task GoesOfflineAsync(string type)
    {
        await Simulator.SendAsync(type, "DISCONNECTED");
        await Awaiting.Eventually(() => ReportedOnline(Id(type)) == false, $"the {type} to go offline");
    }

    public Task SendAsync(string sourceId, DeviceType type, params DeviceCommandValue[] values)
        => Plugin.SendDeviceCommandAsync(sourceId, new DeviceCommand(type, values), CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        await Plugin.DisposeAsync();
        Host.Dispose();
        if (_ownsSimulator)
        {
            await Simulator.DisposeAsync();
        }
    }
}

internal static class DeviceExtensions
{
    public static string? Property(this CanonicalDevice device, string key)
        => device.UnmappedProperties?.FirstOrDefault(property => property.Key == key)?.CurrentValue;
}

internal static class PluginDll
{
    public static string Path
    {
        get
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar));
            var repository = output.Parent!.Parent!.Parent!.Parent!.Parent!;
            return System.IO.Path.Combine(repository.FullName, "src", "Reeve.Plugins.HomeConnect", "bin",
                output.Parent!.Name, output.Name, "Reeve.Plugins.HomeConnect.dll");
        }
    }
}
