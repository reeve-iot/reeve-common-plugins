using AwesomeAssertions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Plugins.AndroidTvRemote.Pairing;
using Reeve.Plugins.AndroidTvRemote.Protocol;
using Reeve.Plugins.AndroidTvRemote.Simulator;
using Reeve.Plugins.AndroidTvRemote.Tests.Support;
using Xunit;

namespace Reeve.Plugins.AndroidTvRemote.Tests;

public sealed class DocumentedBytesTests
{
    private static readonly SimulatedTvOptions DocumentedTv = new()
    {
        Greeting = [10, 3, 8, 255, 4],
        StateMessages =
        [
            [194, 2, 2, 8, 1],
            [162, 1, 22, 10, 20, 98, 18, 111, 114, 103, 46, 100, 114, 111, 105, 100, 116, 118, 46, 112, 108, 97, 121, 116, 118],
            [146, 3, 15, 8, 9, 16, 10, 26, 7, 84, 80, 77, 49, 55, 49, 69, 32, 1],
        ],
    };

    [Fact]
    public async Task The_messages_documented_for_a_real_TV_give_its_power_and_app_and_no_volume()
    {
        await using var tv = new SimulatedTv(DocumentedTv);
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);

        var state = await host.StateAsync(s => s.AppId() is not null, "the app");

        state.IsOn.Should().BeTrue();
        state.AppId().Should().Be("org.droidtv.playtv");
        state.Volume.Should().BeNull();
        state.IsMuted.Should().BeNull();
    }

    [Fact]
    public async Task Keys_and_links_go_out_in_the_documented_bytes()
    {
        await using var tv = new SimulatedTv(DocumentedTv);
        using var host = new ObservedHost();
        await using var plugin = await Tv.StartedAsync(host, tv);
        var before = tv.Received.Count;

        await plugin.SendDeviceCommandAsync(Tv.DeviceId, "sendKey", """{"sendKey":{"key":"volumeUp","hold":true}}""", CancellationToken.None);
        await plugin.SendDeviceCommandAsync(Tv.DeviceId, "sendKey", """{"sendKey":{"key":"channelUp"}}""", CancellationToken.None);
        await plugin.SendDeviceCommandAsync(Tv.DeviceId, "launch", """{"launch":"https://www.netflix.com/title.*"}""", CancellationToken.None);
        await tv.UntilAsync(t => t.Links.Count == 1, "the link");

        tv.Received.Skip(before).Should().BeEquivalentTo<byte[]>(
        [
            [82, 4, 8, 24, 16, 1],
            [82, 4, 8, 24, 16, 2],
            [82, 5, 8, 166, 1, 16, 3],
            [210, 5, 33, 10, 31, .. "https://www.netflix.com/title.*"u8],
        ], options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task The_code_is_asked_for_in_the_documented_bytes()
    {
        await using var tv = new SimulatedTv();
        var desk = new PairingDesk { Ports = tv.Ports(), Times = Tv.Links };

        (await desk.ShowCodeAsync("flow", "127.0.0.1", null, CancellationToken.None)).Should().BeOfType<ConfigFlowResult.NextStep>();
        await desk.EndAsync("flow");

        tv.Received.Skip(1).Should().BeEquivalentTo<byte[]>(
        [
            [8, 2, 16, 200, 1, 162, 1, 8, 10, 4, 8, 3, 16, 6, 24, 1],
            [8, 2, 16, 200, 1, 242, 1, 8, 10, 4, 8, 3, 16, 6, 16, 1],
        ], options => options.WithStrictOrdering());
    }

    [Theory]
    [InlineData("atvremote/a/b/Kitchen/02:00:00:00:00:0A", "Kitchen", "androidtv-02000000000a")]
    [InlineData("Kitchen", null, null)]
    public async Task The_name_and_the_address_come_from_the_certificate_of_the_TV(string subject, string? name, string? deviceId)
    {
        await using var tv = new SimulatedTv(new SimulatedTvOptions { Subject = subject });
        using var client = ClientCertificate.TryRead(ClientCertificate.Create())!;
        await using var channel = await TvChannel.OpenAsync(
            "127.0.0.1", tv.PairingPort, client, null, Tv.Links.Connect, TimeProvider.System, CancellationToken.None);

        TvIdentity.NameOf(channel.TvCertificate).Should().Be(name);
        if (deviceId is not null) TvIdentity.DeviceIdOf(channel.TvCertificate).Should().Be(deviceId);
    }
}
