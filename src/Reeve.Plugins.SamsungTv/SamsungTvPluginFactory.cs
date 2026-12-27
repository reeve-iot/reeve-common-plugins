using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.SamsungTv;

public sealed class SamsungTvPluginFactory : IPluginFactory, IConfigFlowFactory
{
    public const string TypeId = "samsungtv";

    internal const string DeviceStepId = "device";
    internal const string ScreenStepId = "screen";
    internal const int ScreenPollMilliseconds = 1000;

    internal static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(5);

    internal static SamsungTvPairings Pairings { get; } = new();

    internal SamsungTvPorts Ports { get; init; } = SamsungTvPorts.Default;

    public string PluginTypeId => TypeId;
    public string DisplayName => "Samsung Smart TV";
    public string Description =>
        "Controls one Samsung Smart TV (Tizen, 2016 or later) over the local network: power, volume, mute, apps, " +
        "playback keys and the keys of the remote control.";
    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions { get; } = [PluginPermissions.HttpOutbound, PluginPermissions.Settings];
    public IReadOnlyList<string> RequestedHosts { get; } = ["*"];

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers { get; } =
    [
        new PluginDiscoveryMatcher(
            Type: "ssdp",
            Criteria: new Dictionary<string, string> { ["serviceType"] = "urn:samsung.com:device:RemoteControlReceiver:1" },
            Prefill: new Dictionary<string, string> { [SamsungTvSettings.HostKey] = "$candidate.metadata.address" }),
    ];

    private static readonly PluginConfigField HostField = new(
        SamsungTvSettings.HostKey, "Address", PluginConfigFieldType.Text, true, false, null,
        "The IP address or name of the TV. Give it a fixed one in the router. Example: 192.0.2.20");

    private static readonly PluginConfigField WakeAddressField = new(
        SamsungTvSettings.WakeAddressKey, "Address for switching on", PluginConfigFieldType.Text, false, false, null,
        "Where the Wake-on-LAN packet goes. Leave it empty unless the TV is in another network.");

