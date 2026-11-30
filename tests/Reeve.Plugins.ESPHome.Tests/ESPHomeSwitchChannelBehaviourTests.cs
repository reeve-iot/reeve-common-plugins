using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeSwitchChannelBehaviourTests
{
    private const string Device = "n/#switches";

    private static readonly MockSwitch A = new(201, "a", "Alpha", InitiallyOn: false);
    private static readonly MockSwitch B = new(202, "b", "Bravo", InitiallyOn: false);
    private static readonly MockSwitch C = new(203, "c", "Charlie", InitiallyOn: false);

    private sealed record Rig(ESPHomePlugin Plugin, IPluginHostServices Host, DeviceEventLog Log);

    private static async Task<Rig> ConnectAsync(
        MockESPHomeServer server, InMemoryObjectStorage? storage = null, TimeSpan? dumpWindow = null, TimeSpan? redescribeTimeout = null)
    {
        var host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);
        if (storage is not null)
        {
            var access = Substitute.For<IObjectStorageAccess>();
            access.Storage.Returns(storage);
            host.TryGet<IObjectStorageAccess>().Returns(access);
        }
        var log = DeviceEventLog.AttachTo(host);
        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "false" } }, host);
        if (dumpWindow is { } window) plugin.SwitchDumpWindow = window;
        if (redescribeTimeout is { } timeout) plugin.RedescribeTimeout = timeout;
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("n", "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);
        await log.WaitForDiscoveryAsync(d => d.SourceId == Device, "the switch device");
        return new Rig(plugin, host, log);
    }

    private static Dictionary<string, int> NumbersOf(TypedDiscoveredDevice device) =>
        ((DiscoveredSwitchDevice)device).Channels.ToDictionary(c => c.SourceId!, c => c.Index);

    private static DeviceCommand Toggles(params (int Channel, bool On)[] values) =>
        new(DeviceType.Switch, values.Select(v => DeviceCommandValue.Toggle($"switch.channels[{v.Channel}].isOn", v.On)).ToArray());

    private static bool ChannelsOn(string rawJson, params string[] keys)
    {
        using var doc = JsonDocument.Parse(rawJson);
        return keys.All(k => doc.RootElement.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True);
    }

    private static IEnumerable<SwitchCommandRequest> Sent(MockESPHomeServer server) =>
        server.ReceivedMessages.OfType<SwitchCommandRequest>();

    [Fact]
    public async Task A_switch_added_between_two_others_leaves_their_numbers_alone()
    {
        await using var server = new MockESPHomeServer { Switches = [A, C] };
        server.Start();
        var rig = await ConnectAsync(server);
        NumbersOf(rig.Log.Discovered.Last(d => d.SourceId == Device)).Should().Equal(new Dictionary<string, int> { ["a"] = 0, ["c"] = 1 });

        server.Switches = [A, B, C];
        var result = await rig.Plugin.RedescribeDeviceAsync(Device, new RedescribeOptions(), default);

        var described = result.Should().BeOfType<RedescribeResult.Described>().Subject;
        NumbersOf(described.Devices.Single(d => d.SourceId == Device))
            .Should().Equal(new Dictionary<string, int> { ["a"] = 0, ["c"] = 1, ["b"] = 2 });
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_removed_switchs_number_is_not_given_to_another_switch()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B] };
        server.Start();
        var rig = await ConnectAsync(server);

        server.Switches = [A, C];
        var result = await rig.Plugin.RedescribeDeviceAsync(Device, new RedescribeOptions(), default);

        NumbersOf(result.Should().BeOfType<RedescribeResult.Described>().Subject.Devices.Single(d => d.SourceId == Device))
            .Should().Equal(new Dictionary<string, int> { ["a"] = 0, ["c"] = 2 });
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task Numbers_hold_across_a_restart_when_the_firmware_changed_meanwhile()
    {
        var storage = new InMemoryObjectStorage();
        await using var server = new MockESPHomeServer { Switches = [A, C] };
        server.Start();
        var first = await ConnectAsync(server, storage);
        await first.Plugin.StopAsync(default);

        server.Switches = [A, B, C];
        var second = await ConnectAsync(server, storage);

        NumbersOf(second.Log.Discovered.Last(d => d.SourceId == Device))
            .Should().Equal(new Dictionary<string, int> { ["a"] = 0, ["c"] = 1, ["b"] = 2 });
        await second.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_command_follows_the_switch_to_its_number_after_one_is_added()
    {
        await using var server = new MockESPHomeServer { Switches = [A, C] };
        server.Start();
        var rig = await ConnectAsync(server);
        server.Switches = [A, B, C];
        await rig.Plugin.RedescribeDeviceAsync(Device, new RedescribeOptions(), default);

        await rig.Plugin.SendDeviceCommandAsync(Device, Toggles((1, true)), default);

        await TestWaits.WaitUntilAsync(() => Sent(server).Any(), "the command to reach the node");
        Sent(server).Should().ContainSingle().Which.Key.Should().Be(C.Key, "channel 1 is still Charlie");
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_switch_turning_on_does_not_turn_the_other_channels_off()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B] };
        server.Start();
        var rig = await ConnectAsync(server);

        await server.PushSwitchStateAsync(A.Key, true);
        await rig.Log.WaitForStateAsync(Device, raw => ChannelsOn(raw, "switch.channels[0].isOn"));
        await server.PushSwitchStateAsync(B.Key, true);

        await rig.Log.WaitForStateAsync(Device, raw => ChannelsOn(raw, "switch.channels[0].isOn", "switch.channels[1].isOn"));
        var last = rig.Log.States.Last(s => s.SourceId == Device);
        last.Device.Should().BeOfType<SwitchDevice>().Which.Channels
            .Select(c => (c.Index, c.IsOn)).Should().Equal((0, true), (1, true));
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task The_connect_dump_never_reports_an_on_channel_as_off()
    {
        await using var server = new MockESPHomeServer { Switches = [A with { InitiallyOn = true }, B with { InitiallyOn = true }] };
        server.Start();
        var rig = await ConnectAsync(server);
        await rig.Log.WaitForStateAsync("n/temp1");
        await rig.Log.WaitForStateAsync(Device, raw => ChannelsOn(raw, "switch.channels[1].isOn"));

        var published = rig.Log.States.Where(s => s.SourceId == Device)
            .Select(s => ((SwitchDevice)s.Device).Channels.Select(c => (c.Index, c.IsOn)).ToArray()).ToArray();

        published.Should().NotBeEmpty().And.OnlyContain(channels => channels.Length == 2 && channels.All(c => c.IsOn),
            "a channel the dump has not reached yet is unknown, and unknown is not off");
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_channel_that_never_reports_does_not_hold_the_device_back_for_good()
    {
        await using var server = new MockESPHomeServer { Switches = [A with { InitiallyOn = true }, B with { ReportsOnSubscribe = false }] };
        server.Start();
        var rig = await ConnectAsync(server, dumpWindow: TimeSpan.Zero);
        await rig.Log.WaitForStateAsync("n/temp1");
        rig.Log.States.Where(s => s.SourceId == Device).Should().BeEmpty("Bravo has not spoken");

        await server.PushSwitchStateAsync(A.Key, true);

        await rig.Log.WaitForStateAsync(Device, raw => ChannelsOn(raw, "switch.channels[0].isOn"));
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_switch_reporting_twice_during_the_dump_does_not_publish_the_others_as_off()
    {
        await using var server = new MockESPHomeServer { Switches = [A with { InitiallyOn = true }, B with { ReportsOnSubscribe = false }] };
        server.Start();
        var rig = await ConnectAsync(server, dumpWindow: TimeSpan.FromMinutes(1));
        await rig.Log.WaitForStateAsync("n/temp1");

        await server.PushSwitchStateAsync(A.Key, true);
        await server.PushSwitchStateAsync(A.Key, false);
        await server.PushSwitchStateAsync(B.Key, true);
        await rig.Log.WaitForStateAsync(Device, raw => ChannelsOn(raw, "switch.channels[1].isOn"));

        rig.Log.States.Where(s => s.SourceId == Device)
            .Select(s => ((SwitchDevice)s.Device).Channels.Count).Should().NotBeEmpty().And.OnlyContain(count => count == 2);
        var first = rig.Log.States.First(s => s.SourceId == Device);
        ((SwitchDevice)first.Device).Channels.Select(c => (c.Index, c.IsOn)).Should().Equal(
            new[] { (0, false), (1, true) }, "Alpha's latest value, with Bravo's first report, is the first thing published");
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_typed_command_to_a_channel_reaches_that_switch()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B] };
        server.Start();
        var rig = await ConnectAsync(server);

        await rig.Plugin.SendDeviceCommandAsync(Device, Toggles((1, true)), default);

        await TestWaits.WaitUntilAsync(() => Sent(server).Any(), "the command to reach the node");
        Sent(server).Should().ContainSingle().Which.Should().Match<SwitchCommandRequest>(r => r.Key == B.Key && r.State);
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_command_with_several_channels_reaches_all_of_them()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B] };
        server.Start();
        var rig = await ConnectAsync(server);

        await rig.Plugin.SendDeviceCommandAsync(Device, Toggles((0, true), (1, true)), default);

        await TestWaits.WaitUntilAsync(() => Sent(server).Count() == 2, "both switch commands to reach the node");
        Sent(server).Select(r => (r.Key, r.State)).Should().BeEquivalentTo(new[] { (A.Key, true), (B.Key, true) });
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_command_naming_an_unknown_channel_is_refused_and_sends_nothing()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B] };
        server.Start();
        var rig = await ConnectAsync(server);

        await rig.Plugin.Invoking(p => p.SendDeviceCommandAsync(Device, Toggles((5, true)), default))
            .Should().ThrowAsync<InvalidOperationException>();
        await rig.Plugin.Invoking(p => p.SendDeviceCommandAsync(Device, Toggles((0, true), (5, true)), default))
            .Should().ThrowAsync<InvalidOperationException>();

        await rig.Plugin.SendDeviceCommandAsync(Device, Toggles((1, true)), default);
        await TestWaits.WaitUntilAsync(() => Sent(server).Any(), "the valid command to reach the node");
        Sent(server).Should().ContainSingle().Which.Key.Should().Be(B.Key);
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_command_without_a_switch_channel_value_is_refused()
    {
        await using var server = new MockESPHomeServer { Switches = [A] };
        server.Start();
        var rig = await ConnectAsync(server);
        var notAChannel = DeviceCommand.Single(DeviceType.Switch, DeviceCommandValue.Number("switch.channels[0].isOn", 1));

        await rig.Plugin.Invoking(p => p.SendDeviceCommandAsync(Device, notAChannel, default))
            .Should().ThrowAsync<InvalidOperationException>();
        await rig.Plugin.Invoking(p => p.SendDeviceCommandAsync(Device, new DeviceCommand(DeviceType.Switch, []), default))
            .Should().ThrowAsync<InvalidOperationException>();
        Sent(server).Should().BeEmpty();
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_json_command_to_another_member_of_a_channel_is_refused()
    {
        await using var server = new MockESPHomeServer { Switches = [A] };
        server.Start();
        var rig = await ConnectAsync(server);

        await rig.Plugin.Invoking(p => p.SendDeviceCommandAsync(Device, "switch.channels[0].brightness", "{\"state\": true}", default))
            .Should().ThrowAsync<InvalidOperationException>();
        Sent(server).Should().BeEmpty();
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_json_command_to_an_unknown_channel_or_without_a_value_is_refused()
    {
        await using var server = new MockESPHomeServer { Switches = [A] };
        server.Start();
        var rig = await ConnectAsync(server);

        await rig.Plugin.Invoking(p => p.SendDeviceCommandAsync(Device, "switch.channels[3].isOn", "{\"state\": true}", default))
            .Should().ThrowAsync<InvalidOperationException>();
        await rig.Plugin.Invoking(p => p.SendDeviceCommandAsync(Device, "switch.channels[0].isOn", "{}", default))
            .Should().ThrowAsync<InvalidOperationException>();
        Sent(server).Should().BeEmpty();
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task Redescribe_returns_the_new_model_without_announcing_or_resubscribing()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B] };
        server.Start();
        var rig = await ConnectAsync(server);
        var announced = rig.Log.Discovered.Count;
        var subscriptions = server.ReceivedMessages.OfType<SubscribeStatesRequest>().Count();
        server.Switches = [A, B, C];

        var result = await rig.Plugin.RedescribeDeviceAsync(Device, new RedescribeOptions(), default);

        var described = result.Should().BeOfType<RedescribeResult.Described>().Subject;
        described.Devices.OfType<DiscoveredSwitchDevice>().Single().Channels.Should().HaveCount(3);
        rig.Log.Discovered.Should().HaveCount(announced, "the host applies a redescribe result, the plugin must not also announce it");
        server.ReceivedMessages.OfType<SubscribeStatesRequest>().Should().HaveCount(subscriptions);
        server.ReceivedMessages.OfType<ListEntitiesRequest>().Should().HaveCount(2);
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task The_live_entities_keep_answering_while_a_redescribe_waits_for_the_node()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B] };
        server.Start();
        var rig = await ConnectAsync(server);
        var gate = server.HoldNextListing();
        server.Switches = [A, B, C];

        var redescribe = rig.Plugin.RedescribeDeviceAsync(Device, new RedescribeOptions(), default).AsTask();
        await TestWaits.WaitUntilAsync(() => server.ReceivedMessages.OfType<ListEntitiesRequest>().Count() == 2, "the node to be asked again");
        await rig.Plugin.SendDeviceCommandAsync(Device, Toggles((1, true)), default);
        await TestWaits.WaitUntilAsync(() => Sent(server).Any(), "the command to reach the node");
        gate.SetResult();
        await redescribe;

        Sent(server).Should().ContainSingle().Which.Key.Should().Be(B.Key);
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_late_listing_from_an_abandoned_redescribe_finishes_the_retry_whole_and_the_extra_Done_is_ignored()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B] };
        server.Start();
        var rig = await ConnectAsync(server, dumpWindow: TimeSpan.Zero);
        var announced = rig.Log.Discovered.Count;
        var abandoned = server.HoldNextListing();
        using var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await rig.Plugin.Invoking(p => p.RedescribeDeviceAsync(Device, new RedescribeOptions(), giveUp.Token).AsTask())
            .Should().ThrowAsync<OperationCanceledException>();

        server.Switches = [A, B, C];
        var retryListing = server.HoldNextListing();
        var retry = rig.Plugin.RedescribeDeviceAsync(Device, new RedescribeOptions(), default).AsTask();
        await TestWaits.WaitUntilAsync(() => server.ReceivedMessages.OfType<ListEntitiesRequest>().Count() == 3, "the retry to reach the node");
        abandoned.SetResult();
        var result = await retry;
        result.Should().BeOfType<RedescribeResult.Described>().Which.Devices.OfType<DiscoveredSwitchDevice>().Single()
            .Channels.Should().HaveCount(3, "any Done closes the listing, and the list it closes is whole");

        retryListing.SetResult();
        await server.PushSwitchStateAsync(A.Key, true);
        await rig.Log.WaitForStateAsync(Device, raw => ChannelsOn(raw, "switch.channels[0].isOn"));
        rig.Log.Discovered.Should().HaveCount(announced, "an extra Done is not a listing");
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_node_that_restarts_a_listing_sends_one_Done_and_later_redescribes_still_complete()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B], RestartsUnfinishedListing = true };
        server.Start();
        var rig = await ConnectAsync(server, redescribeTimeout: TimeSpan.FromSeconds(5));
        server.HoldNextListing();
        using var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await rig.Plugin.Invoking(p => p.RedescribeDeviceAsync(Device, new RedescribeOptions(), giveUp.Token).AsTask())
            .Should().ThrowAsync<OperationCanceledException>();

        server.Switches = [A, B, C];
        var retry = await rig.Plugin.RedescribeDeviceAsync(Device, new RedescribeOptions(), default);
        retry.Should().BeOfType<RedescribeResult.Described>().Which.Devices.OfType<DiscoveredSwitchDevice>().Single()
            .Channels.Should().HaveCount(3);

        var next = await rig.Plugin.RedescribeDeviceAsync(Device, new RedescribeOptions(), default);
        next.Should().BeOfType<RedescribeResult.Described>();
        await rig.Plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_switch_added_by_a_redescribe_reports_state_and_takes_commands()
    {
        await using var server = new MockESPHomeServer { Switches = [A, B] };
        server.Start();
        var rig = await ConnectAsync(server);
        server.Switches = [A, B, C];
        await rig.Plugin.RedescribeDeviceAsync(Device, new RedescribeOptions(), default);

        await server.PushSwitchStateAsync(C.Key, true);
        await rig.Log.WaitForStateAsync(Device, raw => ChannelsOn(raw, "switch.channels[2].isOn"));
        await rig.Plugin.SendDeviceCommandAsync(Device, Toggles((2, true)), default);

        await TestWaits.WaitUntilAsync(() => Sent(server).Any(), "the command to reach the node");
        Sent(server).Should().ContainSingle().Which.Key.Should().Be(C.Key);
        await rig.Plugin.StopAsync(default);
    }
}
