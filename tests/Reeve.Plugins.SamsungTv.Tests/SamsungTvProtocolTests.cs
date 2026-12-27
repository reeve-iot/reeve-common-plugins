using System.Text.Json.Nodes;
using AwesomeAssertions;
using Xunit;

namespace Reeve.Plugins.SamsungTv.Tests;

public sealed class SamsungTvProtocolTests
{
    [Fact]
    public void The_channel_address_carries_the_name_in_base64_and_the_token()
    {
        var secure = SamsungTvProtocol.ChannelUri("192.0.2.20", 8002, tls: true, "12345678");
        var plain = SamsungTvProtocol.ChannelUri("tv.example", 8001, tls: false, null);

        secure.AbsoluteUri.Should().Be("wss://192.0.2.20:8002/api/v2/channels/samsung.remote.control?name=UmVldmU%3D&token=12345678");
        plain.AbsoluteUri.Should().Be("ws://tv.example:8001/api/v2/channels/samsung.remote.control?name=UmVldmU%3D");
    }

    [Fact]
    public void A_key_is_sent_as_a_remote_control_message()
    {
        var message = JsonNode.Parse(SamsungTvProtocol.Key(SamsungTvProtocol.Click, "KEY_VOLUP"))!;

        message["method"]!.GetValue<string>().Should().Be("ms.remote.control");
        message["params"]!["Cmd"]!.GetValue<string>().Should().Be("Click");
        message["params"]!["DataOfCmd"]!.GetValue<string>().Should().Be("KEY_VOLUP");
        message["params"]!["Option"]!.GetValue<string>().Should().Be("false");
        message["params"]!["TypeOfRemote"]!.GetValue<string>().Should().Be("SendRemoteKey");
    }

    [Fact]
    public void An_app_is_started_by_its_identifier()
    {
        var message = JsonNode.Parse(SamsungTvProtocol.LaunchApp(new SamsungTvApp("Netflix", "3201907018807")))!;

        message["method"]!.GetValue<string>().Should().Be("ms.channel.emit");
        message["params"]!["event"]!.GetValue<string>().Should().Be("ed.apps.launch");
        message["params"]!["to"]!.GetValue<string>().Should().Be("host");
        message["params"]!["data"]!["action_type"]!.GetValue<string>().Should().Be("DEEP_LINK");
        message["params"]!["data"]!["appId"]!.GetValue<string>().Should().Be("3201907018807");
    }

    [Fact]
    public void The_connect_event_gives_the_token_whether_the_TV_writes_it_as_text_or_as_a_number()
    {
        SamsungTvProtocol.ParseEvent("""{"event":"ms.channel.connect","data":{"id":"x","token":"87654321"}}""")!
            .Should().BeEquivalentTo(new { Kind = SamsungTvEventKind.Connected, Token = "87654321" });
        SamsungTvProtocol.ParseEvent("""{"event":"ms.channel.connect","data":{"id":"x","token":87654321}}""")!.Token.Should().Be("87654321");
        SamsungTvProtocol.ParseEvent("""{"event":"ms.channel.connect","data":{"id":"x"}}""")!.Token.Should().BeNull();
    }

    [Theory]
    [InlineData("ms.channel.unauthorized", SamsungTvEventKind.Unauthorized)]
    [InlineData("ms.channel.timeOut", SamsungTvEventKind.TimedOut)]
    [InlineData("ms.channel.clientConnect", SamsungTvEventKind.Other)]
    public void Channel_events_are_told_apart(string name, object kind)
    {
        SamsungTvProtocol.ParseEvent($$"""{"event":"{{name}}"}""")!.Kind.Should().Be((SamsungTvEventKind)kind);
    }

    [Fact]
    public void The_app_list_keeps_the_apps_with_a_name_and_an_identifier()
    {
        var parsed = SamsungTvProtocol.ParseEvent(
            """{"event":"ed.installedApp.get","from":"host","data":{"data":[{"appId":"111","app_type":2,"name":"YouTube"},{"appId":"org.tizen.browser","app_type":4,"name":"Internet"},{"app_type":2,"name":"Nameless id"},17]}}""")!;

        parsed.Apps.Should().Equal(new SamsungTvApp("YouTube", "111"), new SamsungTvApp("Internet", "org.tizen.browser"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"event":"ms.error","event":"ms.channel.connect"}""")]
    [InlineData("""{"event":"ed.installedApp.get","data":{"data":[],"data":[]}}""")]
    public void What_is_not_an_event_is_ignored(string text)
    {
        SamsungTvProtocol.ParseEvent(text).Should().BeNull();
    }

    [Fact]
    public void The_device_information_gives_identity_power_and_kind()
    {
        var info = SamsungTvProtocol.ParseDeviceInfo(
            """{"device":{"FrameTVSupport":"true","PowerState":"standby","TokenAuthSupport":"true","id":"uuid:abc","modelName":"QE55LS03","name":"Frame","wifiMac":"aa:bb:cc:dd:ee:ff"},"id":"uuid:abc","name":"Frame"}""")!;

        info.Should().Be(new SamsungTvDeviceInfo("uuid:abc", "Frame", "QE55LS03", "aa:bb:cc:dd:ee:ff", "standby", true, TokenAuthSupport: true));
        info.IsOn.Should().BeFalse();
        SamsungTvProtocol.ParseDeviceInfo("""{"name":"no device member"}""").Should().BeNull();
    }

    [Theory]
    [InlineData("uuid:00000000-0000-0000-0000-000000000000", null)]
    [InlineData("0", null)]
    [InlineData("uuid:00000000-0000-0000-0000-000000000001", "uuid:00000000-0000-0000-0000-000000000001")]
    public void An_identifier_of_zeros_only_is_none(string told, string? id)
    {
        SamsungTvProtocol.ParseDeviceInfo($$"""{"device":{"id":"{{told}}","duid":"{{told}}"},"id":"{{told}}"}""")!.Id.Should().Be(id);
    }

    [Theory]
    [InlineData("UE55JU6400", true)]
    [InlineData("UE48H6400", true)]
    [InlineData("UE40K5500", false)]
    [InlineData("QE55Q80RATXXH", false)]
    [InlineData("TV", false)]
    public void Only_models_of_2014_and_2015_need_the_encrypted_pairing(string model, bool encrypted)
    {
        new SamsungTvDeviceInfo("id", "name", model, null, null, false).NeedsEncryptedPairing.Should().Be(encrypted);
    }

    [Theory]
    [InlineData("KEY_HOME", true)]
    [InlineData("KEY_0", true)]
    [InlineData("KEY_", false)]
    [InlineData("HOME", false)]
    [InlineData("KEY_home", false)]
    [InlineData("KEY_A\"B", false)]
    public void A_key_is_KEY_and_capitals_digits_or_underscores(string key, bool valid)
    {
        SamsungTvProtocol.IsKey(key).Should().Be(valid);
    }
}
