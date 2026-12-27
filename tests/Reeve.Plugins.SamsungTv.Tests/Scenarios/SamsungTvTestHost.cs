using System.Text.Json.Nodes;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.SamsungTv.Scenarios;

public interface ISimulatedTv
{
    string Host { get; }
    int PlainPort { get; }
    int TlsPort { get; }
    int RendererPort { get; }
    int WakePort { get; }
    Task StartTestAsync();
    Task<JsonObject> SetAsync(JsonObject settings);
    Task<JsonObject> StateAsync();
}

internal sealed class DirectHttpEgress : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) =>
        new() { Timeout = options?.Timeout ?? TimeSpan.FromSeconds(100) };
}

internal sealed class RecordingSettingsStore : ISettingsStoreAccess
{
    private readonly IIntegrationSettingsStore store = Substitute.For<IIntegrationSettingsStore>();

    public RecordingSettingsStore(IReadOnlyDictionary<string, string> stored)
    {
        store.GetInstanceConfigAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(stored);
        store.SaveInstanceConfigAsync(
                Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<IEnumerable<string>?>(),
                Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Saved = call.Arg<IReadOnlyDictionary<string, string>>();
                Sensitive = call.Arg<IEnumerable<string>?>()?.ToList();
                return Task.CompletedTask;
            });
    }

    public IReadOnlyDictionary<string, string>? Saved { get; private set; }

    public IReadOnlyList<string>? Sensitive { get; private set; }

    public Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct) =>
        action(store, ct);

    public Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct) =>
        action(store, ct);
}

internal static class SamsungTvTestHost
{
    public static FakePluginHostServices Host(IPluginConnectionOwnership? ownership = null, ISettingsStoreAccess? settings = null)
    {
        var host = new FakePluginHostServices().With<IHttpEgress>(new DirectHttpEgress());
        if (ownership is not null) host = host.With(ownership);
        if (settings is not null) host = host.With(settings);
        return host;
    }

    public static SamsungTvPorts Ports(ISimulatedTv tv) => new(tv.PlainPort, tv.TlsPort, tv.RendererPort);

    public static SamsungTvPluginFactory Factory(ISimulatedTv tv) => new() { Ports = Ports(tv) };

    public static async Task<JsonObject> StateWhenAsync(this ISimulatedTv tv, Func<JsonObject, bool> reached)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var state = await tv.StateAsync();
        while (!reached(state) && !deadline.IsCancellationRequested)
        {
            await Task.Delay(10, CancellationToken.None);
            state = await tv.StateAsync();
        }
        return state;
    }

    public static async Task<IReadOnlyList<string>> KeysAsync(this ISimulatedTv tv, int expected)
    {
        var state = await tv.StateWhenAsync(s => s["keys"]!.AsArray().Count >= expected);
        return [.. state["keys"]!.AsArray().Select(k => $"{k!["cmd"]}:{k["key"]}")];
    }

    public static async Task<MediaPlayerDevice> ResyncUntilAsync(
        SamsungTvPlugin plugin, FakePluginHostServices host, Func<MediaPlayerDevice, bool> reached)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await plugin.TriggerResyncAsync(CancellationToken.None);
        while (!reached(LastState(host)) && !deadline.IsCancellationRequested)
        {
            await Task.Delay(10, CancellationToken.None);
            await plugin.TriggerResyncAsync(CancellationToken.None);
        }
        return LastState(host);
    }

    public static async Task<Dictionary<string, string>> PairAsync(ISimulatedTv tv, string? wakeAddress = null)
    {
        using var host = Host();
        var answers = new Dictionary<string, object?> { ["host"] = tv.Host, ["wakeAddress"] = wakeAddress };
        var result = await RunFlowAsync(Factory(tv), host, answers);
        var finish = (ConfigFlowResult.Finish)result;
        var config = finish.FinalConfig.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "");
        config["upnpLocation"] = $"http://{tv.Host}:{tv.RendererPort}/dmr";
        return config;
    }

    public static async Task<ConfigFlowResult> RunFlowAsync(
        SamsungTvPluginFactory factory, FakePluginHostServices host, Dictionary<string, object?> answers)
    {
        var flowId = Guid.NewGuid().ToString("N");
        ConfigFlowContext Context(bool withDevice) => new()
        {
            FlowId = flowId,
            UserId = Guid.NewGuid(),
            PluginTypeId = factory.PluginTypeId,
            HostServices = host,
            PriorStepAnswers = withDevice
                ? new Dictionary<string, IReadOnlyDictionary<string, object?>> { [SamsungTvPluginFactory.DeviceStepId] = answers }
                : new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        };

        var result = await factory.SubmitAsync(SamsungTvPluginFactory.DeviceStepId, answers, Context(false), CancellationToken.None);
        if (result is not ConfigFlowResult.NextStep { Step.Id: SamsungTvPluginFactory.ScreenStepId }) return result;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            result = await factory.SubmitAsync(
                SamsungTvPluginFactory.ScreenStepId, new Dictionary<string, object?>(), Context(true), deadline.Token);
            if (result is not ConfigFlowResult.Poll) return result;
            await Task.Delay(20, deadline.Token);
        }
    }

    public static SamsungTvPlugin Plugin(
        ISimulatedTv tv, IReadOnlyDictionary<string, string> config, FakePluginHostServices host, TimeSpan? appListWait = null) =>
        new(Guid.NewGuid(), config, host)
        {
            Ports = Ports(tv),
            WakePort = tv.WakePort,
            PollInterval = TimeSpan.FromHours(1),
            ConnectTimeout = TimeSpan.FromSeconds(3),
            AppListWait = appListWait ?? TimeSpan.FromSeconds(3),
            KeyDelay = TimeSpan.FromMilliseconds(1),
            FramePowerOffPressInterval = TimeSpan.FromMilliseconds(1),
        };

    public static DeviceCommand Command(params DeviceCommandValue[] values) =>
        values.Length == 1 ? DeviceCommand.Single(DeviceType.MediaPlayer, values[0]) : new DeviceCommand(DeviceType.MediaPlayer, values);

    public static MediaPlayerDevice LastState(FakePluginHostServices host) =>
        (MediaPlayerDevice)host.DeviceEventSink.CanonicalStateChanges.Last().State;

    public static JsonObject Settings(params (string Key, JsonNode? Value)[] values)
    {
        var settings = new JsonObject();
        foreach (var (key, value) in values) settings[key] = value;
        return settings;
    }
}
