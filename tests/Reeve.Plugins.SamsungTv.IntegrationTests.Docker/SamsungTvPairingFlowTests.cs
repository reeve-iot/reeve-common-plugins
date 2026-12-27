using AwesomeAssertions;
using Reeve.PluginAbstractions.Configuration;
using Xunit;
using static Reeve.Plugins.SamsungTv.IntegrationTests.SamsungTvTestHost;

namespace Reeve.Plugins.SamsungTv.IntegrationTests;

[Collection(SamsungTvSimulatorCollection.Name)]
public sealed class SamsungTvPairingFlowTests(SamsungTvSimulatorFixture tv)
{
    private Dictionary<string, object?> Answers() => new() { ["host"] = tv.Host };

    [Fact]
    public async Task Accepting_on_the_screen_finishes_with_the_token_and_what_the_TV_told()
    {
        await tv.StartTestAsync();
        using var host = Host();

        var result = await RunFlowAsync(new SamsungTvPluginFactory(), host, Answers());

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

        var result = await RunFlowAsync(new SamsungTvPluginFactory(), host, Answers());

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

        var result = await RunFlowAsync(new SamsungTvPluginFactory(), host, Answers());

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

        var result = await RunFlowAsync(new SamsungTvPluginFactory(), host, Answers());

        result.Should().BeOfType<ConfigFlowResult.Finish>().Subject.FinalConfig["token"].Should().Be("");
    }

    [Fact]
    public async Task A_TV_that_pairs_with_a_PIN_is_refused_by_name()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("model_name", "UE55JU6400")));
        using var host = Host();

        var result = await RunFlowAsync(new SamsungTvPluginFactory(), host, Answers());

        result.Should().BeOfType<ConfigFlowResult.Error>().Subject.Message.Should().Contain("UE55JU6400").And.Contain("PIN");
        (await tv.StateAsync())["clients"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task A_TV_that_is_off_asks_to_turn_it_on()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("reports_power_state", false), ("power", "standby")));
        using var host = Host();

        var result = await RunFlowAsync(new SamsungTvPluginFactory(), host, Answers());

        result.Should().BeOfType<ConfigFlowResult.Retry>().Subject.Message.Should().Contain("Turn it on");
    }
}
