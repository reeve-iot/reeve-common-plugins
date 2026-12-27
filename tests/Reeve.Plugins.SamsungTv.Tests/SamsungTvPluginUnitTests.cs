using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.SamsungTv.Tests;

public sealed class SamsungTvPluginUnitTests
{
    private static Dictionary<string, string> Config() => new()
    {
        ["host"] = "192.0.2.20",
        ["port"] = "8002",
        ["token"] = "12345678",
        ["deviceId"] = "uuid:tv",
        ["mac"] = "aa:bb:cc:dd:ee:ff",
    };

    private sealed class UnusedEgress : IHttpEgress
    {
        public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) => new();
    }

    [Theory]
    [InlineData("uuid:tv", "aa:bb:cc:dd:ee:ff", true)]
    [InlineData("uuid:tv", null, true)]
    [InlineData("uuid:tv", "00:00:00:00:00:00", true)]
    [InlineData("uuid:tv", "aa:bb:cc:dd:ee:01", false)]
    [InlineData(null, "AA-BB-CC-DD-EE-FF", true)]
    [InlineData("uuid:other", "aa:bb:cc:dd:ee:01", false)]
    [InlineData(null, "aa:bb:cc:dd:ee:01", false)]
    [InlineData(null, "00:00:00:00:00:00", false)]
    [InlineData(null, null, false)]
    public void A_device_is_the_paired_TV_only_when_its_identifier_or_its_hardware_address_says_so(string? id, string? mac, bool same)
    {
        SamsungTvSettings.TryParse(Config(), out var settings, out var error).Should().BeTrue(error);

        settings!.IsSameTv(new SamsungTvDeviceInfo(id, "TV", null, mac, "on", false)).Should().Be(same);
    }

    [Theory]
    [InlineData("192.0.2.255")]
    [InlineData("255.255.255.255")]
    public void A_broadcast_address_is_taken_for_switching_on(string address)
    {
        var config = Config();
        config["wakeAddress"] = address;

        SamsungTvSettings.TryParse(config, out _, out var error).Should().BeTrue(error);
    }

    [Theory]
    [InlineData("192.0.2.20")]
    [InlineData("tv.example")]
    [InlineData("55tv")]
    [InlineData("living-room.home.arpa")]
    [InlineData("2001:db8::20")]
    [InlineData("2001:0db8:0:0::20")]
    public void An_address_that_reads_one_way_only_is_taken(string address)
    {
        var config = Config();
        config["host"] = address;

        SamsungTvSettings.TryParse(config, out var settings, out var error).Should().BeTrue(error);
        settings!.Host.Should().Be(address);
    }

    [Theory]
    [InlineData("host", "", "address")]
    [InlineData("host", "two words", "address")]
    [InlineData("port", "55000", "port")]
    [InlineData("deviceId", "", "identifier")]
    [InlineData("mac", "aa:bb", "hardware address")]
    [InlineData("host", "010.0.0.1", "ambiguous")]
    [InlineData("host", "2130706433", "ambiguous")]
    [InlineData("host", "0x7f.0.0.1", "ambiguous")]
    [InlineData("host", "0x7f000001", "ambiguous")]
    [InlineData("host", "127.1", "ambiguous")]
    [InlineData("host", "192.0.2.256", "ambiguous")]
    [InlineData("host", "198.51.100.7.", "ambiguous")]
    [InlineData("host", "１９２.0.2.20", "address")]
    [InlineData("host", "224.0.0.1", "multicast")]
    [InlineData("host", "239.255.255.250", "multicast")]
    [InlineData("host", "255.255.255.255", "broadcast")]
    [InlineData("host", "0.0.0.0", "unspecified")]
    [InlineData("host", "ff02::1", "multicast")]
    [InlineData("host", "::", "unspecified")]
    [InlineData("host", "::ffff:224.0.0.1", "multicast")]
    [InlineData("wakeAddress", "192.0.2.0255", "IPv4")]
    [InlineData("wakeAddress", "224.0.0.1", "broadcast")]
    [InlineData("wakeAddress", "0.0.0.0", "broadcast")]
    [InlineData("mac", "00:00:00:00:00:00", "hardware address")]
    [InlineData("mac", "ff:ff:ff:ff:ff:ff", "hardware address")]
    [InlineData("wakeAddress", "fe80::1", "IPv4")]
    [InlineData("upnpLocation", "http://198.51.100.9:9197/dmr", "own address")]
    public async Task A_wrong_configuration_is_reported_as_not_configured_and_names_the_field(string key, string value, string named)
    {
        var config = Config();
        config[key] = value;
        using var host = new FakePluginHostServices().With<IHttpEgress>(new UnusedEgress());
        await using var plugin = new SamsungTvPlugin(Guid.NewGuid(), config, host);

        await plugin.StartAsync(CancellationToken.None);

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain(named);
        if (value.Length > 0) health.Message.Should().NotContain(value);
    }

    [Fact]
    public async Task Without_the_http_permission_the_plugin_says_so_and_refuses_commands()
    {
        using var host = new FakePluginHostServices();
        await using var plugin = new SamsungTvPlugin(Guid.NewGuid(), Config(), host);

        await plugin.StartAsync(CancellationToken.None);

        plugin.GetHealth().Should().Match<PluginHealthReport>(h =>
            h.Status == PluginHealthStatus.NotConfigured && h.Message!.Contains("http.outbound"));
        var act = () => plugin.SendDeviceCommandAsync("uuid:tv",
            DeviceCommand.Single(DeviceType.MediaPlayer, DeviceCommandValue.Toggle("mediaplayer.isOn", true)), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*http.outbound*");
    }

    [Fact]
    public async Task A_command_for_another_device_is_refused()
    {
        using var host = new FakePluginHostServices().With<IHttpEgress>(new UnusedEgress());
        await using var plugin = new SamsungTvPlugin(Guid.NewGuid(), Config(), host) { PollInterval = TimeSpan.FromHours(1) };
        await plugin.StartAsync(CancellationToken.None);

        var act = () => plugin.SendDeviceCommandAsync("uuid:other", "sendKey", """{"sendKey":{"key":"KEY_HOME"}}""", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*uuid:other*");
    }

    [Theory]
    [InlineData("""{"sendKey":"KEY_HOME"}""", "KEY_HOME")]
    [InlineData("""{"sendKey":{"key":"KEY_HOME"}}""", "KEY_HOME")]
    [InlineData("""{"sendKey":{"keys":["KEY_1","KEY_ENTER"]}}""", "KEY_1,KEY_ENTER")]
    public void The_sendKey_payload_names_one_key_or_several(string payload, string keys)
    {
        SamsungTvPlugin.ReadKeys(payload).Should().Equal(keys.Split(','));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"key":"KEY_HOME"}""")]
    [InlineData("""{"sendKey":{}}""")]
    [InlineData("""{"sendKey":7}""")]
    [InlineData("""{"sendKey":""}""")]
    [InlineData("""{"sendKey":{"keys":[]}}""")]
    [InlineData("""{"sendKey":"HOME"}""")]
    [InlineData("""{"sendKey":{"keys":["KEY_1",null]}}""")]
    [InlineData("""{"sendKey":{"key":"KEY_1","key":"KEY_2"}}""")]
    public void A_sendKey_payload_without_valid_keys_is_refused(string payload)
    {
        var act = () => SamsungTvPlugin.ReadKeys(payload);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task Several_raw_properties_in_one_request_are_refused()
    {
        using var host = new FakePluginHostServices().With<IHttpEgress>(new UnusedEgress());
        await using var plugin = new SamsungTvPlugin(Guid.NewGuid(), Config(), host) { PollInterval = TimeSpan.FromHours(1) };
        await plugin.StartAsync(CancellationToken.None);

        var act = () => plugin.SendDeviceCommandAsync(
            Config()["deviceId"], "composite", """{"sendKey":"KEY_HOME","other":1}""", CancellationToken.None);

        await act.Should().ThrowAsync<NotSupportedException>().WithMessage("*one raw property at a time*sendKey*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_TV_declares_sendKey_as_a_writable_property_on_or_off(bool on)
    {
        var device = SamsungTvDeviceModel.Canonical("uuid:x", "TV", new SamsungTvState(on, null, null));

        device.UnmappedProperties.Should().ContainSingle(p => p.Key == "sendKey")
            .Which.Should().Match<CanonicalUnmappedProperty>(p => p.Writable && p.CurrentValue == null);
    }

    [Fact]
    public async Task The_flow_refuses_an_address_that_is_no_host_before_it_touches_the_network()
    {
        using var host = new FakePluginHostServices();
        var context = new ConfigFlowContext
        {
            FlowId = "flow",
            UserId = Guid.NewGuid(),
            PluginTypeId = SamsungTvPluginFactory.TypeId,
            HostServices = host,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        };

        var result = await new SamsungTvPluginFactory().SubmitAsync(
            SamsungTvPluginFactory.DeviceStepId, new Dictionary<string, object?> { ["host"] = "two words" }, context, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Retry>();
    }

    [Fact]
    public void A_wake_packet_is_six_times_FF_and_sixteen_times_the_address()
    {
        var mac = new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0x01 };

        var packet = WakeOnLan.MagicPacket(mac);

        packet.Should().HaveCount(102);
        packet.Take(6).Should().AllBeEquivalentTo((byte)0xFF);
        Enumerable.Range(0, 16).Should().AllSatisfy(i => packet.Skip(6 + i * 6).Take(6).Should().Equal(mac));
    }

    [Theory]
    [InlineData(10, 100, 10)]
    [InlineData(15, 30, 50)]
    [InlineData(31, 30, 100)]
    public void A_volume_of_the_TV_becomes_a_percentage_of_its_maximum(int volume, int max, int percent)
    {
        SamsungTvRenderingControl.ToPercent(volume, max).Should().Be(percent);
    }

    [Theory]
    [InlineData(50, 30, 15)]
    [InlineData(150, 100, 100)]
    [InlineData(-3, 100, 0)]
    public void A_percentage_becomes_a_volume_within_the_range_of_the_TV(double percent, int max, int volume)
    {
        SamsungTvRenderingControl.FromPercent(percent, max).Should().Be(volume);
    }

    [Fact]
    public void Apps_follow_the_input_keys_in_alphabetical_order_without_duplicates()
    {
        var sources = SamsungTvDeviceModel.Sources(
            [new SamsungTvApp("YouTube", "1"), new SamsungTvApp("Netflix", "2"), new SamsungTvApp("TV", "3"), new SamsungTvApp("Netflix", "4")]);

        sources.Should().Equal("TV", "HDMI", "Netflix", "YouTube");
    }

    [Fact]
    public void A_TV_that_is_off_reports_neither_volume_nor_mute()
    {
        var off = SamsungTvDeviceModel.Canonical("uuid:tv", "TV", new SamsungTvState(false, 10, false));

        off.State.Should().Be(MediaPlayerStateTokens.Off);
        off.IsOn.Should().BeFalse();
        off.Volume.Should().BeNull();
        off.IsMuted.Should().BeNull();
    }
}
