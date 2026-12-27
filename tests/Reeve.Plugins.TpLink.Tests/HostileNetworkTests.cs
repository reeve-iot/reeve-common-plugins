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

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task The_real_device_is_found_among_false_answers_in_any_order(bool falseKlapFirst, bool kasaFirst)
    {
        var (real, falseKlap, falseKasa) = (Rig.Simulate("p100"), Unproven(1), Rig.Simulate("hs100"));
        (falseKlapFirst ? real : falseKlap).AnswersAfter = (falseKlapFirst ? falseKlap : real).Answered;
        if (kasaFirst)
        {
            (falseKlapFirst ? falseKlap : real).AnswersAfter = falseKasa.Answered;
        }
        else
        {
            falseKasa.AnswersAfter = Task.WhenAll(real.Answered, falseKlap.Answered);
        }

        await using var rig = new Rig([falseKlap, real, falseKasa], broadcast: true);
        await rig.StartAsync();
        await rig.HasStateAsync();

        await rig.SendAsync(Rig.Socket(1, true));

        real.Face.On.Should().BeTrue();
        falseKasa.Face.On.Should().BeFalse();
        falseKasa.Log.Entries.Should().NotContain(entry => entry.Contains("set_"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_klap_login_nothing_is_read_from_or_sent_to_the_kasa_answer(bool hasAccount)
    {
        var (real, fake) = (Unproven(1), Rig.Simulate("hs100"));
        await using var rig = new Rig([real, fake], config =>
        {
            if (!hasAccount)
            {
                config.Remove(TpLinkConfig.EmailKey);
                config.Remove(TpLinkConfig.PasswordKey);
            }
        }, broadcast: true);
        await rig.StartAsync();

        var reason = hasAccount ? "rejected the TP-Link account" : "needs the e-mail and password";
        await Wait.Until(() => rig.Plugin.GetHealth().Message?.Contains(reason) == true, "the reason is named", rig.Describe);
        await AwaitSearchesAsync(rig, real, 2);
        await rig.Invoking(r => r.SendAsync(Rig.Socket(1, true))).Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{reason}*not sent*");

        fake.Face.On.Should().BeFalse();
        rig.StatesOf().Should().BeEmpty();
    }

    [Fact]
    public async Task A_kasa_device_under_a_false_klap_answer_is_offline_until_that_answer_has_stopped()
    {
        var (real, fake) = (Rig.Simulate("hs100"), Unproven(1));
        fake.PowerOff();
        await using var rig = new Rig([real, fake], broadcast: true);
        await rig.StartAsync();
        await rig.HasStateAsync();
        fake.PowerOn();

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await Wait.Until(() => rig.LastAvailability() == false, "the device is offline", rig.Describe);
        await AwaitSearchesAsync(rig, fake, 4);
        rig.Plugin.GetHealth().Message.Should().Contain("rejected the TP-Link account");
        await rig.Invoking(r => r.SendAsync(Rig.Socket(1, true))).Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
        real.Face.On.Should().BeFalse();
        fake.Log.Greetings.Should().Be(1);

        fake.PowerOff();
        real.Face.On = true;
        for (var search = 0; search < 4; search++)
        {
            var seen = real.Log.Entries.Count;
            await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
            await Wait.Until(() => real.Log.Entries.Count >= seen + 3, "another search reached the device", rig.Describe);
        }

        await Wait.Until(() => rig.Last<OutletDevice>().Channels[0].IsOn, "the device is served again", rig.Describe);
    }

    [Fact]
    public async Task A_false_answer_that_keeps_changing_its_port_gets_no_further_logins_and_a_real_one_is_tried_at_once()
    {
        var (real, fake) = (Rig.Simulate("p100"), Unproven(1));
        real.PowerOff();
        await using var rig = new Rig([fake, real], broadcast: true);
        await rig.StartAsync();
        await Wait.Until(() => fake.Log.Greetings == 1, "the false device was tried", rig.Describe);

        for (var change = 0; change < 4; change++)
        {
            fake.PowerOff();
            fake.PowerOn(onNewHttpPort: true);
            await AwaitSearchesAsync(rig, fake, 1);
        }

        fake.Log.Greetings.Should().Be(1);
        real.PowerOn();
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.HasStateAsync();
        real.Log.SignIns.Should().Be(1);
    }

    [Fact]
    public async Task Junk_that_hides_the_real_answer_leads_to_no_device_without_a_login()
    {
        await using var junk = new JunkSource(Loopback.Next(), perProbe: 60);
        var (real, fake) = (Rig.Simulate("p100"), Rig.Simulate("hs100"));
        real.AnswersAfter = junk.Sent;
        await using var rig = new Rig([real, fake], broadcast: true, maxSearchAnswers: 50, junkFrom: junk.Address);
        await rig.StartAsync();

        await Wait.Until(() => rig.Plugin.GetHealth().Message?.Contains("cut off after 50 answers") == true, "the incomplete search is named", rig.Describe);
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
        fake.Log.Entries.Should().OnlyContain(entry => entry.Contains("get_sysinfo"));
        await rig.Invoking(r => r.SendAsync(Rig.Socket(1, true))).Should().ThrowAsync<InvalidOperationException>().WithMessage("*not sent*");
        fake.Face.On.Should().BeFalse();
        rig.StatesOf().Should().BeEmpty();

        await junk.DisposeAsync();
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.HasStateAsync();
        await rig.SendAsync(Rig.Socket(1, true));
        real.Face.On.Should().BeTrue();
    }

    [Fact]
    public async Task An_incomplete_search_does_not_count_as_one_without_a_klap_answer()
    {
        await using var junk = new JunkSource(Loopback.Next(), perProbe: 60);
        junk.IsQuiet = true;
        var (claimed, kasa) = (Unproven(1), Rig.Simulate("hs100"));
        await using var rig = new Rig([claimed, kasa], broadcast: true, maxSearchAnswers: 50, junkFrom: junk.Address);
        await rig.StartAsync();
        await Wait.Until(() => claimed.Log.Greetings == 1, "the KLAP answer was tried", rig.Describe);
        claimed.PowerOff();
        junk.IsQuiet = false;

        for (var search = 0; search < 5; search++)
        {
            var seen = junk.Probes;
            await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
            await Wait.Until(() => junk.Probes >= seen + 3, "another search met the junk", rig.Describe);
        }

        rig.StatesOf().Should().BeEmpty();
    }

    [Fact]
    public async Task No_more_than_eight_new_addresses_are_tried_and_the_limit_is_named()
    {
        var first = Enumerable.Range(0, 7).Select(_ => Unproven(1)).ToList();
        var second = Enumerable.Range(0, 8).Select(_ => Unproven(1)).ToList();
        second.ForEach(device => device.PowerOff());
        await using var rig = new Rig([.. first, .. second], broadcast: true);
        await rig.StartAsync();
        await Wait.Until(() => first.Sum(device => device.Log.Greetings) == 7, "seven addresses were tried", rig.Describe);
        first.ForEach(device => device.PowerOff());
        second.ForEach(device => device.PowerOn());

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await Wait.Until(() => rig.Plugin.GetHealth().Message?.Contains("More than 8 addresses") == true, "the limit is named", rig.Describe);
        await AwaitSearchesAsync(rig, second[0], 2);
        second.Sum(device => device.Log.Greetings).Should().Be(1);
    }

    [Fact]
    public async Task More_klap_answers_than_can_be_tried_are_refused_and_named()
    {
        var crowd = Enumerable.Range(0, 9).Select(_ => Unproven(1)).ToList();
        crowd[0].AnswersAfter = Task.WhenAll(crowd.Skip(1).Select(device => device.Answered));
        await using var rig = new Rig(crowd, broadcast: true);
        await rig.StartAsync();

        await Wait.Until(() => rig.Plugin.GetHealth().Message?.Contains("More than 8 different answers") == true, "the crowd is named", rig.Describe);

        crowd.Sum(device => device.Log.Greetings).Should().Be(0);
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);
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
