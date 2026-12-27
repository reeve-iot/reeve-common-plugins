using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.UniFiProtect.Protocol;
using Reeve.Plugins.UniFiProtect.Simulator;

namespace Reeve.Plugins.UniFiProtect.Tests;

internal static class World
{
    public const string Driveway = "66d025b301ebc903e80003ea";
    public const string Doorbell = "66d025b301ebc903e80003eb";
    public const string Shed = "66d025b301ebc903e80003ec";
    public const string Floodlight = "66d025b301ebc903e80003f0";
    public const string BackDoor = "66d025b301ebc903e80003f4";
    public const string LaundryLeak = "66d025b301ebc903e80003f5";
    public const string Chime = "66d025b301ebc903e80003f8";

    public static Dictionary<string, string> Configuration(ProtectSimulator simulator, string? apiKey = null, string? pin = null)
        => Configuration(simulator.BaseUrl, apiKey ?? simulator.ApiKey, pin ?? simulator.CertificateSha256);

    public static Dictionary<string, string> Configuration(string url, string apiKey = "key", string? pin = null)
        => new()
        {
            [ProtectConfiguration.ControllerUrlKey] = url,
            [ProtectConfiguration.ApiKeyKey] = apiKey,
            [ProtectConfiguration.PinnedCertKey] = pin ?? new string('A', 64),
        };
}

internal sealed class PinningEgress : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        if (options?.TrustedCertificates is { Count: > 0 } trusted)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = (sender, certificate, _, errors) =>
                sender is SslStream stream && certificate is not null
                && trusted.TryGetValue(stream.TargetHostName, out var pins)
                    ? pins.Sha256Thumbprints.Contains(
                        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())), StringComparer.OrdinalIgnoreCase)
                    : errors == SslPolicyErrors.None;
        }

        return new HttpClient(handler) { Timeout = options?.Timeout ?? TimeSpan.FromSeconds(100) };
    }
}

internal sealed class RoutedPinningEgress(Uri console, bool inProcess) : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
    {
        var pins = options?.TrustedCertificates ?? new Dictionary<string, PluginTrustedCertificate>();
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var tcp = new TcpClient();
                await tcp.ConnectAsync(console.Host, console.Port, cancellationToken);
                if (!inProcess)
                {
                    return tcp.GetStream();
                }

                var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
                    (_, certificate, _, _) => Accepts(pins, context.DnsEndPoint.Host, certificate));
                await tls.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions { TargetHost = context.DnsEndPoint.Host }, cancellationToken);
                return tls;
            },
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (sender, certificate, _, _) =>
            Accepts(pins, ((SslStream)sender).TargetHostName, certificate);
        return new HttpClient(handler);
    }

    private static bool Accepts(
        IReadOnlyDictionary<string, PluginTrustedCertificate> pins, string host, X509Certificate? certificate)
        => certificate is not null && pins.TryGetValue(host, out var pin) && pin.Sha256Thumbprints.Contains(
            Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())), StringComparer.OrdinalIgnoreCase);
}

internal sealed class FailingEgress(HttpRequestError error) : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) => new(new FailingHandler(error));

    private sealed class FailingHandler(HttpRequestError error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new HttpRequestException(error, "raw network text"));
    }
}

