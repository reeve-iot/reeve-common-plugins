using System.Net;
using System.Text;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.TpLink.Simulator;

namespace Reeve.Plugins.TpLink.Tests;

public sealed class HostileNetworkTests
{
    private static readonly byte[] InvalidUtf8 = [0xFF, 0xFE];
    private static readonly byte[] LoneSurrogate = Encoding.ASCII.GetBytes("\\ud800");

    public static TheoryData<string, string, bool> UnreadableTexts => new()
    {
        { "p100", "P100", true },
        { "p100", "P100", false },
        { "p100", "SMART.TAPOPLUG", false },
        { "p100", "device_model", false },
        { "hs100", "HS100(EU)", true },
        { "hs100", "HS100(EU)", false },
        { "hs100", "IOT.SMARTPLUGSWITCH", false },
    };

    [Theory]
    [MemberData(nameof(UnreadableTexts))]
    public async Task One_unreadable_answer_costs_the_search_only_itself(string kind, string word, bool invalidBytes)
    {
        SimulatedDevice[] devices = [Rig.Simulate("p100", 1), Rig.Simulate("hs100", 2), Rig.Simulate(kind, 3)];
        devices[2].Faults.SpoiledText = (word, invalidBytes ? InvalidUtf8 : LoneSurrogate);
        await using var rig = new Rig(devices, broadcast: true);
        await rig.StartAsync();

        await rig.HasStateAsync(devices[0]);
        await rig.HasStateAsync(devices[1]);
    }

