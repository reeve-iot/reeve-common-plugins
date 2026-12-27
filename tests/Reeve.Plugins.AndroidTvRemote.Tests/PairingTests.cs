using System.Text.Json;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using Reeve.Plugins.AndroidTvRemote.Pairing;
using Reeve.Plugins.AndroidTvRemote.Protocol;
using Reeve.Plugins.AndroidTvRemote.Simulator;
using Reeve.Plugins.AndroidTvRemote.Tests.Support;
using Xunit;

namespace Reeve.Plugins.AndroidTvRemote.Tests;

public sealed class PairingTests
{
    private const string Code = PairingDesk.CodeStepId;

    private sealed class Setup(PairingDesk desk, params (string Key, object? Value)[] device)
    {
        private readonly AndroidTvRemotePluginFactory factory = new(desk);
        private readonly string flowId = Guid.NewGuid().ToString("N");
        private readonly ObservedHost host = new();

        public Dictionary<string, IReadOnlyDictionary<string, object?>> Prior { get; } = [];

        public Task<ConfigFlowResult> StartAsync() =>
            SubmitAsync(AndroidTvRemotePluginFactory.DeviceStepId, device.ToDictionary(d => d.Key, d => d.Value));

        public Task<ConfigFlowResult> EnterAsync(string? code) =>
            SubmitAsync(Code, new Dictionary<string, object?> { [PairingDesk.CodeField] = code });

        public ValueTask AbandonAsync() => factory.OnFlowEndedAsync(flowId, ConfigFlowEndReason.Aborted, CancellationToken.None);

        private async Task<ConfigFlowResult> SubmitAsync(string stepId, Dictionary<string, object?> answers)
        {
            var result = await factory.SubmitAsync(stepId, answers, new ConfigFlowContext
            {
                FlowId = flowId,
                UserId = Guid.NewGuid(),
                PluginTypeId = factory.PluginTypeId,
                HostServices = host,
                PriorStepAnswers = Prior,
            }, CancellationToken.None);
            Prior[stepId] = answers;
            return result;
        }
    }

    private static PairingDesk Desk(SimulatedTv tv) => new() { Ports = tv.Ports(), Times = Tv.Links };

    private static Setup At(PairingDesk desk) => new(desk, ("host", "127.0.0.1"), ("apps", Tv.Apps));

