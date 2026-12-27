using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.DenonAvr.Tests;

public class RecordedReceiverTests
{
    [Fact]
    public async Task A_2016_Denon_receiver_is_read_through_the_command_interface_on_port_8080()
    {
        var receiver = new RecordedReceiver("AVC-X3700H", 8080);
        var (plugin, host) = await TestHost.StartAsync(receiver, ("Zone2", "true"));
        await using var _ = plugin;

        var main = host.Latest("main");
        main.FriendlyName.Should().Be("Denon");
        main.State.Should().Be(MediaPlayerStateTokens.Off);
        main.IsOn.Should().BeFalse();
        main.Volume.Should().Be(38);
        main.IsMuted.Should().BeFalse();
        main.Source.Should().Be("Apple TV");
        main.SoundMode.Should().Be("STEREO");
        host.Discovered("main").Source!.AllowedValues.Should()
            .Equal("BD Player", "Apple TV", "Tuner", "HEOS Music", "TV Audio", "Bluetooth");
        host.Discovered("main").Command!.AllowedValues.Should().Equal("play", "pause", "stop");
        host.Discovered("main").MediaTitle.Should().BeNull();

        var zone2 = host.Latest("zone2");
        zone2.FriendlyName.Should().Be("Denon Zone2");
        zone2.IsOn.Should().BeFalse();
        zone2.Volume.Should().Be(40);
        zone2.Source.Should().Be("SOURCE");
        zone2.SoundMode.Should().BeNull();
        host.Discovered("zone2").SoundMode.Should().BeNull();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_2016_Marantz_receiver_reports_its_zones_and_renamed_sources()
    {
        var (plugin, host) = await TestHost.StartAsync(new RecordedReceiver("SR6012", 8080), ("Zone2", "true"));
        await using var _ = plugin;

        var main = host.Latest("main");
        main.FriendlyName.Should().Be("Marantz SR6012");
        main.State.Should().Be(MediaPlayerStateTokens.On);
        main.IsOn.Should().BeTrue();
        main.Volume.Should().Be(56);
        main.Source.Should().Be("Phono");
        host.Discovered("main").Source!.AllowedValues.Should().NotContain(["CBL/SAT", "AUX1", "AUX2"]);
        host.Latest("zone2").Source.Should().Be("HEOS Music");
        host.Latest("zone2").Volume.Should().Be(44);
    }

    [Fact]
    public async Task A_receiver_of_2014_is_read_on_port_80_and_offers_now_playing_and_track_commands()
    {
        var receiver = new RecordedReceiver("AVR-X4100W", 80);
        var (plugin, host) = await TestHost.StartAsync(receiver, ("Zone2", "true"), ("Zone3", "true"));
        await using var _ = plugin;

        var main = host.Latest("main");
        main.FriendlyName.Should().Be("Denon AVR-X4100W");
        main.State.Should().Be(MediaPlayerStateTokens.On);
        main.Volume.Should().Be(57);
        main.Source.Should().Be("Sky");
        main.SoundMode.Should().Be("MOVIE");
        main.UnmappedProperties.Should().ContainSingle(p => p.Key == "soundModeReported")
            .Which.CurrentValue.Should().Be("DTS Neo:X Cinema");
        host.Discovered("main").Source!.AllowedValues.Should().Contain(["Sky", "Dreambox", "PS3", "Internet Radio"])
            .And.NotContain(["Blu-ray", "CD", "Phono"]);
        host.Discovered("main").Command!.AllowedValues.Should().Equal(MediaPlayerCommandTokens.All);
        host.Discovered("main").MediaTitle.Should().NotBeNull();
        host.Latest("zone3").IsOn.Should().BeFalse();
        host.Latest("zone3").Volume.Should().Be(40);
        receiver.Requests.Should().OnlyContain(r => r.Port == 80);
    }

    [Fact]
    public async Task A_receiver_without_the_command_interface_is_read_from_its_status_documents()
    {
        var (plugin, host) = await TestHost.StartAsync(
            new RecordedReceiver("AVR-3312", 80), ("Zone2", "true"), ("Zone3", "true"));
        await using var _ = plugin;

        var main = host.Latest("main");
        main.State.Should().Be(MediaPlayerStateTokens.Playing);
        main.IsOn.Should().BeTrue();
        main.Volume.Should().Be(16);
        main.Source.Should().Be("Internet Radio");
        main.SoundMode.Should().Be("STEREO");
        main.MediaTitle.Should().Be("Moetley Crüe - Girls, girls, girls");
        main.MediaArtist.Should().BeNull();
        host.Discovered("main").Source!.AllowedValues.Should().Contain(["NET/USB", "GAME1"]).And.NotContain("HDRADIO");

        host.Latest("zone2").Source.Should().Be("GAME2");
        host.Latest("zone2").Volume.Should().Be(70);
        host.Latest("zone3").Source.Should().Be("GAME1");
        host.Latest("zone3").Volume.Should().Be(49);
        host.Latest("zone3").State.Should().Be(MediaPlayerStateTokens.Off);
        host.Discovered("zone2").Source!.AllowedValues.Should().Contain("GAME2").And.NotContain("HDRADIO");
        host.Discovered("zone3").Source!.AllowedValues.Should().NotContain("HDRADIO");
    }

    [Fact]
    public async Task The_source_code_of_the_status_document_wins_over_the_shown_name_and_the_lowest_volume_is_zero()
    {
        var (plugin, host) = await TestHost.StartAsync(new RecordedReceiver("AVR-X2100W", 80));
        await using var _ = plugin;

        var main = host.Latest("main");
        main.FriendlyName.Should().Be("Denon AVR-X2100W");
        main.Source.Should().Be("Internet Radio");
        main.Volume.Should().Be(0);
        main.State.Should().Be(MediaPlayerStateTokens.Playing);
        main.MediaTitle.Should().Be("Sia - The Greatest (feat. Kendrick Lamar)");
        main.MediaArtist.Should().Be("1.fm Absolute TOP 40");
    }

    [Fact]
    public async Task A_zone_whose_status_document_is_blank_does_not_exist()
    {
        var (plugin, host) = await TestHost.StartAsync(
            new RecordedReceiver("M-CR603", 80), ("Zone2", "true"), ("Zone3", "true"));
        await using var _ = plugin;

        host.DeviceEventSink.Discovered.Select(d => d.SourceId).Should().Equal("main");
        host.Latest("main").Volume.Should().Be(8);
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        plugin.GetHealth().Message.Should().Contain("zone 2 or 3");
    }

    [Fact]
    public async Task Sources_that_share_a_default_name_are_listed_once_and_select_the_code_the_receiver_reports()
    {
        var receiver = new RecordedReceiver("M-CR510-2", 80);
        var (plugin, host) = await TestHost.StartAsync(receiver);
        await using var _ = plugin;

        host.Latest("main").Source.Should().Be("AUX:Digital In");
        host.Discovered("main").Source!.AllowedValues.Should().ContainSingle(name => name == "AUX:Digital In");

        await plugin.SendDeviceCommandAsync("main",
            TestHost.Command(DeviceCommandValue.OpenEnum("mediaplayer.source", "AUX:Digital In")), default);

        receiver.Requests.Should().ContainSingle(r => r.PathAndQuery.StartsWith("/goform/formiPhoneAppDirect.xml"))
            .Which.PathAndQuery.Should().EndWith("?SIAUXD");
    }

    [Fact]
    public async Task Hidden_sources_are_listed_when_all_sources_are_asked_for()
    {
        var (plugin, host) = await TestHost.StartAsync(new RecordedReceiver("AVC-X3700H", 8080), ("ShowAllSources", "true"));
        await using var _ = plugin;

        host.Discovered("main").Source!.AllowedValues.Should().Contain(["CBL/SAT", "DVD", "Game", "AUX", "8K", "CD", "Phono"]);
    }
}