internal sealed class InterceptedHost(FakePluginHostServices inner, Action onUnavailable, Action? onDiscovered = null)
    : IPluginHostServices, IDeviceEventSink
{
    public IPluginAuditSink AuditSink => inner.AuditSink;
    public IDeviceEventSink DeviceEvents => this;
    public IMemoryCache Cache => inner.Cache;
    public ILogger Logger => inner.Logger;
    public IPluginIssueRegistry IssueRegistry => inner.IssueRegistry;
    public IPluginDataProtector DataProtector => inner.DataProtector;
    public string ReplicaId => inner.ReplicaId;
    public IReadOnlyCollection<string> GrantedPermissions => inner.GrantedPermissions;
    public PluginDeviceTypeScope GrantedDeviceTypes => inner.GrantedDeviceTypes;
    public T? TryGet<T>()
        where T : class => inner.TryGet<T>();

    public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken)
    {
        onDiscovered?.Invoke();
        return inner.DeviceEvents.DeviceDiscoveredAsync(device, cancellationToken);
    }

    public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken)
        => inner.DeviceEvents.DeviceRemovedAsync(deviceSourceId, cancellationToken);

    public Task DeviceStateChangedAsync(string deviceSourceId, string statePayload, CancellationToken cancellationToken)
        => inner.DeviceEvents.DeviceStateChangedAsync(deviceSourceId, statePayload, cancellationToken);

    public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken)
    {
        if (!online && deviceSourceId == $"light-{World.Floodlight}")
        {
            onUnavailable();
        }

        return inner.DeviceEvents.DeviceAvailabilityChangedAsync(deviceSourceId, online, cancellationToken);
    }
}

internal sealed class SilentEgress : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) => new(new TimingOutHandler());

    private sealed class TimingOutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timed out", new TimeoutException()));
    }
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

internal sealed class DirectPlugin : IAsyncDisposable
{
    private DirectPlugin(
        ProtectSimulator simulator, FakePluginHostServices host, Action? onUnavailable, TimeSpan? keepAlive, string? pin,
        Action? onDiscovered)
    {
        (Simulator, Host) = (simulator, host);
        var configuration = World.Configuration(simulator, pin: pin);
        if (pin is "")
        {
            configuration.Remove(ProtectConfiguration.PinnedCertKey);
        }

        Plugin = new UniFiProtectPlugin(Guid.NewGuid(), configuration,
            onUnavailable is null && onDiscovered is null
                ? host
                : new InterceptedHost(host, onUnavailable ?? (() => { }), onDiscovered), Clock)
        {
            StreamKeepAlive = keepAlive ?? ProtectSocket.KeepAlive,
        };
    }

    public ProtectSimulator Simulator { get; }

    public FakePluginHostServices Host { get; }

    public ManualClock Clock { get; } = new();

    public UniFiProtectPlugin Plugin { get; }

    public static async Task<DirectPlugin> StartAsync(
        IPluginConnectionOwnership? ownership = null, Action<ProtectSimulator>? prepare = null, ILogger? logger = null,
        Action? onUnavailable = null, TimeSpan? keepAlive = null, string? pin = null,
        Action? onDiscovered = null)
    {
        var simulator = await ProtectSimulator.StartAsync();
        prepare?.Invoke(simulator);
        var host = new FakePluginHostServices(logger).With<IHttpEgress>(new PinningEgress());
        if (ownership is not null)
        {
            host.With(ownership);
        }

        var direct = new DirectPlugin(simulator, host, onUnavailable, keepAlive, pin, onDiscovered);
        await direct.Plugin.StartAsync(CancellationToken.None);
        return direct;
    }

    public static async Task<DirectPlugin> StartConnectedAsync()
    {
        var direct = await StartAsync();
        await direct.ConnectedAsync();
        return direct;
    }

    public Task ConnectedAsync() => Awaiting.Eventually(
        () => Plugin.GetHealth().Message?.StartsWith("Connected", StringComparison.Ordinal) is true, "the connection");

    public Task StandingByAsync() => Awaiting.Eventually(
        () => Plugin.GetHealth().Message?.Contains("Another replica") is true, "the replica to stand by");

    public Task FailedAsync() => Awaiting.Eventually(
        () => Plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the failure to be reported");

    public async ValueTask DisposeAsync()
    {
        await Plugin.DisposeAsync();
        Host.Dispose();
        await Simulator.DisposeAsync();
    }
}

internal sealed class SwitchableOwnership : IPluginConnectionOwnership
{
    private volatile bool _grants;
    private volatile Lease? _held;

    public SwitchableOwnership(bool grants) => _grants = grants;

    public bool IsMultiReplica => true;

    public int ResyncsSentToHolder { get; private set; }

    public int Acquisitions { get; private set; }

    public bool Fails { get; set; }

    public bool Signals { get; init; } = true;

    public bool Held => _held is { Released: false };