    private static Dictionary<string, string> ConfigOf(ConfigFlowResult result) =>
        result.Should().BeOfType<ConfigFlowResult.Finish>().Which.FinalConfig.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "");

    private static ConfigFlowStep StepOf(ConfigFlowResult result) => result.Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step;

    private static string WrongCheck(string code) => (code[0] == '0' ? '1' : '0') + code[1..];

    [Fact]
    public async Task The_code_on_the_screen_pairs_and_the_configuration_connects()
    {
        await using var tv = new SimulatedTv();
        var setup = At(Desk(tv));

        StepOf(await setup.StartAsync()).Id.Should().Be(Code);
        var config = ConfigOf(await setup.EnterAsync($" {tv.ShownCode!.ToLowerInvariant()[..3]} {tv.ShownCode[3..]}"));

        config.Should().Contain("deviceId", Tv.DeviceId).And.Contain("name", "Simulated TV").And.Contain("model", "Example SIM-1");
        tv.ClientName.Should().Be("Reeve");
        using var host = new ObservedHost();
        await using var plugin = Tv.Plugin(host, tv, config);
        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(true);
        await tv.UntilAsync(t => t.OpenPairings == 0, "the pairing closed");
    }

    [Fact]
    public async Task A_mistyped_code_is_corrected_without_a_new_one()
    {
        await using var tv = new SimulatedTv();
        var setup = At(Desk(tv));
        await setup.StartAsync();
        var code = tv.ShownCode!;

        (await setup.EnterAsync(WrongCheck(code))).Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().NotContain(code);
        tv.ShownCode.Should().Be(code);

        ConfigOf(await setup.EnterAsync(code)).Should().ContainKey("certificate");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12345G")]
    public async Task A_code_of_another_form_is_asked_for_again(string? entered)
    {
        await using var tv = new SimulatedTv();
        var setup = At(Desk(tv));
        await setup.StartAsync();

        (await setup.EnterAsync(entered)).Should().BeOfType<ConfigFlowResult.Retry>();
        tv.OpenPairings.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_pairing_the_TV_ends_or_refuses_continues_with_a_new_code(bool refuses)
    {
        await using var tv = new SimulatedTv { RejectsEverySecret = refuses };
        var setup = At(Desk(tv));
        await setup.StartAsync();
        var first = tv.ShownCode!;
        if (!refuses)
        {
            tv.ClosePairings();
            await tv.UntilAsync(t => t.OpenPairings == 0, "the pairing closed");
        }

        StepOf(await setup.EnterAsync(first)).Description.Should().Contain("new code");
        tv.RejectsEverySecret = false;
        await tv.UntilAsync(t => t is { OpenPairings: 1, ShownCode: not null }, "one pairing");

        ConfigOf(await setup.EnterAsync(tv.ShownCode)).Should().ContainKey("certificate");
    }

    [Fact]
    public async Task A_process_that_does_not_know_the_pairing_shows_a_new_code()
    {
        await using var tv = new SimulatedTv();
        var setup = At(Desk(tv));
        await setup.StartAsync();
        var code = tv.ShownCode!;
        await setup.AbandonAsync();
        await tv.UntilAsync(t => t.OpenPairings == 0, "the pairing closed");

        StepOf(await setup.EnterAsync(code)).Description.Should().Contain("process was stopped");

        ConfigOf(await setup.EnterAsync(tv.ShownCode)).Should().ContainKey("certificate");
    }

    [Fact]
    public async Task A_pairing_nobody_finishes_closes_its_connection()
    {
        await using var tv = new SimulatedTv();
        var setup = At(new PairingDesk { Ports = tv.Ports(), Times = Tv.Links, Lifetime = TimeSpan.FromMilliseconds(1) });

        await setup.StartAsync();

        await tv.UntilAsync(t => t is { OpenPairings: 0, Connections: 1 }, "the pairing closed");
    }

    [Fact]
    public async Task A_TV_that_does_not_answer_can_be_tried_again()
    {
        await using var tv = new SimulatedTv();
        var setup = At(Desk(tv));
        tv.GoAway();

        (await setup.StartAsync()).Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("does not answer");
        tv.Start();

        StepOf(await setup.StartAsync()).Id.Should().Be(Code);
    }

    [Theory]
    [InlineData("host", "", "address")]
    [InlineData("apps", "nonsense", "Line 1")]
    public async Task A_wrong_answer_can_be_corrected(string key, string value, string named)
    {
        await using var tv = new SimulatedTv();
        var setup = new Setup(Desk(tv), [("host", "127.0.0.1"), .. new (string, object?)[] { (key, value) }.Where(a => a.Item1 != "host")]);
        if (key == "host") setup = new Setup(Desk(tv), (key, value));

        (await setup.StartAsync()).Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain(named);
        tv.Connections.Should().Be(0);
    }

    [Theory]
    [InlineData("Plain name", "androidtv-")]
    [InlineData("atvremote/a/b/Kitchen/not-an-address", "androidtv-")]
    [InlineData("atvremote/a/b/Kitchen/00:00:00:00:00:00", "androidtv-")]
    public async Task A_TV_without_an_address_in_its_certificate_is_known_by_the_certificate(string subject, string prefix)
    {
        await using var tv = new SimulatedTv(new SimulatedTvOptions { Subject = subject });
        var setup = At(Desk(tv));
        await setup.StartAsync();

        var config = ConfigOf(await setup.EnterAsync(tv.ShownCode));

        config["deviceId"].Should().Be(prefix + config["tvFingerprint"][..16].ToLowerInvariant());
        config["name"].Should().Be(subject.Contains('/') ? "Kitchen" : "Android TV");
    }

    private static async Task<Dictionary<string, object?>> CurrentAsync(SimulatedTv tv)
    {
        var current = (await Tv.ConfigAsync(tv)).ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
        current["certificate"] = OptionsFlow.RedactedValue;
        return current;
    }

    [Fact]
    public async Task Editing_the_apps_keeps_the_pairing_even_while_the_TV_is_off()
    {
        await using var tv = new SimulatedTv();
        var setup = new Setup(Desk(tv), ("host", "127.0.0.1"), ("apps", "Radio = com.example.radio"), ("currentApp", JsonElement.Parse("false")));
        setup.Prior[OptionsFlow.PriorAnswersKey] = await CurrentAsync(tv);
        tv.GoAway();

        var config = ConfigOf(await setup.StartAsync());

        config.Should().Contain("certificate", OptionsFlow.RedactedValue).And.Contain("deviceId", Tv.DeviceId)
            .And.Contain("apps", "Radio = com.example.radio").And.Contain("currentApp", "false").And.Contain("name", "Living room");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_address_keeps_the_pairing_only_when_the_same_TV_is_there(bool same)
    {
        await using var tv = new SimulatedTv();
        await using var other = new SimulatedTv(new SimulatedTvOptions { Identity = 1 });
        var setup = new Setup(Desk(same ? tv : other), ("host", "localhost"));
        setup.Prior[OptionsFlow.PriorAnswersKey] = await CurrentAsync(tv);

        var result = await setup.StartAsync();

        if (same) ConfigOf(result).Should().Contain("host", "localhost").And.Contain("certificate", OptionsFlow.RedactedValue);
        else StepOf(result).Id.Should().Be(Code);
    }

    [Fact]
    public async Task Pair_again_shows_a_code_for_the_same_TV()
    {
        await using var tv = new SimulatedTv();
        var setup = new Setup(Desk(tv), ("host", "127.0.0.1"), ("pairAgain", JsonElement.Parse("true")));
        setup.Prior[OptionsFlow.PriorAnswersKey] = await CurrentAsync(tv);

        StepOf(await setup.StartAsync()).Id.Should().Be(Code);

        var config = ConfigOf(await setup.EnterAsync(tv.ShownCode));
        ClientCertificate.TryRead(config["certificate"]).Should().NotBeNull();
        config.Should().NotContainKey("pairAgain");
    }

    private sealed class Repair(IRepairFlow flow, IPluginHostServices host, Guid instanceId)
    {
        private readonly string flowId = Guid.NewGuid().ToString("N");

        public Task<ConfigFlowResult> BeginAsync() => SubmitAsync(flow.StartStep.Id, []);

        public Task<ConfigFlowResult> EnterAsync(string? code) => SubmitAsync(Code, new() { [PairingDesk.CodeField] = code });

        private Task<ConfigFlowResult> SubmitAsync(string stepId, Dictionary<string, object?> answers) =>
            flow.SubmitAsync(stepId, answers, new RepairFlowContext
            {
                FlowId = flowId,
                UserId = Guid.NewGuid(),
                PluginInstanceId = instanceId,
                RepairFlowId = flow.RepairFlowId,
                IssueId = Guid.NewGuid(),
                HostServices = host,
                PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            }, CancellationToken.None);
    }

    [Fact]
    public async Task The_repair_pairs_again_saves_the_pairing_and_the_running_instance_connects_at_once()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        var instanceId = Guid.NewGuid();
        var config = await Tv.ConfigAsync(tv, trusted: false);
        var saved = new SavedSettings(config);
        host.With<ISettingsStoreAccess>(saved);
        var factory = new AndroidTvRemotePluginFactory(Desk(tv));
        await using var plugin = (AndroidTvRemotePlugin)factory.Create(instanceId, config, host);
        await plugin.StartAsync(CancellationToken.None);
        await Tv.UntilHealthAsync(plugin, h => h.Status == PluginHealthStatus.Unhealthy);
        var issue = host.Issues.AssertIssueRaised(AndroidTvRemotePlugin.PairingRefusedIssue);
        var repair = new Repair(factory.RepairFlows.Single(flow => flow.RepairFlowId == issue.RepairFlowId), host, instanceId);

        StepOf(await repair.BeginAsync()).Id.Should().Be(Code);
        (await repair.EnterAsync(WrongCheck(tv.ShownCode!))).Should().BeOfType<ConfigFlowResult.Retry>();
        (await repair.EnterAsync(tv.ShownCode)).Should().BeOfType<ConfigFlowResult.Finish>();
        await host.OnlineAsync(true);

        host.Issues.OpenIssues.Should().BeEmpty();
        saved.SecretFields.Should().Equal(AndroidTvRemoteSettings.CertificateKey);
        saved.Current.Where(kv => kv.Key != "certificate").Should().BeEquivalentTo(config.Where(kv => kv.Key != "certificate"));
        saved.Current["certificate"].Should().NotBe(config["certificate"]);
    }

    [Fact]
    public async Task The_repair_refuses_another_TV_at_the_address_before_it_shows_a_code()
    {
        await using var tv = new SimulatedTv();
        await using var other = new SimulatedTv(new SimulatedTvOptions { Identity = 1 });
        using var host = new ObservedHost();
        var saved = new SavedSettings(await Tv.ConfigAsync(tv));
        host.With<ISettingsStoreAccess>(saved);
        var repair = new Repair(new AndroidTvRemotePluginFactory(Desk(other)).RepairFlows.Single(), host, Guid.NewGuid());

        var result = await repair.BeginAsync();

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("not the TV");
        other.OpenPairings.Should().Be(0);
        saved.SecretFields.Should().BeEmpty();
    }

    [Fact]
    public async Task The_repair_can_be_repeated_when_the_TV_is_off_and_needs_the_settings_permission()
    {
        await using var tv = new SimulatedTv();
        using var host = new ObservedHost();
        using var without = new ObservedHost();
        host.With<ISettingsStoreAccess>(new SavedSettings(await Tv.ConfigAsync(tv)));
        var flow = new AndroidTvRemotePluginFactory(Desk(tv)).RepairFlows.Single();
        tv.GoAway();

        (await new Repair(flow, host, Guid.NewGuid()).BeginAsync()).Should().BeOfType<ConfigFlowResult.Retry>();
        (await new Repair(flow, without, Guid.NewGuid()).BeginAsync()).Should().BeOfType<ConfigFlowResult.Error>()
            .Which.Message.Should().Be(PairAgainFlow.NeedsSettings);
    }
}
