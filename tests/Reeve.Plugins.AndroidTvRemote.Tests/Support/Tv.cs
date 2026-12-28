using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.AndroidTvRemote.Protocol;
using Reeve.Plugins.AndroidTvRemote.Simulator;

namespace Reeve.Plugins.AndroidTvRemote.Tests.Support;

internal static class Tv
{
    public const string DeviceId = "androidtv-020000000001";
    public const string Apps = "Video = com.example.video https://video.example/title\nRadio = com.example.radio\nNews = https://news.example/live";

    private static readonly string Certificate = ClientCertificate.Create();

    public static TvPorts Ports(this SimulatedTv tv) => new(tv.RemotePort, tv.PairingPort);

    public static async Task<Dictionary<string, string>> ConfigAsync(SimulatedTv tv, bool trusted = true)
    {
        using var client = ClientCertificate.TryRead(Certificate)!;
        if (trusted) tv.Trust(client);
        var told = "";
        try
        {
            await using var channel = await TvChannel.OpenAsync(
                "127.0.0.1", tv.PairingPort, client, null, TimeSpan.FromSeconds(20), TimeProvider.System, CancellationToken.None);
            told = TvIdentity.FingerprintOf(channel.TvCertificate);
        }
        catch (TvUnreachableException)
        {
        }

        return new Dictionary<string, string>
        {
            [AndroidTvRemoteSettings.HostKey] = "127.0.0.1",
            [AndroidTvRemoteSettings.DeviceIdKey] = DeviceId,
            [AndroidTvRemoteSettings.NameKey] = "Living room",
            [AndroidTvRemoteSettings.AppsKey] = Apps,
            [AndroidTvRemoteSettings.TvFingerprintKey] = told,
            [AndroidTvRemoteSettings.CertificateKey] = Certificate,
        };
    }

    public static readonly AndroidTvRemotePauses Patient = new()
    {
        Probe = TimeSpan.FromHours(1),
        Lease = TimeSpan.FromHours(1),
        FirstReconnect = TimeSpan.FromHours(1),
        LongestReconnect = TimeSpan.FromHours(1),
        NotWelcome = TimeSpan.FromHours(1),
    };

    public static readonly AndroidTvRemotePauses Quick = new()
    {
        Probe = TimeSpan.FromMilliseconds(20),
        Lease = TimeSpan.FromMilliseconds(10),
        FirstReconnect = TimeSpan.FromMilliseconds(5),
        LongestReconnect = TimeSpan.FromMilliseconds(20),
        NotWelcome = TimeSpan.FromMilliseconds(10),
    };

    public static readonly AndroidTvRemoteCommandTimes Long = new()
    {
        Power = TimeSpan.FromMinutes(5),
        Launch = TimeSpan.FromMinutes(5),
        Report = TimeSpan.FromMinutes(5),
        Volume = TimeSpan.FromMinutes(5),
        AfterAnError = TimeSpan.FromMilliseconds(1),
        OwnReport = TimeSpan.FromMilliseconds(1),
        Quiet = TimeSpan.FromMilliseconds(1),
        Hold = TimeSpan.FromMilliseconds(1),
        BetweenKeys = TimeSpan.FromMilliseconds(1),
    };

    public static readonly AndroidTvRemoteCommandTimes Short = Long with
    {
        Power = TimeSpan.FromMilliseconds(20),
        Launch = TimeSpan.FromMilliseconds(20),
        Report = TimeSpan.FromMilliseconds(20),
    };

    public static readonly TvLinkTimes Links = new()
    {
        Connect = TimeSpan.FromSeconds(30),
        Answer = TimeSpan.FromSeconds(30),
        FirstVolume = TimeSpan.FromSeconds(30),
        Silence = TimeSpan.FromMinutes(5),
        Write = TimeSpan.FromSeconds(30),
    };

    public static AndroidTvRemotePlugin Plugin(
        IPluginHostServices host, SimulatedTv tv, Dictionary<string, string> config, AndroidTvRemotePauses? pauses = null,
        AndroidTvRemoteCommandTimes? times = null, TvLinkTimes? links = null, TimeProvider? clock = null) => new(Guid.NewGuid(), config, host)
        {
            Ports = tv.Ports(),
            Pauses = pauses ?? Quick,
            CommandTimes = times ?? Long,
            Times = links ?? Links,
            Clock = clock ?? TimeProvider.System,
        };

    public static async Task<AndroidTvRemotePlugin> StartedAsync(
        ObservedHost host, SimulatedTv tv, AndroidTvRemoteCommandTimes? times = null, AndroidTvRemotePauses? pauses = null)
    {
        var plugin = Plugin(host, tv, await ConfigAsync(tv), pauses, times);
        await plugin.StartAsync(CancellationToken.None);
        await host.StateAsync(_ => true, "a first state");
        return plugin;
    }

    public static DeviceCommand Command(params DeviceCommandValue[] values) => new(DeviceType.MediaPlayer, values);

    public static DeviceCommand Power(bool on) => Command(DeviceCommandValue.Toggle(AndroidTvRemoteDeviceModel.IsOnKey, on));

    public static DeviceCommand Mute(bool muted) => Command(DeviceCommandValue.Toggle(AndroidTvRemoteDeviceModel.IsMutedKey, muted));

    public static DeviceCommand Volume(double percent) => Command(DeviceCommandValue.Number(AndroidTvRemoteDeviceModel.VolumeKey, percent));

    public static DeviceCommand Source(string app) => Command(DeviceCommandValue.OpenEnum(AndroidTvRemoteDeviceModel.SourceKey, app));

    public static DeviceCommand Transport(string token) => Command(DeviceCommandValue.Enum(AndroidTvRemoteDeviceModel.CommandKey, token));

    public static string? AppId(this MediaPlayerDevice device) =>
        device.UnmappedProperties?.FirstOrDefault(p => p.Key == AndroidTvRemoteDeviceModel.AppIdKey)?.CurrentValue;

    public static async Task UntilHealthAsync(AndroidTvRemotePlugin plugin, Func<PluginHealthReport, bool> holds)
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!holds(plugin.GetHealth()))
        {
            if (patience.IsCancellationRequested) throw new TimeoutException($"The health stayed at: {plugin.GetHealth()}");
            await Task.Yield();
        }
    }
}
