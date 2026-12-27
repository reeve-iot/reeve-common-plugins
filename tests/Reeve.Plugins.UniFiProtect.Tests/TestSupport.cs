using System.Diagnostics;
using System.Net.Security;
using System.Security.Cryptography;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAuthoring.TestKit;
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
        => new()
        {
            [ProtectConfiguration.ControllerUrlKey] = simulator.BaseUrl,
            [ProtectConfiguration.ApiKeyKey] = apiKey ?? simulator.ApiKey,
            [ProtectConfiguration.PinnedCertKey] = pin ?? simulator.CertificateSha256,
        };
}

internal sealed class PinningEgress : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
    {
        var handler = new SocketsHttpHandler();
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

internal sealed class SwitchableOwnership : IPluginConnectionOwnership
{
    private volatile bool _grants;
    private volatile Lease? _held;

    public SwitchableOwnership(bool grants) => _grants = grants;

    public bool IsMultiReplica => true;

    public int ResyncsSentToHolder { get; private set; }

    public bool Held => _held is { Released: false };

    public void Grant() => _grants = true;

    public void Revoke()
    {
        _grants = false;
        _held?.Revoke();
    }

    public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        if (!_grants)
        {
            return Task.FromResult<IPluginConnectionLease?>(null);
        }

        _held = new Lease(resourceId);
        return Task.FromResult<IPluginConnectionLease?>(_held);
    }

    public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken)
    {
        ResyncsSentToHolder++;
        return Task.CompletedTask;
    }

    private sealed class Lease(string resourceId) : IPluginConnectionLease
    {
        private readonly CancellationTokenSource _lost = new();

        public string ResourceId => resourceId;

        public bool Released { get; private set; }

        public CancellationToken Lost => _lost.Token;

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
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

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
