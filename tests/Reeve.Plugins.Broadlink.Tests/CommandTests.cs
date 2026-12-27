using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.Broadlink.Simulator;

namespace Reeve.Plugins.Broadlink.Tests;

public sealed class CommandTests
{
    [Theory]
    [InlineData("sp2")]
    [InlineData("sp2s")]
    [InlineData("sp3s")]
    public async Task Switching_a_plug_reaches_the_device_and_the_new_state_is_published(string kind)
    {
        await using var rig = await (await Rig.StartAsync(kind)).ConnectedAsync();

        await rig.SwitchAsync(1, false);

        rig.Behaviour<PlugBehaviour>().On.Should().BeFalse();
        await Wait.Until(() => rig.LastState is OutletDevice { Channels: [{ IsOn: false }] }, "the plug reads off");
    }

    [Fact]
    public async Task Switching_an_sp3_leaves_its_night_light_alone()
    {
        await using var rig = await (await Rig.StartAsync("sp3")).ConnectedAsync();

        await rig.SwitchAsync(1, true);

        var plug = rig.Behaviour<PlugBehaviour>();
        plug.On.Should().BeTrue();
        plug.NightLight.Should().BeTrue();
    }

    [Theory]
    [InlineData("sp4", false, """{"pwr":0}""")]
    [InlineData("sp4b", true, """{"pwr":1}""")]
    public async Task Switching_an_sp4_writes_only_the_power_member(string kind, bool on, string written)
    {
        await using var rig = await (await Rig.StartAsync(kind)).ConnectedAsync();

        await rig.SwitchAsync(1, on);

        rig.Behaviour<JsonPlugBehaviour>().Written.Should().Equal(written);
        await Wait.Until(() => rig.LastState is OutletDevice { Channels: [var socket] } && socket.IsOn == on, "the plug reads back");
    }

    [Fact]
    public async Task Switching_the_second_bg1_socket_leaves_the_first_alone()
    {
        await using var rig = await (await Rig.StartAsync("bg1")).ConnectedAsync();

        await rig.SwitchAsync(2, true);

        var state = rig.Behaviour<JsonPlugBehaviour>().State;
        ((int)state["pwr1"]!, (int)state["pwr2"]!).Should().Be((1, 1));
    }

    [Theory]
    [InlineData("mp1")]
    [InlineData("mp1s")]
    public async Task Switching_one_socket_of_a_strip_leaves_the_others_alone(string kind)
    {
        await using var rig = await (await Rig.StartAsync(kind)).ConnectedAsync();
        var strip = rig.Behaviour<StripBehaviour>();
        var before = strip.Sockets;

        await rig.SwitchAsync(3, (before & 0b0100) == 0);

        strip.Sockets.Should().Be(before ^ 0b0100);
    }

    [Fact]
    public async Task Several_sockets_in_one_command_are_all_switched()
    {
        await using var rig = await (await Rig.StartAsync("mp1")).ConnectedAsync();

        await rig.Plugin.SendDeviceCommandAsync(
            rig.SourceId,
            new DeviceCommand(DeviceType.Outlet,
            [
                DeviceCommandValue.Toggle("outlet.channels[1].isOn", false),
                DeviceCommandValue.Toggle("outlet.channels[4].isOn", true),
            ]),
            CancellationToken.None);

        rig.Behaviour<StripBehaviour>().Sockets.Should().Be(0b1100);
    }

    [Fact]
    public async Task A_command_that_names_a_missing_socket_switches_nothing()
    {
        await using var rig = await (await Rig.StartAsync("mp1")).ConnectedAsync();

        var act = () => rig.Plugin.SendDeviceCommandAsync(
            rig.SourceId,
            new DeviceCommand(DeviceType.Outlet,
            [
                DeviceCommandValue.Toggle("outlet.channels[1].isOn", false),
                DeviceCommandValue.Toggle("outlet.channels[5].isOn", true),
            ]),
            CancellationToken.None);

        (await act.Should().ThrowAsync<NotSupportedException>()).WithMessage("*no socket 5*");
        rig.Behaviour<StripBehaviour>().Switched.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_for_another_capability_is_refused()
    {
        await using var rig = await (await Rig.StartAsync("sp2")).ConnectedAsync();

        var act = () => rig.Plugin.SendDeviceCommandAsync(
            rig.SourceId, DeviceCommand.Single(DeviceType.Outlet, DeviceCommandValue.Toggle("backlight", true)), CancellationToken.None);

        (await act.Should().ThrowAsync<NotSupportedException>()).WithMessage("*backlight*");
    }

    [Fact]
    public async Task A_sensor_refuses_to_be_switched()
    {
        await using var rig = await (await Rig.StartAsync("a1")).ConnectedAsync();

        var act = () => rig.SwitchAsync(1, true);

        (await act.Should().ThrowAsync<NotSupportedException>()).WithMessage("*no sockets*");
    }

    [Fact]
    public async Task A_plug_refuses_to_send_a_code()
    {
        await using var rig = await (await Rig.StartAsync("sp2")).ConnectedAsync();

        var act = () => rig.WriteAsync("broadlink.send_code", "JgAMAAABKJMTEhM3EwANBQ==");

        await act.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task A_command_for_a_device_that_no_longer_answers_at_the_address_is_refused()
    {
        await using var rig = await (await Rig.StartAsync("sp2")).ConnectedAsync();

        var act = () => rig.Plugin.SendDeviceCommandAsync(
            "broadlink-34ea340000ff",
            DeviceCommand.Single(DeviceType.Outlet, DeviceCommandValue.Toggle("outlet.channels[1].isOn", false)),
            CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*nothing was sent*");
        rig.Behaviour<PlugBehaviour>().Switched.Should().BeEmpty();
    }

    [Fact]
    public async Task A_code_for_a_remote_that_no_longer_answers_at_the_address_is_not_transmitted()
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();

        var act = () => rig.Plugin.SendDeviceCommandAsync(
            "broadlink-34ea340000ff", "broadlink.send_code", """{"broadlink.send_code":"JgAMAAABKJMTEhM3EwANBQ=="}""",
            CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*nothing was sent*");
        rig.Behaviour<RemoteBehaviour>().Transmitted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_without_a_value_is_refused_instead_of_reported_as_sent()
    {
        await using var rig = await (await Rig.StartAsync("sp2")).ConnectedAsync();

        var act = () => rig.Plugin.SendDeviceCommandAsync(
            rig.SourceId, new DeviceCommand(DeviceType.Outlet, []), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_command_that_fails_halfway_says_how_many_sockets_had_switched()
    {
        await using var rig = await (await Rig.StartAsync(
            "mp1", simulated => ((StripBehaviour)simulated.Behaviour).SwitchesBeforeRefusal = 1,
            plugin => plugin.PollIntervalOverride = TimeSpan.FromHours(1))).ConnectedAsync();

        var act = () => rig.Plugin.SendDeviceCommandAsync(
            rig.SourceId,
            new DeviceCommand(DeviceType.Outlet,
            [
                DeviceCommandValue.Toggle("outlet.channels[1].isOn", false),
                DeviceCommandValue.Toggle("outlet.channels[4].isOn", true),
            ]),
            CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*1 of 2 sockets had already switched*");
        await Wait.Until(() => rig.LastState is OutletDevice { Channels: [{ IsOn: false }, ..] }, "the switched socket is published");
    }
}