    [Theory]
    [InlineData("hs100", "HS100(EU)")]
    [InlineData("p100", "P100")]
    public async Task An_unreadable_description_refuses_the_command_as_not_sent(string kind, string word)
    {
        await using var rig = await Rig.ServingAsync(kind, time: time => time with { Poll = TimeSpan.FromHours(1) });
        rig.Device.Faults.SpoiledText = (word, LoneSurrogate);

        await rig.Invoking(r => r.SendAsync(Rig.Socket(1, true)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*not complete JSON*not sent*");
        rig.Device.Face.On.Should().BeFalse();
    }

    [Fact]
    public async Task When_two_answer_under_one_mac_the_one_with_a_login_is_used()
    {
        SimulatedDevice[] devices = [Rig.Simulate("p100"), Rig.Simulate("hs100")];
        await using var rig = new Rig(devices, broadcast: true);
        await rig.StartAsync();
        await rig.HasStateAsync();

        await rig.SendAsync(Rig.Socket(1, true));

        devices[0].Face.On.Should().BeTrue();
        devices[1].Face.On.Should().BeFalse();
    }

    [Theory]
    [InlineData("hs100")]
    [InlineData("p100-passthrough2")]
    public async Task A_device_served_over_klap_is_not_replaced_by_one_without_that_login(string impostor)
    {
        var (real, fake) = (Rig.Simulate("p100"), Rig.Simulate(impostor));
        fake.PowerOff();
        await using var rig = new Rig([real, fake], AllowOldLogin, broadcast: true);
        await rig.StartAsync();
        await rig.HasStateAsync();
        real.PowerOff();
        await Wait.Until(() => rig.LastAvailability() == false, "the device is offline", rig.Describe);
        fake.Face.On = true;
        fake.PowerOn();

        await Wait.Until(() => rig.Plugin.GetHealth().Message?.Contains("ignored") == true, "the impostor is named", rig.Describe);

        await AssertUntouchedAsync(rig, fake);
        real.PowerOn();
        await rig.NextStateAsync();
    }

    [Theory]
    [InlineData("hs100")]
    [InlineData("p100-passthrough2")]
    public async Task A_device_remembered_as_klap_is_not_replaced_after_a_restart(string impostor)
    {
        var real = Rig.Simulate("p100");
        await using var realOwned = real;
        var host = Rig.NewHost();
        await using (var before = new Rig([real], host: host, ownsDevices: false, broadcast: true))
        {
            await before.StartAsync();
            await Wait.Until(() => host.InMemoryObjectStorage.Keys.Count == 1, "the device is remembered");
        }

        real.PowerOff();
        var fake = Rig.Simulate(impostor);
        fake.Face.On = true;
        await using var rig = new Rig([fake], AllowOldLogin, host: host, broadcast: true);
        await rig.StartAsync();

        await Wait.Until(() => rig.Plugin.GetHealth().Message?.Contains("ignored") == true, "the impostor is named", rig.Describe);
        await AssertUntouchedAsync(rig, fake);
    }

    [Fact]
    public async Task An_impostor_that_was_served_first_gives_way_when_the_real_device_answers()
    {
        var (real, fake) = (Rig.Simulate("p100"), Rig.Simulate("hs100"));
        real.PowerOff();
        await using var rig = new Rig([real, fake], broadcast: true);
        await rig.StartAsync();
        await rig.HasStateAsync();
        fake.Face.On.Should().BeFalse();
        real.PowerOn();

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await Wait.Until(() => real.Log.SignIns == 1, "the real device is signed in to", rig.Describe);
        await rig.SendAsync(Rig.Socket(1, true));

        real.Face.On.Should().BeTrue();
        fake.Face.On.Should().BeFalse();
    }

    [Fact]
    public async Task A_false_klap_answer_neither_displaces_an_old_kasa_device_nor_is_asked_again_and_again()
    {
        var (real, fake) = (Rig.Simulate("hs100"), Unproven(1));
        await using var rig = new Rig([real, fake], broadcast: true);
        await rig.StartAsync();
        await rig.HasStateAsync();

        await rig.SendAsync(Rig.Socket(1, true));
        await AwaitSearchesAsync(rig, fake, 3);

        real.Face.On.Should().BeTrue();
        fake.Log.Greetings.Should().Be(1);
        rig.LastAvailability().Should().BeNull();
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        rig.Plugin.GetHealth().Message.Should().Contain("served without a login").And.Contain("rejected the TP-Link account");
    }

    [Fact]
    public async Task An_old_kasa_device_is_served_after_a_false_klap_answer_came_first()
    {
        var (real, fake) = (Rig.Simulate("hs100"), Unproven(1));
        real.PowerOff();
        await using var rig = new Rig([real, fake], broadcast: true);
        await rig.StartAsync();
        await Wait.Until(() => fake.Log.Greetings == 1, "the false device was tried", rig.Describe);
        real.PowerOn();

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await rig.HasStateAsync();
        fake.Log.Greetings.Should().BeLessThanOrEqualTo(2);
    }

    [Fact]
    public async Task A_failed_klap_login_never_leads_to_the_login_that_hands_out_the_password()
    {
        var (klap, passthrough) = (Unproven(1), Rig.Simulate("p100-passthrough2"));
        await using var rig = new Rig([klap, passthrough], AllowOldLogin, broadcast: true);
        await rig.StartAsync();
        await Wait.Until(() => klap.Log.Greetings >= 1, "the KLAP login was tried", rig.Describe);

        await AwaitSearchesAsync(rig, klap, 3);

        passthrough.Log.Greetings.Should().Be(0);
        rig.StatesOf().Should().BeEmpty();
    }

    [Fact]
    public async Task A_follower_that_takes_over_knows_what_the_holder_learned()
    {
        var peers = new SharedOwnership();
        var (real, fake) = (Rig.Simulate("p100"), Rig.Simulate("hs100"));
        await using var realOwned = real;
        await using var fakeOwned = fake;
        peers.TakeOverByAnotherHost(Rig.SourceOf(real));
        var follower = new Rig([fake], ownership: peers.ForReplica(), ownsDevices: false, broadcast: true);
        await using var followerOwned = follower;
        await follower.StartAsync();
        await Wait.Until(() => follower.Plugin.Workers.Count == 1, "the follower found the impostor", follower.Describe);

        await using (var holder = new Rig([real], host: Rig.HostSharingStorageWith(follower.Host), ownsDevices: false, broadcast: true))
        {
            await holder.StartAsync();
            await Wait.Until(() => follower.Host.InMemoryObjectStorage.Keys.Count == 1, "the holder remembers the device", holder.Describe);
        }

        real.PowerOff();
        fake.Face.On = true;
        peers.ReleaseByAnotherHost(Rig.SourceOf(real));

        await Wait.Until(() => follower.LastAvailability() == false, "the follower reports the device offline", follower.Describe);
        follower.StatesOf().Should().BeEmpty();
    }

    [Fact]
    public async Task Devices_that_never_prove_themselves_make_room_for_one_that_does()
    {
        var devices = Enumerable.Range(0, 9).Select(at => Unproven((byte)(at + 1))).ToList();
        await using var rig = new Rig(devices, broadcast: true, maxDevices: 3);
        await rig.StartAsync();
        await Wait.Until(() => rig.Plugin.Workers.Count == 3, "the places are taken", rig.Describe);

        var real = Rig.Simulate("p100", 100);
        devices.Add(real);

        await rig.HasStateAsync(real);
        await rig.NextStateAsync(real);
        await rig.NextStateAsync(real);
        rig.Plugin.Workers.Should().HaveCountLessThanOrEqualTo(3);
        rig.Plugin.Workers.Should().Contain(worker => worker.SourceId == Rig.SourceOf(real));
    }

    [Fact]
    public async Task A_full_list_is_named_and_served_devices_keep_their_places()
    {
        var devices = new List<SimulatedDevice> { Rig.Simulate("p100", 1), Rig.Simulate("hs100", 2) };
        await using var rig = new Rig(devices, broadcast: true, maxDevices: 2);
        await rig.StartAsync();
        await rig.HasStateAsync(devices[0]);
        await rig.HasStateAsync(devices[1]);
        devices.Add(Rig.Simulate("p100", 3));

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await Wait.Until(() => rig.Plugin.GetHealth().Message?.Contains("All 2 places") == true, "the full list is named", rig.Describe);
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        rig.StatesOf(devices[2]).Should().BeEmpty();
        await rig.NextStateAsync(devices[0]);
        await rig.NextStateAsync(devices[1]);
    }

    private static void AllowOldLogin(Dictionary<string, string> config) => config[TpLinkConfig.OldTapoLoginKey] = "true";

    private static async Task AwaitSearchesAsync(Rig rig, SimulatedDevice device, int count)
    {
        for (var search = 0; search < count; search++)
        {
            var seen = device.Searches;
            await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
            await Wait.Until(() => device.Searches >= seen + 3, "another search reached the device", rig.Describe);
        }
    }

    private static SimulatedDevice Unproven(byte mac)
    {
        var device = Rig.Simulate("p100", mac);
        device.Account = new Account("someone.else@example.com", "other");
        return device;
    }

    private static async Task AssertUntouchedAsync(Rig rig, SimulatedDevice fake)
    {
        await rig.Invoking(r => r.SendAsync(Rig.Socket(1, false))).Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
        fake.Face.On.Should().BeTrue();
        fake.Log.SignIns.Should().Be(0);
        rig.StatesOf().Cast<OutletDevice>().Should().OnlyContain(state => !state.Channels[0].IsOn);
    }
}
