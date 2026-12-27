using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.Broadlink.Actions;
using Reeve.Plugins.Broadlink.Canonical;
using Reeve.Plugins.Broadlink.Simulator;

namespace Reeve.Plugins.Broadlink.Tests;

public sealed class RemoteTests
{
    private const string Code = "JgAMAAABKJMTEhM3EwANBQ==";

    private static Dictionary<string, object?> Form(string name, string kind = "ir", string frequency = "sweep") => new()
    {
        [BroadlinkLearnActionFlow.FieldName] = name,
        [BroadlinkLearnActionFlow.FieldKind] = kind,
        [BroadlinkLearnActionFlow.FieldFrequency] = frequency,
    };

    private static async Task<ConfigFlowResult> LearnAsync(Rig rig, Dictionary<string, object?> form, params string[] steps)
    {
        var flow = rig.Flow("learn-code");
        var result = await flow.SubmitAsync(BroadlinkLearnActionFlow.StepForm, form, rig.Context("learn-code"), CancellationToken.None);
        foreach (var step in steps)
        {
            result.Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step.Id.Should().Be(step);
            result = await flow.SubmitAsync(
                step, new Dictionary<string, object?>(), rig.Context("learn-code", form, BroadlinkLearnActionFlow.StepForm),
                CancellationToken.None);
        }

        return result;
    }

    private static IReadOnlyList<string>? CodeNames(Rig rig) =>
        rig.LastState.UnmappedProperties!.Single(p => p.Key == BroadlinkKeys.SendCommand).AllowedValues;

    [Theory]
    [InlineData("rmmini")]
    [InlineData("rmpro")]
    [InlineData("rmminib")]
    [InlineData("rm4mini")]
    [InlineData("rm4pro")]
    [InlineData("rm5plus")]
    public async Task A_raw_code_written_to_the_remote_is_transmitted_unchanged(string kind)
    {
        await using var rig = await (await Rig.StartAsync(kind)).ConnectedAsync();

        await rig.WriteAsync(BroadlinkKeys.SendCode, Code);

        rig.Behaviour<RemoteBehaviour>().Transmitted.Should().ContainSingle()
            .Which.Should().Equal(Convert.FromBase64String(Code));
    }

    [Fact]
    public async Task A_code_in_the_home_assistant_b64_form_is_accepted()
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();

        await rig.WriteAsync(BroadlinkKeys.SendCode, "b64:" + Code);