    public void Grant() => _grants = true;

    public void Revoke()
    {
        _grants = false;
        _held?.Revoke();
    }

    public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        if (Fails)
        {
            return Task.FromException<IPluginConnectionLease?>(new IOException("the cluster store did not answer"));
        }

        if (!_grants)
        {
            return Task.FromResult<IPluginConnectionLease?>(null);
        }

        Acquisitions++;
        _held = new Lease(resourceId, Signals);
        return Task.FromResult<IPluginConnectionLease?>(_held);
    }

    public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken)
    {
        ResyncsSentToHolder++;
        return Task.CompletedTask;
    }

    private sealed class Lease(string resourceId, bool signals) : IPluginConnectionLease
    {
        private readonly CancellationTokenSource _lost = new();

        public string ResourceId => resourceId;

        public bool Released { get; private set; }

        public CancellationToken Lost => signals ? _lost.Token : CancellationToken.None;

        public void Revoke() => _lost.Cancel();

        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(!_lost.IsCancellationRequested);

        public ValueTask DisposeAsync()
        {
            Released = true;
            return ValueTask.CompletedTask;
        }
    }
}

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

            await Task.Delay(10);
        }

        throw new TimeoutException($"Timed out waiting for {what}.");
    }

    public static async Task Eventually(Func<bool> condition, string what)
        => await Eventually(() => condition() ? what : null, what);

    public static Task EventuallyUnavailable(this FakePluginHostServices host, string sourceId)
        => Eventually(
            () => host.DeviceEventSink.AvailabilityChanges.Any(change => change.DeviceSourceId == sourceId && !change.Online),
            $"{sourceId} to be reported unavailable");

    public static T? Latest<T>(this FakePluginHostServices host, string sourceId)
        where T : CanonicalDevice
        => host.DeviceEventSink.CanonicalStateChanges.LastOrDefault(change => change.DeviceSourceId == sourceId)?.State as T;

    public static Task<T> EventuallyState<T>(this FakePluginHostServices host, string sourceId, Func<T, bool> matches, string what)
        where T : CanonicalDevice
        => Eventually(() => host.Latest<T>(sourceId) is { } state && matches(state) ? state : null, what);
}

internal static class PluginDll
{
    public static string Path
    {
        get
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar));
            var repository = output.Parent!.Parent!.Parent!.Parent!.Parent!;
            return System.IO.Path.Combine(repository.FullName, "src", "Reeve.Plugins.UniFiProtect", "bin",
                output.Parent!.Name, output.Name, "Reeve.Plugins.UniFiProtect.dll");
        }
    }
}

public sealed class RunningPlugin : IAsyncDisposable
{
    private readonly PluginHarness _harness = new();

    private RunningPlugin(ProtectSimulator simulator, FakePluginHostServices host) => (Simulator, Host) = (simulator, host);

    public ProtectSimulator Simulator { get; }

    public FakePluginHostServices Host { get; }

    public IReevePlugin Plugin { get; private set; } = null!;

    public IInputPlugin Input => (IInputPlugin)Plugin;

    public static async Task<RunningPlugin> StartAsync(
        Action<Dictionary<string, string>>? configure = null, bool grantEgress = true, bool awaitDevices = true)
    {
        var simulator = await ProtectSimulator.StartAsync();
        var host = new FakePluginHostServices();
        if (grantEgress)
        {
            host.With<IHttpEgress>(new PinningEgress());
        }

        var running = new RunningPlugin(simulator, host);
        var configuration = World.Configuration(simulator);
        configure?.Invoke(configuration);
        running.Plugin = await running._harness.StartAsync(PluginDll.Path, configuration, host);
        if (awaitDevices)
        {
            await Awaiting.Eventually(
                () => running.Plugin.GetHealth().Message?.StartsWith("Connected", StringComparison.Ordinal) is true,
                "the plugin to connect to the simulated console");
        }

        return running;
    }

    public async ValueTask DisposeAsync()
    {
        await _harness.DisposeAsync();
        Host.Dispose();
        await Simulator.DisposeAsync();
    }
}
