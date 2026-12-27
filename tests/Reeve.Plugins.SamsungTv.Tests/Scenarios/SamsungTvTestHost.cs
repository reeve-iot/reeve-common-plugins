using System.Net.WebSockets;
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
    Task<JsonObject> StateWhenAsync(string reached, int count);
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
        store.GetInstanceConfigAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => Saved ?? stored);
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

internal sealed class SteppedClock : TimeProvider
{
    private long steps;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromTicks(Volatile.Read(ref steps));

    public void Advance(TimeSpan step) => Interlocked.Add(ref steps, step.Ticks);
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

    public static async Task<IReadOnlyList<string>> KeysAsync(this ISimulatedTv tv, int expected)
    {
        var state = await tv.StateWhenAsync("keys", expected);
        return [.. state["keys"]!.AsArray().Select(k => $"{k!["cmd"]}:{k["key"]}")];
    }

    public static async Task<int> ConnectionsAsync(this ISimulatedTv tv) =>
        (await tv.StateAsync())["connections"]!.GetValue<int>();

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
            await SamsungTvPluginFactory.Pairings.WhenDecidedAsync(flowId).WaitAsync(deadline.Token);
        }
    }

    public static async Task StartAndPollAsync(this SamsungTvPlugin plugin)
    {
        await plugin.StartAsync(CancellationToken.None);
        await plugin.FirstPoll.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public static SamsungTvPlugin Plugin(
        ISimulatedTv tv, IReadOnlyDictionary<string, string> config, FakePluginHostServices host, TimeSpan? appListWait = null,
        TimeProvider? clock = null, TimeSpan? betweenKeys = null, TimeSpan? keepAlive = null, Func<WebSocket, WebSocket>? wrapSocket = null) =>
        new(Guid.NewGuid(), config, host)
        {
            Ports = Ports(tv),
            WakePort = tv.WakePort,
            PollInterval = TimeSpan.FromHours(1),
            ConnectTimeout = TimeSpan.FromSeconds(3),
            AppListWait = appListWait ?? TimeSpan.FromSeconds(3),
            KeyDelay = betweenKeys ?? TimeSpan.FromMilliseconds(1),
            FramePowerOffPressInterval = betweenKeys ?? TimeSpan.FromMilliseconds(1),
            KeepAlive = keepAlive ?? TimeSpan.FromSeconds(20),
            Clock = clock ?? TimeProvider.System,
            WrapSocket = wrapSocket,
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