        rig.Behaviour<RemoteBehaviour>().Transmitted.Should().ContainSingle();
    }

    [Theory]
    [InlineData("not base64 !")]
    [InlineData("AAA=")]
    public async Task A_malformed_code_is_refused_and_nothing_is_transmitted(string value)
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();

        var act = () => rig.WriteAsync(BroadlinkKeys.SendCode, value);

        await act.Should().ThrowAsync<ArgumentException>();
        rig.Behaviour<RemoteBehaviour>().Transmitted.Should().BeEmpty();
    }

    [Fact]
    public async Task Sending_an_unknown_code_name_is_refused()
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();

        var act = () => rig.WriteAsync(BroadlinkKeys.SendCommand, "tv.power");

        (await act.Should().ThrowAsync<ArgumentException>()).WithMessage("*tv.power*");
    }

    [Theory]
    [InlineData("rmmini")]
    [InlineData("rm4pro")]
    public async Task A_learned_infrared_code_is_stored_listed_and_sent_by_name(string kind)
    {
        await using var rig = await (await Rig.StartAsync(kind)).ConnectedAsync();
        var remote = rig.Behaviour<RemoteBehaviour>();
        remote.HearsOnNextLearn = Convert.FromBase64String(Code);

        var result = await LearnAsync(rig, Form("tv.power"), BroadlinkLearnActionFlow.StepPress);

        result.Should().BeOfType<ConfigFlowResult.Finish>();
        CodeNames(rig).Should().Equal("tv.power");
        rig.LastDescriptor.UnmappedProperties!.Single(p => p.Key == BroadlinkKeys.SendCommand).AllowedValues.Should().Equal("tv.power");
        rig.Host.AuditWriter.AssertEntry("BroadlinkCodeLearned");
        rig.Host.InMemoryObjectStorage.GetSensitiveFlag($"codes/{Rig.InstanceId:N}").Should().BeTrue();

        await rig.WriteAsync(BroadlinkKeys.SendCommand, "tv.power");

        remote.Transmitted.Should().ContainSingle().Which.Take(16).Should().Equal(Convert.FromBase64String(Code));
    }

    [Fact]
    public async Task A_learned_code_survives_a_restart_of_the_plugin()
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();
        rig.Behaviour<RemoteBehaviour>().HearsOnNextLearn = Convert.FromBase64String(Code);
        await LearnAsync(rig, Form("fan.on"), BroadlinkLearnActionFlow.StepPress);

        await using var restarted = Rig.NewPlugin(rig.Simulated, rig.Host);
        await rig.Plugin.StopAsync(CancellationToken.None);
        await restarted.StartAsync(CancellationToken.None);
        await rig.NextStateAsync();

        CodeNames(rig).Should().Equal("fan.on");
    }

    [Fact]
    public async Task Learning_waits_for_the_button_and_listens_again_when_nothing_was_heard()
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();
        var remote = rig.Behaviour<RemoteBehaviour>();
        var flow = rig.Flow("learn-code");
        var form = Form("tv.mute");
        await flow.SubmitAsync(BroadlinkLearnActionFlow.StepForm, form, rig.Context("learn-code"), CancellationToken.None);

        var first = await flow.SubmitAsync(
            BroadlinkLearnActionFlow.StepPress, new Dictionary<string, object?>(),
            rig.Context("learn-code", form, BroadlinkLearnActionFlow.StepForm), CancellationToken.None);

        first.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("Press the button");
        remote.ListeningFor.Should().Be("infrared");

        remote.Hear(Convert.FromBase64String(Code));
        var second = await flow.SubmitAsync(
            BroadlinkLearnActionFlow.StepPress, new Dictionary<string, object?>(),
            rig.Context("learn-code", form, BroadlinkLearnActionFlow.StepForm), CancellationToken.None);

        second.Should().BeOfType<ConfigFlowResult.Finish>();
        CodeNames(rig).Should().Equal("tv.mute");
    }

    [Fact]
    public async Task A_radio_code_is_learned_by_sweeping_for_its_frequency()
    {
        await using var rig = await (await Rig.StartAsync("rm4pro")).ConnectedAsync();
        var remote = rig.Behaviour<RemoteBehaviour>();
        remote.HeldRadioMegahertz = 433.92;
        remote.HearsOnNextLearn = Convert.FromHexString("b1c00c009e9a06000d1a0d1a00012c00");

        var result = await LearnAsync(
            rig, Form("gate.open", "rf"), BroadlinkLearnActionFlow.StepHold, BroadlinkLearnActionFlow.StepPress);

        result.Should().BeOfType<ConfigFlowResult.Finish>();
        remote.ListeningMegahertz.Should().BeApproximately(433.92, 1e-6);
        CodeNames(rig).Should().Equal("gate.open");
    }

    [Fact]
    public async Task A_sweep_that_finds_no_signal_asks_to_keep_holding()
    {
        await using var rig = await (await Rig.StartAsync("rm4pro")).ConnectedAsync();

        var result = await LearnAsync(rig, Form("gate.open", "rf"), BroadlinkLearnActionFlow.StepHold);

        result.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("Keep holding");
    }

    [Fact]
    public async Task A_radio_code_on_a_fixed_frequency_skips_the_sweep()
    {
        await using var rig = await (await Rig.StartAsync("rmpro")).ConnectedAsync();
        var remote = rig.Behaviour<RemoteBehaviour>();
        remote.HearsOnNextLearn = Convert.FromBase64String(Code);

        var result = await LearnAsync(rig, Form("blind.up", "rf", "315"), BroadlinkLearnActionFlow.StepPress);

        result.Should().BeOfType<ConfigFlowResult.Finish>();
        remote.ListeningMegahertz.Should().BeApproximately(315, 1e-6);
    }

    [Fact]
    public async Task A_remote_without_a_radio_refuses_to_learn_a_radio_code()
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();

        var result = await LearnAsync(rig, Form("gate.open", "rf"));

        result.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("no radio");
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad/name")]
    [InlineData("-leading")]
    public async Task A_code_name_outside_the_allowed_form_is_refused_before_the_remote_listens(string name)
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();

        var result = await LearnAsync(rig, new Dictionary<string, object?> { [BroadlinkLearnActionFlow.FieldName] = name });

        result.Should().BeOfType<ConfigFlowResult.Retry>();
        rig.Behaviour<RemoteBehaviour>().ListeningFor.Should().Be("nothing");
    }

    [Fact]
    public async Task A_name_that_is_taken_is_refused_and_a_deleted_one_is_free_again()
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();
        rig.Behaviour<RemoteBehaviour>().HearsOnNextLearn = Convert.FromBase64String(Code);
        await LearnAsync(rig, Form("tv.power"), BroadlinkLearnActionFlow.StepPress);

        (await LearnAsync(rig, Form("tv.power"))).Should().BeOfType<ConfigFlowResult.Retry>()
            .Which.Message.Should().Contain("exists already");

        var deleted = await rig.Flow("delete-code").SubmitAsync(
            BroadlinkDeleteCodeActionFlow.StepForm,
            new Dictionary<string, object?> { [BroadlinkDeleteCodeActionFlow.FieldName] = "tv.power" },
            rig.Context("delete-code"), CancellationToken.None);

        deleted.Should().BeOfType<ConfigFlowResult.Finish>();
        CodeNames(rig).Should().BeEmpty();
        (await LearnAsync(rig, Form("tv.power"), BroadlinkLearnActionFlow.StepPress)).Should().BeOfType<ConfigFlowResult.Finish>();
    }

    [Fact]
    public async Task Deleting_a_code_that_does_not_exist_says_so()
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();

        var result = await rig.Flow("delete-code").SubmitAsync(
            BroadlinkDeleteCodeActionFlow.StepForm,
            new Dictionary<string, object?> { [BroadlinkDeleteCodeActionFlow.FieldName] = "nope" },
            rig.Context("delete-code"), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("nope");
    }

    [Fact]
    public async Task Abandoning_a_learn_flow_takes_the_remote_out_of_learning_mode()
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();
        var flow = rig.Flow("learn-code");
        await flow.SubmitAsync(BroadlinkLearnActionFlow.StepForm, Form("tv.power"), rig.Context("learn-code"), CancellationToken.None);
        rig.Behaviour<RemoteBehaviour>().ListeningFor.Should().Be("infrared");

        await flow.OnFlowEndedAsync("flow-1", ConfigFlowEndReason.Aborted, CancellationToken.None);

        rig.Behaviour<RemoteBehaviour>().ListeningFor.Should().Be("nothing");
    }

    [Fact]
    public async Task Without_the_storage_permission_learning_is_refused_with_the_remedy()
    {
        await using var simulated = Rig.Simulate("rm4mini");
        using var host = new Reeve.PluginAuthoring.TestKit.FakePluginHostServices();
        await using var plugin = Rig.NewPlugin(simulated, host);
        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => host.DeviceEventSink.CanonicalStateChanges.Count > 0, "the remote is connected");

        var act = () => plugin.RunInternalAsync(BroadlinkRawCommand.LearnStart("tv.power", false, null), CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*'storage' permission*");
    }

    [Fact]
    public async Task Learning_a_radio_code_listens_again_after_the_remote_gave_up()
    {
        await using var rig = await (await Rig.StartAsync("rm4pro")).ConnectedAsync();
        var remote = rig.Behaviour<RemoteBehaviour>();
        var form = Form("gate.open", "rf");
        remote.HeldRadioMegahertz = 315;
        await LearnAsync(rig, form, BroadlinkLearnActionFlow.StepHold);
        remote.StopListening();
        Task<ConfigFlowResult> PressAsync() => rig.Flow("learn-code").SubmitAsync(
            BroadlinkLearnActionFlow.StepPress, new Dictionary<string, object?>(),
            rig.Context("learn-code", form, BroadlinkLearnActionFlow.StepForm), CancellationToken.None);

        (await PressAsync()).Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("Press the button");
        (remote.ListeningFor, remote.ListeningMegahertz).Should().Be(("radio", 315));

        remote.Hear(Convert.FromHexString("78c00c0078ce04000d1a0d1a00012c00"));
        (await PressAsync()).Should().BeOfType<ConfigFlowResult.Finish>();
    }

    [Theory]
    [InlineData("rmmini", "b2000400")]
    [InlineData("rmmini", "b0000400")]
    [InlineData("rmmini", "d3000400")]
    [InlineData("rm4mini", "d7000400")]
    [InlineData("rm4mini", "b1c00c009e9a06000d1a0d1a00012c00")]
    [InlineData("rm4mini", "78c00c0078ce04000d1a0d1a00012c00")]
    public async Task A_radio_code_is_refused_by_a_remote_without_a_radio(string kind, string code)
    {
        await using var rig = await (await Rig.StartAsync(kind)).ConnectedAsync();

        var act = () => rig.WriteAsync(BroadlinkKeys.SendCode, Convert.ToBase64String(Convert.FromHexString(code)));

        (await act.Should().ThrowAsync<NotSupportedException>()).WithMessage("*no radio*");
        rig.Behaviour<RemoteBehaviour>().Transmitted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_code_cannot_be_deleted_by_a_command_that_bypasses_the_audited_action()
    {
        await using var rig = await (await Rig.StartAsync("rm4mini")).ConnectedAsync();
        rig.Behaviour<RemoteBehaviour>().HearsOnNextLearn = Convert.FromBase64String(Code);
        await LearnAsync(rig, Form("tv.power"), BroadlinkLearnActionFlow.StepPress);
        var delete = BroadlinkRawCommand.DeleteCode("tv.power", null);

        var act = () => rig.Plugin.SendDeviceCommandAsync(
            rig.SourceId, delete.CommandName, delete.PayloadJson, CancellationToken.None);

        (await act.Should().ThrowAsync<NotSupportedException>()).WithMessage("*only through the actions*");
        CodeNames(rig).Should().Equal("tv.power");
    }

    [Fact]
    public async Task The_delete_form_does_not_deny_codes_it_has_not_read_yet()
    {
        await using var rig = await Rig.StartAsync("rm4mini", simulated => simulated.Silent = true);

        rig.Flow("delete-code").StartStep.Fields!.Single().Description.Should().Contain("has not done yet");

        rig.Simulated.Silent = false;
        await rig.ConnectedAsync();
        rig.Flow("delete-code").StartStep.Fields!.Single().Description.Should().Contain("no learned code");
    }

    [Fact]
    public async Task A_code_is_learned_listed_and_deleted_even_when_the_audit_store_fails()
    {
        await using var simulated = Rig.Simulate("rm4mini");
        ((RemoteBehaviour)simulated.Behaviour).HearsOnNextLearn = Convert.FromBase64String(Code);
        using var real = Rig.NewHost();
        var audit = Substitute.For<IPluginAuditSink>();
        audit.WriteAsync(default!, default!, default, default, default, default)
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("audit store is down")));
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(real.Logger);
        host.DeviceEvents.Returns(real.DeviceEvents);
        host.AuditSink.Returns(audit);
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.TryGet<IObjectStorageAccess>().Returns(real.TryGet<IObjectStorageAccess>());
        await using var plugin = Rig.NewPlugin(simulated, host);
        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(() => real.DeviceEventSink.CanonicalStateChanges.Count > 0, "the remote is connected");
        IReadOnlyCollection<string> Announced() => real.DeviceEventSink.Discovered.Last().UnmappedProperties!
            .Single(p => p.Key == BroadlinkKeys.SendCommand).AllowedValues!;

        await plugin.RunInternalAsync(BroadlinkRawCommand.LearnStart("tv.power", false, null), CancellationToken.None);
        await plugin.RunInternalAsync(BroadlinkRawCommand.LearnCapture("tv.power", false, null), CancellationToken.None);
        Announced().Should().Equal("tv.power");

        await plugin.RunInternalAsync(BroadlinkRawCommand.DeleteCode("tv.power", null), CancellationToken.None);
        Announced().Should().BeEmpty();
    }
}