    private static readonly PluginConfigField UpnpLocationField = new(
        SamsungTvSettings.UpnpLocationKey, "UPnP description", PluginConfigFieldType.Text, false, false, null,
        "Where the TV describes its volume service. Leave it empty for http://<address>:9197/dmr; 'none' turns volume and mute off.");

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema { get; } =
    [
        HostField,
        WakeAddressField,
        UpnpLocationField,
        new(SamsungTvSettings.PortKey, "Port", PluginConfigFieldType.Integer, true, false, null,
            "The port of the remote control, which pairing finds: 8002 or 8001."),
        new(SamsungTvSettings.CertificateKey, "Certificate", PluginConfigFieldType.Text, false, false, null,
            "The SHA-256 fingerprint of the certificate the TV showed when it was paired."),
        new(SamsungTvSettings.TokenKey, "Token", PluginConfigFieldType.Password, false, true, null,
            "The TV gives it when Reeve is accepted on its screen."),
        new(SamsungTvSettings.DeviceIdKey, "Identifier", PluginConfigFieldType.Text, true, false, null,
            "The TV tells it when it is paired."),
        new(SamsungTvSettings.NameKey, "Name", PluginConfigFieldType.Text, false, false, null,
            "The name of the TV, which it tells when it is paired."),
        new(SamsungTvSettings.ModelKey, "Model", PluginConfigFieldType.Text, false, false, null,
            "The model, which the TV tells when it is paired."),
        new(SamsungTvSettings.MacKey, "Hardware address", PluginConfigFieldType.Text, false, false, null,
            "For switching on. The TV tells it when it is paired."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new SamsungTvPlugin(instanceId, config, host) { Ports = Ports };

    public ConfigFlowStep? StartStep => DeviceStep("Turn the TV on. It will ask on its screen whether Reeve may control it.");

    private static ConfigFlowStep DeviceStep(string description) =>
        ConfigFlowStep.Form(DeviceStepId, "Samsung Smart TV", [HostField, WakeAddressField, UpnpLocationField], description);

    private static ConfigFlowStep ScreenStep() =>
        ConfigFlowStep.Polling(ScreenStepId, "Accept on the TV", ScreenPollMilliseconds,
            "The TV asks on its screen whether Reeve may control it. Accept with its remote control.", allowBack: true);

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(answers);
        ArgumentNullException.ThrowIfNull(context);
        return stepId switch
        {
            DeviceStepId => await SubmitDeviceAsync(answers, context, ct).ConfigureAwait(false),
            ScreenStepId => await SubmitScreenAsync(context, ct).ConfigureAwait(false),
            _ => new ConfigFlowResult.Error($"Unknown Samsung TV config-flow step '{stepId}'."),
        };
    }

    public ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
    {
        Pairings.Stop(flowId);
        return ValueTask.CompletedTask;
    }

    private async Task<ConfigFlowResult> SubmitDeviceAsync(
        IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
    {
        Pairings.Stop(context.FlowId);
        var entered = Entered(answers);
        if (!entered.TryGetValue(SamsungTvSettings.HostKey, out var host) || !SamsungTvSettings.IsHost(host))
            return new ConfigFlowResult.Retry("Enter the IP address or name of the TV.");

        var probe = new Dictionary<string, string>(entered, StringComparer.Ordinal)
        {
            [SamsungTvSettings.PortKey] = SamsungTvSettings.PlainPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [SamsungTvSettings.DeviceIdKey] = "pending",
        };
        if (!SamsungTvSettings.TryParse(probe, out _, out var error))
            return new ConfigFlowResult.Retry(error!);

        var (info, failure) = await ReadDeviceInfoAsync(context, host, ct).ConfigureAwait(false);
        if (info is null) return new ConfigFlowResult.Retry(failure!);
        if (info.NeedsEncryptedPairing)
            return new ConfigFlowResult.Error(
                $"The TV {info.ModelName} is from 2014 or 2015 and pairs with a PIN over an encrypted protocol, which this plugin does not speak.");

        Pairings.Start(context.FlowId, host, Ports);
        return new ConfigFlowResult.NextStep(ScreenStep());
    }

    private async Task<ConfigFlowResult> SubmitScreenAsync(ConfigFlowContext context, CancellationToken ct)
    {
        if (!context.PriorStepAnswers.TryGetValue(DeviceStepId, out var device))
            return new ConfigFlowResult.Error("The address of the TV was lost. Start again.");
        var entered = Entered(device);
        var host = entered[SamsungTvSettings.HostKey];

        var outcome = Pairings.Result(context.FlowId);
        if (outcome is null) return new ConfigFlowResult.Poll(ScreenStepId, ScreenPollMilliseconds);
        switch (outcome.Status)
        {
            case PairingStatus.Refused:
                return new ConfigFlowResult.NextStep(DeviceStep(
                    "The TV refused Reeve. Allow it on the TV under Settings, General, External Device Manager, Device Connection Manager, and try again."));
            case PairingStatus.NotAccepted:
                return new ConfigFlowResult.NextStep(DeviceStep(
                    "Nobody accepted Reeve on the screen of the TV in time. Take its remote control and try again."));
            case PairingStatus.Unreachable:
                return new ConfigFlowResult.NextStep(DeviceStep(
                    $"The TV at {host} does not open its remote control on port {SamsungTvSettings.TlsPort} or {SamsungTvSettings.PlainPort}. Turn it on and try again."));
        }

        var (info, failure) = await ReadDeviceInfoAsync(context, host, ct).ConfigureAwait(false);
        if (info is null) return new ConfigFlowResult.NextStep(DeviceStep(failure!));
        var deviceId = info.Id ?? info.WifiMac;
        if (deviceId is null)
            return new ConfigFlowResult.Error("The TV tells neither an identifier nor a hardware address, so Reeve cannot tell it from another TV.");

        var config = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [SamsungTvSettings.HostKey] = host,
            [SamsungTvSettings.WakeAddressKey] = entered.GetValueOrDefault(SamsungTvSettings.WakeAddressKey) ?? "",
            [SamsungTvSettings.UpnpLocationKey] = entered.GetValueOrDefault(SamsungTvSettings.UpnpLocationKey) ?? "",
            [SamsungTvSettings.PortKey] = (outcome.Tls ? SamsungTvSettings.TlsPort : SamsungTvSettings.PlainPort).ToString(System.Globalization.CultureInfo.InvariantCulture),
            [SamsungTvSettings.CertificateKey] = outcome.Certificate ?? "",
            [SamsungTvSettings.TokenKey] = outcome.Token ?? "",
            [SamsungTvSettings.DeviceIdKey] = deviceId,
            [SamsungTvSettings.NameKey] = info.Name ?? "",
            [SamsungTvSettings.ModelKey] = info.ModelName ?? "",
            [SamsungTvSettings.MacKey] = SamsungTvSettings.TryParseMac(info.WifiMac, out _) ? info.WifiMac : "",
        };
        return new ConfigFlowResult.Finish(config);
    }

    private async Task<(SamsungTvDeviceInfo? Info, string? Failure)> ReadDeviceInfoAsync(
        ConfigFlowContext context, string host, CancellationToken ct)
    {
        var egress = context.HostServices.TryGet<IHttpEgress>();
        if (egress is null) return (null, SamsungTvPlugin.MissingEgress);
        using var http = egress.CreateHttpClient(new PluginHttpClientOptions { Timeout = HttpTimeout });
        var info = await SamsungTvPlugin.ReadDeviceInfoAsync(http, host, Ports.Plain, ct).ConfigureAwait(false);
        return info is null
            ? (null, $"The TV at {host} does not answer on port {SamsungTvSettings.PlainPort}. Turn it on, check the address, and try again. A TV from before 2016 is not supported.")
            : (info, null);
    }

    private static Dictionary<string, string> Entered(IReadOnlyDictionary<string, object?> answers)
    {
        var entered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[] { SamsungTvSettings.HostKey, SamsungTvSettings.WakeAddressKey, SamsungTvSettings.UpnpLocationKey })
            if (answers.GetValueOrDefault(name)?.ToString()?.Trim() is { Length: > 0 } text)
                entered[name] = text;
        return entered;
    }
}
