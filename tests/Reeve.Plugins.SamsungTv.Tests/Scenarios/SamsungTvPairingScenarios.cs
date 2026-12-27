using AwesomeAssertions;
using Reeve.PluginAbstractions.Configuration;
using Xunit;
using static Reeve.Plugins.SamsungTv.Scenarios.SamsungTvTestHost;

namespace Reeve.Plugins.SamsungTv.Scenarios;

public abstract class SamsungTvPairingScenarios(ISimulatedTv tv)
{
    private Dictionary<string, object?> Answers() => new() { ["host"] = tv.Host };

    [Fact]
    public async Task Accepting_on_the_screen_finishes_with_the_token_and_what_the_TV_told()
    {
        await tv.StartTestAsync();
        using var host = Host();

        var result = await RunFlowAsync(Factory(tv), host, Answers());

        var config = result.Should().BeOfType<ConfigFlowResult.Finish>().Subject.FinalConfig;
        var state = await tv.StateAsync();
        config["token"].Should().Be(state["settings"]!["tokens"]![0]!.GetValue<string>());
        config["port"].Should().Be("8002");
        config["deviceId"].Should().Be("uuid:6a1c2f0e-5b1d-4c3a-9d2e-0123456789ab");
        config["name"].Should().Be("[TV] Living room");
        config["model"].Should().Be("QE55Q80RATXXH");
        config["mac"].Should().Be("aa:bb:cc:dd:ee:01");
    }

    [Fact]
    public async Task Declining_on_the_screen_returns_to_the_address_with_the_reason()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("pairing", "deny")));
        using var host = Host();

        var result = await RunFlowAsync(Factory(tv), host, Answers());

        var step = result.Should().BeOfType<ConfigFlowResult.NextStep>().Subject.Step;
        step.Id.Should().Be(SamsungTvPluginFactory.DeviceStepId);
        step.Description.Should().Contain("refused");
    }

    [Fact]
    public async Task Nobody_answering_on_the_screen_returns_to_the_address_with_the_reason()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("pairing", "ignore"), ("pairing_timeout", 0.3)));
        using var host = Host();

        var result = await RunFlowAsync(Factory(tv), host, Answers());

        var step = result.Should().BeOfType<ConfigFlowResult.NextStep>().Subject.Step;
        step.Id.Should().Be(SamsungTvPluginFactory.DeviceStepId);
        step.Description.Should().Contain("Nobody accepted");
    }

    [Fact]
    public async Task A_TV_without_tokens_pairs_without_one()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("token_auth", false), ("model_name", "UE40K5500AKXXU")));
        using var host = Host();

        var result = await RunFlowAsync(Factory(tv), host, Answers());

        result.Should().BeOfType<ConfigFlowResult.Finish>().Subject.FinalConfig["token"].Should().Be("");
    }

    [Fact]
    public async Task A_TV_that_opens_its_remote_control_on_the_plain_port_only_is_paired_there_and_takes_commands()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("token_auth", false), ("tls_remote", false), ("model_name", "UE40K5500AKXXU")));

        var config = await PairAsync(tv);
        config["port"].Should().Be("8001");
        using var host = Host();
        await using var plugin = Plugin(tv, config, host);
        await plugin.StartAndPollAsync();
        await plugin.TriggerResyncAsync(CancellationToken.None);
        await plugin.SendDeviceCommandAsync(config["deviceId"], "sendKey", """{"sendKey":{"key":"KEY_HOME"}}""", CancellationToken.None);

        (await tv.KeysAsync(1)).Should().Equal("Click:KEY_HOME");
        var client = (await tv.StateAsync())["clients"]!.AsArray().Should().ContainSingle().Subject!;
        client["tls"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task A_TV_that_uses_tokens_is_not_asked_on_the_unencrypted_port_when_the_encrypted_one_is_closed()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("tls_remote", false)));
        using var host = Host();

        var result = await RunFlowAsync(Factory(tv), host, Answers());

        result.Should().BeOfType<ConfigFlowResult.NextStep>().Subject.Step.Description
            .Should().Contain("does not open its remote control on port 8002.").And.NotContain("8001");
        (await tv.StateAsync())["plainConnections"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public async Task A_poll_that_reaches_a_replica_without_the_pairing_keeps_the_flow_waiting()
    {
        await tv.StartTestAsync();
        using var host = Host();
        var context = new ConfigFlowContext
        {
            FlowId = Guid.NewGuid().ToString("N"),
            UserId = Guid.NewGuid(),
            PluginTypeId = SamsungTvPluginFactory.TypeId,
            HostServices = host,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>> { [SamsungTvPluginFactory.DeviceStepId] = Answers() },
        };

        var result = await Factory(tv).SubmitAsync(
            SamsungTvPluginFactory.ScreenStepId, new Dictionary<string, object?>(), context, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Poll>();
    }

    [Fact]
    public async Task A_TV_that_pairs_with_a_PIN_is_refused_by_name()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("model_name", "UE55JU6400")));
        using var host = Host();

        var result = await RunFlowAsync(Factory(tv), host, Answers());

        result.Should().BeOfType<ConfigFlowResult.Error>().Subject.Message.Should().Contain("UE55JU6400").And.Contain("PIN");
        (await tv.StateAsync())["clients"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task A_TV_that_is_off_asks_to_turn_it_on()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("reports_power_state", false), ("power", "standby")));
        using var host = Host();

        var result = await RunFlowAsync(Factory(tv), host, Answers());

        result.Should().BeOfType<ConfigFlowResult.Retry>().Subject.Message.Should().Contain("Turn it on");
    }
}
