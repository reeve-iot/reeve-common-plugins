using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.TpLink.Simulator;

namespace Reeve.Plugins.TpLink.Tests;

public sealed class CommandTests
{
    private static readonly Action<Dictionary<string, string>> AllowOldLogin = config => config[TpLinkConfig.OldTapoLoginKey] = "true";

    [Theory]
    [InlineData("hs100")]
    [InlineData("ep25-klap1")]
    [InlineData("p110")]
    [InlineData("p110-passthrough")]
    [InlineData("p100-passthrough2")]
    public async Task A_plug_switches_and_the_new_state_is_published_before_the_command_returns(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind, AllowOldLogin);

        await rig.SendAsync(Rig.Socket(1, true));
        rig.Device.Face.On.Should().BeTrue();
        rig.Last<OutletDevice>().Channels[0].IsOn.Should().BeTrue();

        await rig.SendAsync(Rig.Socket(1, false));
        rig.Device.Face.On.Should().BeFalse();
    }

    [Theory]
    [InlineData("hs300")]
    [InlineData("p300")]
    public async Task Only_the_named_sockets_of_a_strip_switch(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind);
        rig.Device.Face.Sockets[0].On = true;

        await rig.SendAsync(Rig.Socket(1, false), Rig.Socket(3, true));

        rig.Device.Face.Sockets.Take(3).Select(socket => socket.On).Should().Equal(false, false, true);
    }

    [Fact]
    public async Task A_wall_switch_switches()
    {
        await using var rig = await Rig.ServingAsync("hs200");

        await rig.SendAsync(DeviceCommandValue.Toggle("switch.channels[1].isOn", true));

        rig.Device.Face.On.Should().BeTrue();
    }

    [Theory]
    [InlineData("hs220")]
    [InlineData("s500d")]
    [InlineData("l510")]
    [InlineData("lb130")]
    public async Task Brightness_switches_the_light_on_and_is_clamped(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind);

        await rig.SendAsync(DeviceCommandValue.Number("light.brightness", 33));
        (rig.Device.Face.On, rig.Device.Face.Brightness).Should().Be((true, 33));

        await rig.SendAsync(DeviceCommandValue.Number("light.brightness", 0));
        rig.Device.Face.Brightness.Should().Be(1);
    }

    [Theory]
    [InlineData("lb130")]
    [InlineData("kl430")]
    [InlineData("l530")]
    public async Task Colour_and_white_replace_each_other(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind);

        await rig.SendAsync(DeviceCommandValue.Color("light.color", new ColorValue(0, 0, 255)));
        (rig.Device.Face.Hue, rig.Device.Face.Saturation, rig.Device.Face.Kelvin).Should().Be((240, 100, 0));
        rig.Last<LightDevice>().Color!.Blue.Should().Be(255);

        await rig.SendAsync(DeviceCommandValue.Number("light.colorTemperature", 3_000), DeviceCommandValue.Number("light.brightness", 80));
        (rig.Device.Face.Kelvin, rig.Device.Face.Brightness).Should().Be((3_000, 80));
        rig.Last<LightDevice>().ColorTemperature.Should().Be(3_000);
    }

    [Fact]
    public async Task Switching_off_ignores_the_shade_that_comes_with_it()
    {
        await using var rig = await Rig.ServingAsync("l530");
        rig.Device.Face.On = true;

        await rig.SendAsync(DeviceCommandValue.Toggle("light.isOn", false), DeviceCommandValue.Number("light.brightness", 10));

        (rig.Device.Face.On, rig.Device.Face.Brightness).Should().Be((false, 60));
    }

    public static TheoryData<string, DeviceCommandValue[]> CommandsNoDeviceTakes => new()
    {
        { "p300", [Rig.Socket(1, true), Rig.Socket(9, true)] },
        { "p300", [DeviceCommandValue.Toggle("switch.channels[1].isOn", true)] },
        { "l510", [DeviceCommandValue.Number("light.brightness", 20), DeviceCommandValue.Color("light.color", new ColorValue(1, 2, 3))] },
        { "l510", [DeviceCommandValue.Number("light.brightness", double.NaN)] },
        { "l530", [DeviceCommandValue.Number("light.colorTemperature", 3_000), DeviceCommandValue.Color("light.color", new ColorValue(1, 2, 3))] },
    };

    [Theory]
    [MemberData(nameof(CommandsNoDeviceTakes), DisableDiscoveryEnumeration = true)]
    public async Task A_command_with_one_unusable_value_sends_nothing(string kind, DeviceCommandValue[] values)
    {
        await using var rig = await Rig.ServingAsync(kind);

        var failure = await rig.Invoking(r => r.SendAsync(values)).Should().ThrowAsync<Exception>();

        (failure.Which is NotSupportedException or ArgumentException).Should().BeTrue();
        rig.Device.Log.Entries.Should().NotContain(entry => entry.Contains("set_"));
    }

    [Theory]
    [InlineData("hs100")]
    [InlineData("p100")]
    [InlineData("p300")]
    public async Task A_command_the_device_refuses_is_reported_as_not_carried_out(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind);
        rig.Device.Faults.RefusesCommands = true;

        await rig.Invoking(r => r.SendAsync(Rig.Socket(1, true)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*refused*not carried out*");
        await rig.NextStateAsync();
        rig.LastAvailability().Should().BeNull();
    }

    [Theory]
    [InlineData("hs100")]
    [InlineData("p100")]
    public async Task A_command_the_device_accepts_but_does_not_show_is_not_reported_as_done(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind);
        rig.Device.Faults.IgnoresCommands = true;

        await rig.Invoking(r => r.SendAsync(Rig.Socket(1, true)))
            .Should().ThrowAsync<TimeoutException>().WithMessage("*does not show*");
        rig.Last<OutletDevice>().Channels[0].IsOn.Should().BeFalse();
    }

    [Theory]
    [InlineData("ep25-klap2", 1)]
    [InlineData("ep25-klap2", 3)]
    [InlineData("p100", 1)]
    [InlineData("p100", 2)]
    [InlineData("p110-passthrough", 3)]
    public async Task A_session_that_ends_before_or_at_the_command_is_renewed_once_and_the_command_carried_out(string kind, int atRequest)
    {
        await using var rig = await Rig.ServingAsync(kind, AllowOldLogin, time => time with { Poll = TimeSpan.FromHours(1) });
        rig.Device.Faults.ExpireSession(atRequest);

        await rig.SendAsync(Rig.Socket(1, true));

        rig.Device.Face.On.Should().BeTrue();
        rig.Device.Log.SignIns.Should().Be(2);
    }

    [Fact]
    public async Task A_command_for_an_unknown_device_is_refused()
    {
        await using var rig = await Rig.ServingAsync("p100");
        await using var stranger = Rig.Simulate("p100", 99);

        await rig.Invoking(r => r.SendToAsync(stranger, Rig.Socket(1, true)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*not been found*");
    }

    [Fact]
    public async Task One_message_switches_all_kasa_sockets_that_go_the_same_way()
    {
        await using var rig = await Rig.ServingAsync("hs300");

        await rig.SendAsync(Rig.Socket(2, true), Rig.Socket(4, true));

        var sent = rig.Device.Log.Entries.Where(entry => entry.Contains("set_relay_state")).ToList();
        sent.Should().ContainSingle();
        JsonNode.Parse(sent[0])!["context"]!["child_ids"]!.AsArray().Should().HaveCount(2);
    }

    [Fact]
    public async Task A_command_the_device_shows_is_done_even_when_the_host_refuses_the_state()
    {
        var device = Rig.Simulate("p100");
        await using var rig = new Rig([device], refusable: true, time: time => time with { Poll = TimeSpan.FromHours(1) });
        await rig.StartAsync();
        await rig.HasStateAsync();
        rig.Refusing!.Events.RefusesStates = true;

        await rig.SendAsync(Rig.Socket(1, true));

        device.Face.On.Should().BeTrue();
        rig.Refusing.Events.RefusesStates = false;
        await Wait.Until(() => rig.Last<OutletDevice>().Channels[0].IsOn, "the next poll publishes the state", rig.Describe);
    }

    [Theory]
    [InlineData("p304m", 3)]
    [InlineData("hs300", 1)]
    public async Task Confirming_a_command_on_a_strip_reads_no_meters(string kind, int requestsPerRead)
    {
        await using var rig = await Rig.ServingAsync(kind, time: time => time with { Poll = TimeSpan.FromHours(1) });
        rig.Device.Faults.IgnoresCommands = true;
        var before = rig.Device.Log.Entries.Count;

        await rig.Invoking(r => r.SendAsync(Rig.Socket(1, true))).Should().ThrowAsync<TimeoutException>();

        const int readsOfTheCommand = 7;
        var ofTheCommand = rig.Device.Log.Entries.Skip(before).Take(readsOfTheCommand * requestsPerRead + 1).ToList();
        ofTheCommand.Should().HaveCount(readsOfTheCommand * requestsPerRead + 1).And.NotContain(entry => IsMeter(entry));
    }

    private static bool IsMeter(string entry) => entry.Contains("get_energy_usage") || entry.Contains("get_realtime");
}
