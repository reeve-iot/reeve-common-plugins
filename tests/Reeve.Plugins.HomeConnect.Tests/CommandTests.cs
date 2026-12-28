using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect.Tests;

public sealed class CommandTests
{
    private const string Command = "appliance.command";
    private const string Mode = "appliance.mode";

    private static (string Method, string Path) Of(SimulatedRequest request, string applianceId)
        => (request.Method, request.Path[(request.Path.IndexOf(applianceId, StringComparison.Ordinal) + applianceId.Length)..]);

    [Fact]
    public async Task Choosing_starting_pausing_resuming_and_stopping_a_program_send_what_Home_Connect_expects()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        var id = rig.Id("Washer");

        await rig.SendAsync(id, DeviceType.Appliance, DeviceCommandValue.OpenEnum(Mode, "wool"));
        await Awaiting.Eventually(
            () => rig.Latest<ApplianceDevice>(id)!.Property("BSH.Common.Root.SelectedProgram") == "wool", "the selection");
        foreach (var verb in new[] { "start", "pause", "resume", "stop" })
        {
            await rig.SendAsync(id, DeviceType.Appliance, DeviceCommandValue.Enum(Command, verb));
        }

        rig.Simulator.Writes.Select(write => Of(write, id)).Should().Equal(
            ("PUT", "/programs/selected"), ("PUT", "/programs/active"),
            ("PUT", "/commands/BSH.Common.Command.PauseProgram"), ("PUT", "/commands/BSH.Common.Command.ResumeProgram"),
            ("DELETE", "/programs/active"));
        rig.Simulator.Writes.Take(2).Select(write => write.Body).Should()
            .OnlyContain(body => body == """{"data":{"key":"LaundryCare.Washer.Program.Wool"}}""");
    }

    [Fact]
    public async Task A_program_sent_together_with_the_start_is_started_and_not_selected()
    {
        await using var rig = await Rig.StartAsync(["Dishwasher"]);
        var id = rig.Id("Dishwasher");

        await rig.SendAsync(id, DeviceType.Appliance, DeviceCommandValue.OpenEnum(Mode, "eco_50"), DeviceCommandValue.Enum(Command, "start"));

        rig.Simulator.Writes.Should().ContainSingle().Which.Should().Match<SimulatedRequest>(write =>
            write.Path.EndsWith("/programs/active") && write.Body.Contains("Dishcare.Dishwasher.Program.Eco50"));
    }

    [Fact]
    public async Task A_start_the_appliance_does_not_allow_costs_no_request()
    {
        await using var rig = await Rig.StartAsync(
            ["Dishwasher"], rig => rig.Simulator.SetStatus("Dishwasher", "BSH.Common.Status.RemoteControlStartAllowed", false));

        var start = () => rig.SendAsync(rig.Id("Dishwasher"), DeviceType.Appliance, DeviceCommandValue.Enum(Command, "start"));

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Remote start is not allowed*Nothing was sent*");
        rig.Simulator.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_program_that_is_not_available_now_is_neither_offered_nor_started()
    {
        await using var rig = await Rig.StartAsync(["Washer"], rig =>
            rig.Simulator.Programs[rig.Id("Washer")]["programs"]!.AsArray().OfType<JsonObject>()
                .Single(program => ((string)program["key"]!).EndsWith(".Wool", StringComparison.Ordinal))["constraints"]
                = new JsonObject { ["available"] = false, ["execution"] = "selectandstart" });
        var id = rig.Id("Washer");
        rig.Declared<DiscoveredApplianceDevice>(id).Mode!.AllowedValues.Should().NotContain("wool").And.NotBeEmpty();

        var start = () => rig.Plugin.SendDeviceCommandAsync(
            id, "startProgram", """{"startProgram":"LaundryCare.Washer.Program.Wool"}""", CancellationToken.None);

        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*started now*");
        rig.Simulator.Writes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_command_with_one_refused_value_sends_nothing()
    {
        await using var rig = await Rig.StartAsync(["Dishwasher"]);

        var send = () => rig.SendAsync(rig.Id("Dishwasher"), DeviceType.Appliance,
            DeviceCommandValue.Toggle("appliance.isOn", false), DeviceCommandValue.OpenEnum(Mode, "boil"));

        await send.Should().ThrowAsync<InvalidOperationException>();
        rig.Simulator.Writes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("BSH.Common.EnumType.PowerState.Off")]
    [InlineData("BSH.Common.EnumType.PowerState.Standby")]
    public async Task Switching_off_uses_the_state_the_appliance_offers(string off)
    {
        await using var rig = await Rig.StartAsync(["Oven"], rig => rig.Simulator.SettingDetails["BSH.Common.Setting.PowerState"] = new()
        {
            ["key"] = "BSH.Common.Setting.PowerState", ["value"] = "BSH.Common.EnumType.PowerState.On",
            ["constraints"] = new JsonObject { ["allowedvalues"] = new JsonArray("BSH.Common.EnumType.PowerState.On", off) },
        });
        var id = rig.Id("Oven");

        await rig.SendAsync(id, DeviceType.Appliance, DeviceCommandValue.Toggle("appliance.isOn", false));

        rig.Simulator.Writes.Should().ContainSingle().Which.Body.Should().Contain(off);
        await Awaiting.Eventually(() => rig.Latest<ApplianceDevice>(id)!.IsOn == false, "the oven to be off");
    }

    [Fact]
    public async Task An_ambient_colour_turns_the_custom_colour_on_and_keeps_the_asked_brightness()
    {
        await using var rig = await Rig.StartAsync(["Dishwasher"]);
        var id = rig.Id("Dishwasher");

        await rig.SendAsync($"{id}:light:ambient", DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true),
            DeviceCommandValue.Color("light.color", new ColorValue(255, 0, 128)), DeviceCommandValue.Number("light.brightness", 50));

        rig.Simulator.Writes.Select(write => JsonNode.Parse(write.Body)!["data"]!.ToJsonString()).Should().Equal(
            """{"key":"BSH.Common.Setting.AmbientLightEnabled","value":true}""",
            """{"key":"BSH.Common.Setting.AmbientLightColor","value":"BSH.Common.EnumType.AmbientLightColor.CustomColor"}""",
            """{"key":"BSH.Common.Setting.AmbientLightCustomColor","value":"#800040"}""");
    }

    [Fact]
    public async Task The_raw_commands_reach_options_settings_and_the_door()
    {
        await using var rig = await Rig.StartAsync(["Oven"]);
        var id = rig.Id("Oven");
        Task Send(string name, string payload) => rig.Plugin.SendDeviceCommandAsync(id, name, payload, CancellationToken.None);

        await Send("startProgram", """
            {"startProgram":{"program":"heating_mode_hot_air","options":[{"key":"Cooking.Oven.Option.SetpointTemperature","value":180}]}}
            """);
        await Send("setOption", """{"setOption":{"key":"BSH.Common.Option.Duration","value":600}}""");
        await Send("setSetting", """{"setSetting":{"key":"BSH.Common.Setting.AlarmClock","value":60}}""");
        await Send("runCommand", """{"runCommand":{"key":"BSH.Common.Command.OpenDoor"}}""");

        rig.Simulator.Writes.Select(write => Of(write, id).Path).Should().Equal(
            "/programs/active", "/programs/active/options/BSH.Common.Option.Duration",
            "/settings/BSH.Common.Setting.AlarmClock", "/commands/BSH.Common.Command.OpenDoor");
        rig.Simulator.Writes.First().Body.Should().Contain("\"value\":180");
    }

    [Theory]
    [InlineData("setSetting", """{"setSetting":{"key":"../../status","value":1}}""")]
    [InlineData("setSetting", """{"setSetting":{"key":"BSH.Common.Setting.AlarmClock","value":{"a":1}}}""")]
    [InlineData("setSetting", """{"key":"BSH.Common.Setting.AlarmClock","value":60}""")]
    [InlineData("setSetting", """{"setSetting":"BSH.Common.Setting.AlarmClock"}""")]
    [InlineData("setOption", """{"setOption":"600"}""")]
    [InlineData("setOption", """{"setOption":600}""")]
    [InlineData("startProgram", """{"startProgram":"{program"}""")]
    [InlineData("setOption", "not json")]
    [InlineData("composite", """{"setOption":"600","runCommand":"x"}""")]
    [InlineData("selfDestruct", "{}")]
    public async Task A_malformed_raw_command_is_refused_before_anything_is_sent(string name, string payload)
    {
        await using var rig = await Rig.StartAsync(["Oven"]);

        var send = () => rig.Plugin.SendDeviceCommandAsync(rig.Id("Oven"), name, payload, CancellationToken.None);

        await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Nothing was sent*");
        rig.Simulator.Writes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("startProgram", "heating_mode_hot_air", "/programs/active", "Cooking.Oven.Program.HeatingMode.HotAir")]
    [InlineData("selectProgram", "heating_mode_hot_air", "/programs/selected", "Cooking.Oven.Program.HeatingMode.HotAir")]
    [InlineData("runCommand", "BSH.Common.Command.OpenDoor", "/commands/BSH.Common.Command.OpenDoor", "true")]
    [InlineData("startProgram", """ {"program":"heating_mode_hot_air"}""", "/programs/active", "Cooking.Oven.Program.HeatingMode.HotAir")]
    [InlineData("setOption", """{"key":"BSH.Common.Option.Duration","value":600}""", "/options/BSH.Common.Option.Duration", "600")]
    [InlineData("setSetting", """{"key":"BSH.Common.Setting.AlarmClock","value":60}""", "/settings/BSH.Common.Setting.AlarmClock", "60")]
    public async Task A_raw_command_sent_as_text_reaches_Home_Connect(string name, string text, string path, string sent)
    {
        await using var rig = await Rig.StartAsync(["Oven"]);
        var id = rig.Id("Oven");

        await rig.Plugin.SendDeviceCommandAsync(
            id, name, new JsonObject { [name] = text }.ToJsonString(), CancellationToken.None);

        var write = rig.Simulator.Writes.Should().ContainSingle().Which;
        Of(write, id).Path.Should().EndWith(path);
        write.Body.Should().Contain(sent);
    }

    [Theory]
    [InlineData("Oven", "startProgram,selectProgram,setOption,setSetting,runCommand")]
    [InlineData("AirConditioner", "startProgram,selectProgram,setOption,setSetting,runCommand")]
    [InlineData("FridgeFreezer", "setSetting,runCommand")]
    public async Task The_raw_commands_an_appliance_takes_are_the_ones_it_declares_and_publishes(string type, string commands)
    {
        await using var rig = await Rig.StartAsync([type]);
        var id = rig.Id(type);
        var expected = commands.Split(',');

        var declared = rig.Declared<TypedDiscoveredDevice>(id).UnmappedProperties!.Where(p => p.IsControllable).Select(p => p.Key);
        var published = rig.Latest<CanonicalDevice>(id)!.UnmappedProperties!.Where(p => p.Writable).Select(p => p.Key);

        declared.Should().BeEquivalentTo(expected);
        published.Should().BeEquivalentTo(expected);
        foreach (var name in new[] { "startProgram", "selectProgram", "setOption", "setSetting", "runCommand" })
        {
            var send = () => rig.Plugin.SendDeviceCommandAsync(id, name, "{}", CancellationToken.None);
            await send.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage(expected.Contains(name) ? "*with a text or an object*Nothing was sent*" : "*is not a command of*Nothing was sent*");
        }

        rig.Events.Discovered.OfType<TypedDiscoveredDevice>().Where(device => device.SourceId != id)
            .SelectMany(device => device.UnmappedProperties ?? []).Should().BeEmpty();
    }

    [Theory]
    [InlineData("startProgram", """{"startProgram":"HUGE"}""")]
    [InlineData("startProgram", """{"startProgram":"{HUGE"}""")]
    [InlineData("setSetting", """{"setSetting":{"key":"HUGE","value":1}}""")]
    [InlineData("runCommand", """{"runCommand":"BSH.Common.Command.HUGE"}""")]
    [InlineData("HUGE", "{}")]
    public async Task A_refusal_stays_short_enough_to_be_stored(string name, string payload)
    {
        var huge = new string('x', 5000);
        await using var rig = await Rig.StartAsync(["Oven"], rig => rig.Simulator.Appliances[0]["name"] = huge);

        var send = () => rig.Plugin.SendDeviceCommandAsync(
            rig.Id("Oven"), name.Replace("HUGE", huge), payload.Replace("HUGE", huge), CancellationToken.None);

        var refused = (await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Nothing was sent*")).Which;
        refused.Message.Length.Should().BeLessThan(500);
    }

    [Fact]
    public void A_long_reason_is_cut_between_characters()
    {
        var kept = new string('x', 199);

        HomeConnectJson.Short(kept + "\U0001F4FA tail").Should().Be(kept);
    }

    [Fact]
    public async Task The_answer_of_Home_Connect_tells_whether_a_command_may_have_run()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        var stop = () => rig.SendAsync(rig.Id("Washer"), DeviceType.Appliance, DeviceCommandValue.Enum(Command, "stop"));

        rig.Simulator.Fail = request => request.Method == "DELETE"
            ? new SimulatedError(409, "SDK.Error.WrongOperationState", "BSH.Common.Status.OperationState currently set to Ready") : null;
        await stop.Should().ThrowAsync<InvalidOperationException>().WithMessage("*currently set to Ready. The command was not carried out*");

        rig.Simulator.Fail = request => request.Method == "DELETE" ? new SimulatedError(500, "500", "Internal Server Error") : null;
        await stop.Should().ThrowAsync<TimeoutException>().WithMessage("*may have carried out*");
    }

    [Fact]
    public async Task A_rate_limit_stops_further_commands_for_the_time_Home_Connect_names()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        var stop = () => rig.SendAsync(rig.Id("Washer"), DeviceType.Appliance, DeviceCommandValue.Enum(Command, "stop"));
        rig.Simulator.Fail = request => request.Method == "DELETE" ? new SimulatedError(429, "429", "too many stops", RetryAfter: 52) : null;
        await stop.Should().ThrowAsync<InvalidOperationException>().WithMessage("*too many stops*");
        rig.Simulator.Fail = _ => null;

        await stop.Should().ThrowAsync<InvalidOperationException>().WithMessage("*another 52 seconds*");
        rig.Simulator.Writes.Should().ContainSingle("the second command stayed in Reeve");
        rig.Clock.Advance(TimeSpan.FromSeconds(53));
        await stop();

        rig.Simulator.Writes.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_offline_appliance_takes_no_command()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        var id = rig.Id("Washer");
        await rig.Simulator.SendAsync("Washer", "DISCONNECTED");
        await Awaiting.Eventually(() => rig.ReportedOnline(id) == false, "the washer to go offline");

        var stop = () => rig.SendAsync(id, DeviceType.Appliance, DeviceCommandValue.Enum(Command, "stop"));

        await stop.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not connected to Home Connect*");
    }
}
