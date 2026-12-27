using System.Text;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.TpLink.Simulator;

namespace Reeve.Plugins.TpLink.Tests;

public sealed class FailureTests
{
    private static readonly Action<Dictionary<string, string>> AllowOldLogin = config => config[TpLinkConfig.OldTapoLoginKey] = "true";

    [Theory]
    [InlineData("ep25-klap1", 0)]
    [InlineData("p100", 0)]
    [InlineData("p110-passthrough", 1)]
    [InlineData("p100-passthrough2", 1)]
    public async Task A_wrong_password_is_named_and_not_tried_again(string kind, int refusedSignIns)
    {
        var clock = new ParkingTime(Rig.Quick.UnusableRetry);
        await using var rig = new Rig([Rig.Simulate(kind)], config =>
        {
            AllowOldLogin(config);
            config[TpLinkConfig.PasswordKey] = "hunter2-secret";
        }, clock: clock);
        await rig.StartAsync();

        await clock.WhenParkedAsync();

        await Wait.Until(() => rig.Plugin.GetHealth().Message?.Contains("rejected the TP-Link account") == true, "the rejection is named", rig.Describe);
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        rig.Device.Log.Greetings.Should().Be(1);
        await rig.Invoking(r => r.SendAsync(Rig.Socket(1, true)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*rejected the TP-Link account*not sent*");
        rig.Device.Log.SignIns.Should().Be(0);
        rig.Device.Log.RefusedSignIns.Should().Be(refusedSignIns);
        rig.Describe().Should().NotContain("hunter2").And.NotContain(Account.Example.Email);
    }

    [Theory]
    [InlineData("hs100")]
    [InlineData("p100")]
    [InlineData("p110-passthrough")]
    public async Task Nothing_the_plugin_reports_carries_the_account(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind, AllowOldLogin);
        rig.Device.PowerOff();
        await Wait.Until(() => rig.LastAvailability() == false, "the device is offline", rig.Describe);

        var diagnostics = string.Join(' ', (await rig.Plugin.CollectAsync(CancellationToken.None)).Select(entry => $"{entry.Key}={entry.Value}"));
        var stored = string.Join(' ', rig.Host.InMemoryObjectStorage.Keys.Select(key => Encoding.UTF8.GetString(rig.Host.InMemoryObjectStorage.GetRaw(key)!)));

        (rig.Describe() + diagnostics + stored).Should().NotContain(Account.Example.Password).And.NotContain(Account.Example.Email);
    }

    [Fact]
    public async Task The_old_tapo_login_is_not_used_unless_allowed()
    {
        var clock = new ParkingTime(Rig.Quick.UnusableRetry);
        await using var rig = new Rig([Rig.Simulate("p110-passthrough")], clock: clock);
        await rig.StartAsync();

        await clock.WhenParkedAsync();

        await Wait.Until(() => rig.Plugin.GetHealth().Message?.Contains("Allow the old Tapo login") == true, "the reason is named", rig.Describe);
        (rig.Device.Log.SignIns + rig.Device.Log.RefusedSignIns).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_device_with_third_party_compatibility_off_says_what_to_do(bool announcesTheNewProtocol)
    {
        var clock = new ParkingTime(Rig.Quick.UnusableRetry);
        var device = Rig.Simulate("p100");
        device.Faults.NeedsThirdPartyCompatibility = true;
        device.AnnouncedEncryption = announcesTheNewProtocol ? "TPAP" : null;
        await using var rig = new Rig([device], clock: clock);
        await rig.StartAsync();

        await clock.WhenParkedAsync();

        await Wait.Until(() => rig.Plugin.GetHealth().Message?.Contains("Third-Party Compatibility") == true, "the reason is named", rig.Describe);
    }

    [Fact]
    public async Task A_device_that_needs_an_account_says_so_and_an_old_one_works_without()
    {
        SimulatedDevice[] devices = [Rig.Simulate("hs100", 1), Rig.Simulate("p100", 2)];
        await using var rig = new Rig(devices, config =>
        {
            config.Remove(TpLinkConfig.EmailKey);
            config.Remove(TpLinkConfig.PasswordKey);
        });
        await rig.StartAsync();

        await rig.HasStateAsync(devices[0]);
        await Wait.Until(() => rig.Plugin.GetHealth().Message?.Contains("needs the e-mail and password") == true, "the missing account is named", rig.Describe);
    }

    [Theory]
    [InlineData("hs100")]
    [InlineData("ep25-klap2")]
    [InlineData("p100")]
    [InlineData("p110-passthrough")]
    public async Task A_device_that_goes_away_is_offline_and_comes_back(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind, AllowOldLogin);

        rig.Device.PowerOff();
        await Wait.Until(() => rig.LastAvailability() == false, "the device is offline", rig.Describe);
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        rig.Device.Face.On = true;
        rig.Device.PowerOn();

        await Wait.Until(() => rig.Last<OutletDevice>().Channels[0].IsOn, "the device is back", rig.Describe);
        await Wait.Until(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Healthy, "the plugin is healthy", rig.Describe);
    }

    [Fact]
    public async Task A_device_at_a_new_address_is_found_again()
    {
        await using var rig = new Rig([Rig.Simulate("p110")], broadcast: true);
        await rig.StartAsync();
        await rig.HasStateAsync();
        var before = rig.Device.DiscoveryEndPoint.Address;

        rig.Device.PowerOff();
        await Wait.Until(() => rig.LastAvailability() == false, "the device is offline", rig.Describe);
        rig.Device.Face.On = true;
        rig.Device.PowerOn(Loopback.Next());

        await Wait.Until(() => rig.Last<OutletDevice>().Channels[0].IsOn, "the device is found at the new address", rig.Describe);
        rig.Device.DiscoveryEndPoint.Address.Should().NotBe(before);
        rig.Plugin.Workers.Should().ContainSingle();
    }

    [Fact]
    public async Task An_answer_from_elsewhere_does_not_move_a_device_that_is_being_served()
    {
        SimulatedDevice[] devices = [Rig.Simulate("p100"), Rig.Simulate("hs100")];
        devices[1].PowerOff();
        await using var rig = new Rig(devices, broadcast: true);
        await rig.StartAsync();
        await rig.HasStateAsync();
        devices[1].PowerOn();

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await Wait.Until(() => devices[1].Log.Entries.Count >= 3, "a search reached the other device", rig.Describe);
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await Wait.Until(() => devices[1].Log.Entries.Count >= 6, "a second search reached it", rig.Describe);
        await rig.SendAsync(Rig.Socket(1, true));

        devices[0].Face.On.Should().BeTrue();
        devices[1].Face.On.Should().BeFalse();
    }

    [Fact]
    public async Task Another_device_that_takes_over_the_address_gets_neither_the_state_nor_the_command()
    {
        var first = Rig.Simulate("p100", 1);
        await using var rig = new Rig([first], time: time => time with { Poll = TimeSpan.FromHours(1) });
        await rig.StartAsync();
        await rig.HasStateAsync();
        var address = first.DiscoveryEndPoint.Address;
        first.PowerOff();
        await using var second = Showcase.Create("p100", address, new Ports(9999, 20002, first.HttpPort), 2);

        await rig.Invoking(r => r.SendAsync(Rig.Socket(1, true)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");

        await Wait.Until(() => rig.LastAvailability() == false, "the first device is offline", rig.Describe);
        await Wait.Until(() => rig.StatesOf(second).Count > 0, "the second device is served as itself", rig.Describe);
        rig.Log.Lines.Should().Contain(line => line.Contains("Another device answers"));
        second.Face.On.Should().BeFalse();
    }

    [Theory]
    [InlineData("hs100")]
    [InlineData("p100")]
    [InlineData("p110-passthrough")]
    public async Task One_damaged_answer_publishes_nothing_and_takes_nothing_offline(string kind)
    {
        await using var rig = await Rig.ServingAsync(kind, AllowOldLogin);

        rig.Device.Faults.DamageReplies(1);

        await Wait.Until(() => rig.Log.Lines.Any(line => line.Contains("Next attempt")), "the damage is noticed", rig.Describe);
        await rig.NextStateAsync();
        rig.LastAvailability().Should().BeNull();
        rig.StatesOf().Should().OnlyContain(state => state is OutletDevice && !((OutletDevice)state).Channels[0].IsOn);
    }

    [Fact]
    public async Task An_answer_with_a_foreign_signature_is_not_believed()
    {
        await using var rig = await Rig.ServingAsync("p100");
        rig.Device.Faults.SignRepliesWrongly(int.MaxValue);
        rig.Device.Face.On = true;

        await Wait.Until(() => rig.LastAvailability() == false, "the device is offline", rig.Describe);

        rig.StatesOf().Cast<OutletDevice>().Should().OnlyContain(state => !state.Channels[0].IsOn);
        rig.Plugin.GetHealth().Message.Should().Contain("signature");
    }

    [Theory]
    [InlineData("p100")]
    [InlineData("p110-passthrough")]
    public async Task A_device_that_ends_every_session_is_signed_in_to_once_per_attempt(string kind)
    {
        var clock = new ParkingTime(TimeSpan.FromMinutes(2));
        var device = Rig.Simulate(kind);
        device.Faults.RejectsEverySession = true;
        await using var rig = new Rig([device], AllowOldLogin, clock: clock, time: time => time with { FirstRetry = TimeSpan.FromMinutes(2), LongestRetry = TimeSpan.FromMinutes(2), Poll = TimeSpan.FromMinutes(2) });
        await rig.StartAsync();

        await clock.WhenParkedAsync();

        device.Log.SignIns.Should().Be(1);
    }

    [Fact]
    public async Task A_device_that_hangs_does_not_hold_up_the_others()
    {
        SimulatedDevice[] devices = [Rig.Simulate("p100", 1), Rig.Simulate("hs100", 2)];
        await using var rig = new Rig(devices, time: time => time with { Request = TimeSpan.FromMinutes(5) });
        await rig.StartAsync();
        await rig.HasStateAsync(devices[0]);
        await rig.HasStateAsync(devices[1]);

        devices[0].Faults.Hangs = true;
        await rig.NextStateAsync(devices[1]);
        await rig.SendToAsync(devices[1], Rig.Socket(1, true));

        devices[1].Face.On.Should().BeTrue();
    }

    [Fact]
    public async Task A_device_that_is_off_at_the_start_is_reported_offline_when_it_was_served_before()
    {
        var device = Rig.Simulate("p100");
        var host = Rig.NewHost();
        await using (var before = new Rig([device], host: host, ownsDevices: false))
        {
            await before.StartAsync();
            await before.HasStateAsync();
            await Wait.Until(() => host.InMemoryObjectStorage.Keys.Count == 1, "the device is remembered");
        }

        device.PowerOff();
        host.DeviceEventSink.Reset();
        await using var after = new Rig([device], host: host);
        await after.StartAsync();

        await Wait.Until(() => after.LastAvailability() == false, "the device is offline", after.Describe);
        after.StatesOf().Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_unseen_for_a_month_is_forgotten()
    {
        var device = Rig.Simulate("p100");
        var host = Rig.NewHost();
        await using (var before = new Rig([device], host: host, ownsDevices: false))
        {
            await before.StartAsync();
            await Wait.Until(() => host.InMemoryObjectStorage.Keys.Count == 1, "the device is remembered");
        }

        device.PowerOff();
        await using var after = new Rig([device], host: host, clock: new ShiftedTime(DeviceMemory.Forget + TimeSpan.FromHours(1)));
        await after.StartAsync();

        await Wait.Until(() => host.InMemoryObjectStorage.Keys.Count == 0, "the device is forgotten", after.Describe);
        after.Plugin.Workers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_listed_address_without_a_device_is_named()
    {
        var device = Rig.Simulate("hs100");
        device.PowerOff();
        await using var rig = new Rig([device]);
        await rig.StartAsync();

        await Wait.Until(() => rig.Plugin.GetHealth().Message?.Contains("no TP-Link device answered") == true, "the silent address is named", rig.Describe);
    }

    [Fact]
    public async Task Stopping_ends_a_request_that_is_under_way_and_refuses_later_commands()
    {
        await using var rig = await Rig.ServingAsync("p100", time: time => time with { Request = TimeSpan.FromMinutes(5) });
        rig.Device.Faults.Hangs = true;
        var command = rig.SendAsync(Rig.Socket(1, true));

        await rig.Plugin.StopAsync(CancellationToken.None);

        await command.Awaiting(task => task).Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
        await rig.Invoking(r => r.SendAsync(Rig.Socket(1, true))).Should().ThrowAsync<InvalidOperationException>().WithMessage("*stopped*");
    }
}
