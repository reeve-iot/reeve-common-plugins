using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.Broadlink.Actions;
using Reeve.Plugins.Broadlink.Canonical;
using Reeve.Plugins.Broadlink.Simulator;

namespace Reeve.Plugins.Broadlink.Tests;

public sealed class ReplicaTests
{
    private sealed class Pair : IAsyncDisposable
    {
        public required SimulatedDevice Simulated { get; init; }

        public required SharedOwnership Shared { get; init; }

        public required FakePluginHostServices HolderHost { get; init; }

        public required FakePluginHostServices FollowerHost { get; init; }

        public required BroadlinkPlugin Holder { get; init; }

        public required BroadlinkPlugin Follower { get; init; }

        public static async Task<Pair> StartAsync(string kind, Action<BroadlinkPlugin>? configure = null)
        {
            var simulated = Rig.Simulate(kind);
            var shared = new SharedOwnership();
            var replicaA = shared.ForReplica();
            var replicaB = shared.ForReplica();
            var hostA = Rig.NewHost().With<IPluginConnectionOwnership>(replicaA);
            var hostB = Rig.NewHost().With<IPluginConnectionOwnership>(replicaB);
            var a = Rig.NewPlugin(simulated, hostA);
            var b = Rig.NewPlugin(simulated, hostB);
            configure?.Invoke(a);
            configure?.Invoke(b);
            replicaA.Plugin = a;
            replicaB.Plugin = b;

            await a.StartAsync(CancellationToken.None);
            await Wait.Until(() => hostA.DeviceEventSink.CanonicalStateChanges.Count > 0, "the first replica holds the device");
            await b.StartAsync(CancellationToken.None);
            await Wait.Until(() => b.GetHealth().Message == BroadlinkPlugin.FollowerNote, "the second replica follows");
            return new Pair
            {
                Simulated = simulated, Shared = shared, HolderHost = hostA, FollowerHost = hostB, Holder = a, Follower = b,
            };
        }

        public async ValueTask DisposeAsync()
        {
            await Follower.DisposeAsync();
            await Holder.DisposeAsync();
            await Simulated.DisposeAsync();
            HolderHost.Dispose();
            FollowerHost.Dispose();
        }
    }

    [Fact]
    public async Task Only_the_lease_holder_talks_to_the_device_and_the_follower_is_healthy()
    {
        await using var pair = await Pair.StartAsync("sp2");

        pair.Simulated.AuthenticationCount.Should().Be(1);
        pair.FollowerHost.DeviceEventSink.Discovered.Should().BeEmpty();
        pair.Follower.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task A_switch_command_on_the_follower_is_carried_out_by_the_holder()
    {
        await using var pair = await Pair.StartAsync("sp2");

        await pair.Follower.SendDeviceCommandAsync(
            "broadlink-34ea34000001",
            DeviceCommand.Single(DeviceType.Outlet, DeviceCommandValue.Toggle("outlet.channels[1].isOn", false)),
            CancellationToken.None);

        ((PlugBehaviour)pair.Simulated.Behaviour).On.Should().BeFalse();
        pair.Shared.HolderCalls.Should().Be(1);
        pair.Simulated.AuthenticationCount.Should().Be(1);
    }

    [Fact]
    public async Task A_code_sent_through_the_follower_is_transmitted_by_the_holder()
    {
        await using var pair = await Pair.StartAsync("rm4mini");

        await pair.Follower.SendDeviceCommandAsync(
            "broadlink-34ea3400000f", BroadlinkKeys.SendCode,
            $$"""{"{{BroadlinkKeys.SendCode}}":"JgAMAAABKJMTEhM3EwANBQ=="}""", CancellationToken.None);

        ((RemoteBehaviour)pair.Simulated.Behaviour).Transmitted.Should().ContainSingle();
    }

    [Fact]
    public async Task A_learn_flow_that_runs_on_the_follower_stores_the_code_through_the_holder()
    {
        await using var pair = await Pair.StartAsync("rm4mini");
        ((RemoteBehaviour)pair.Simulated.Behaviour).HearsOnNextLearn = Convert.FromBase64String("JgAMAAABKJMTEhM3EwANBQ==");
        var flow = pair.Follower.InstanceActionFlows.Single(f => f.ActionId == "learn-code");
        var form = new Dictionary<string, object?> { [BroadlinkLearnActionFlow.FieldName] = "tv.power" };
        InstanceContext Context() => new(pair.FollowerHost, form);

        await flow.SubmitAsync(BroadlinkLearnActionFlow.StepForm, form, Context().Value, CancellationToken.None);
        var result = await flow.SubmitAsync(
            BroadlinkLearnActionFlow.StepPress, new Dictionary<string, object?>(), Context().Value, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Finish>();
        await Wait.Until(
            () => pair.HolderHost.DeviceEventSink.CanonicalStateChanges.Last().State.UnmappedProperties!
                .Single(p => p.Key == BroadlinkKeys.SendCommand).AllowedValues!.Contains("tv.power"),
            "the holder lists the learned code");
    }

    [Fact]
    public async Task A_holder_that_loses_its_lease_stops_polling_without_marking_the_device_offline()
    {
        await using var pair = await Pair.StartAsync("sp2");

        pair.Shared.TakeOverByAnotherHost("127.0.0.1:" + pair.Simulated.EndPoint.Port);

        await Wait.Until(() => pair.Holder.GetHealth().Message == BroadlinkPlugin.FollowerNote, "the old holder follows");
        var published = pair.HolderHost.DeviceEventSink.CanonicalStateChanges.Count;
        ((PlugBehaviour)pair.Simulated.Behaviour).On = false;
        await using var probe = await (await Rig.StartAsync("sp2")).ConnectedAsync();
        await probe.NextStateAsync();
        pair.HolderHost.DeviceEventSink.CanonicalStateChanges.Count.Should().Be(published);
        pair.HolderHost.DeviceEventSink.AvailabilityChanges.Should().NotContain(change => !change.Online);
    }

    [Fact]
    public async Task When_the_holder_stops_the_follower_takes_the_device_over()
    {
        await using var pair = await Pair.StartAsync("sp2");

        await pair.Holder.StopAsync(CancellationToken.None);

        await Wait.Until(() => pair.FollowerHost.DeviceEventSink.CanonicalStateChanges.Count > 0, "the follower publishes");
        pair.Follower.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        pair.Simulated.AuthenticationCount.Should().Be(2);
    }

    [Fact]
    public async Task A_holder_whose_lease_is_fenced_lets_go_without_waiting_for_the_next_poll()
    {
        await using var pair = await Pair.StartAsync("sp2", plugin => plugin.PollIntervalOverride = TimeSpan.FromHours(1));

        pair.Shared.TakeOverByAnotherHost("127.0.0.1:" + pair.Simulated.EndPoint.Port);

        await Wait.Until(() => pair.Holder.GetHealth().Message == BroadlinkPlugin.FollowerNote, "the old holder follows");
    }

    [Fact]
    public async Task A_lost_lease_is_asked_for_again_only_after_the_follower_interval()
    {
        await using var simulated = Rig.Simulate("sp2");
        var lease = Substitute.For<IPluginConnectionLease>();
        lease.IsStillOwnedAsync(Arg.Any<CancellationToken>()).Returns(false);
        var ownership = Substitute.For<IPluginConnectionOwnership>();
        ownership.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(lease);
        using var host = Rig.NewHost().With(ownership);
        var time = new ParkingTime(TimeSpan.FromMinutes(1));
        await using var plugin = Rig.NewPlugin(simulated, host);
        plugin.Time = time;
        plugin.FollowerRetryInterval = TimeSpan.FromMinutes(1);

        await plugin.StartAsync(CancellationToken.None);
        await time.Parked.WaitAsync(TimeSpan.FromSeconds(10));

        await ownership.Received(1).TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        plugin.GetHealth().Message.Should().Be(BroadlinkPlugin.FollowerNote);
    }

    [Fact]
    public async Task A_resync_on_the_follower_makes_the_holder_announce_the_device_again()
    {
        await using var pair = await Pair.StartAsync("sp2", plugin => plugin.PollIntervalOverride = TimeSpan.FromHours(1));

        await pair.Follower.TriggerResyncAsync(CancellationToken.None);

        pair.HolderHost.DeviceEventSink.Discovered.Should().HaveCount(2);
        pair.FollowerHost.DeviceEventSink.Discovered.Should().BeEmpty();
    }

    [Fact]
    public async Task A_learn_flow_on_the_follower_keeps_its_instructions_when_the_holder_refuses_a_step()
    {
        await using var pair = await Pair.StartAsync("rm4mini");
        var remote = (RemoteBehaviour)pair.Simulated.Behaviour;
        var flow = pair.Follower.InstanceActionFlows.Single(f => f.ActionId == "learn-code");
        var form = new Dictionary<string, object?> { [BroadlinkLearnActionFlow.FieldName] = "tv.power" };
        Task<ConfigFlowResult> SubmitAsync(string step) => flow.SubmitAsync(
            step, form, new InstanceContext(pair.FollowerHost, form).Value, CancellationToken.None);

        await SubmitAsync(BroadlinkLearnActionFlow.StepForm);
        (await SubmitAsync(BroadlinkLearnActionFlow.StepPress)).Should().BeOfType<ConfigFlowResult.Retry>()
            .Which.Message.Should().Contain("Press the button on your remote and continue");
        remote.Hear(Convert.FromBase64String("JgAMAAABKJMTEhM3EwANBQ=="));
        (await SubmitAsync(BroadlinkLearnActionFlow.StepPress)).Should().BeOfType<ConfigFlowResult.Finish>();

        (await SubmitAsync(BroadlinkLearnActionFlow.StepForm)).Should().BeOfType<ConfigFlowResult.Retry>()
            .Which.Message.Should().Contain("exists already");
    }

    [Fact]
    public async Task An_unknown_code_name_sent_through_the_follower_is_named_as_the_reason()
    {
        await using var pair = await Pair.StartAsync("rm4mini");

        var act = () => pair.Follower.SendDeviceCommandAsync(
            "broadlink-34ea3400000f", BroadlinkKeys.SendCommand,
            $$"""{"{{BroadlinkKeys.SendCommand}}":"tv.power"}""", CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("No learned code has this name*");
    }

    [Fact]
    public async Task The_delete_form_on_the_follower_points_to_the_names_instead_of_denying_them()
    {
        await using var pair = await Pair.StartAsync("rm4mini");

        var form = pair.Follower.InstanceActionFlows.Single(f => f.ActionId == "delete-code").StartStep;

        form.Fields!.Single().Description.Should().Contain("Send learned code");
    }

    [Fact]
    public async Task Deleting_a_code_is_audited_even_when_the_confirmation_is_lost()
    {
        await using var pair = await Pair.StartAsync("rm4mini");
        ((RemoteBehaviour)pair.Simulated.Behaviour).HearsOnNextLearn = Convert.FromBase64String("JgAMAAABKJMTEhM3EwANBQ==");
        var form = new Dictionary<string, object?> { [BroadlinkLearnActionFlow.FieldName] = "tv.power" };
        var context = new InstanceContext(pair.FollowerHost, form).Value;
        var learn = pair.Follower.InstanceActionFlows.Single(f => f.ActionId == "learn-code");
        await learn.SubmitAsync(BroadlinkLearnActionFlow.StepForm, form, context, CancellationToken.None);
        await learn.SubmitAsync(BroadlinkLearnActionFlow.StepPress, form, context, CancellationToken.None);
        pair.HolderHost.AuditWriter.AssertEntry("BroadlinkCodeLearned");
        pair.Shared.LosesConfirmations = true;

        var result = await pair.Follower.InstanceActionFlows.Single(f => f.ActionId == "delete-code")
            .SubmitAsync(BroadlinkDeleteCodeActionFlow.StepForm, form, context, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("may have been executed");
        pair.Holder.GetCodeNames().Should().BeEmpty();
        pair.HolderHost.AuditWriter.AssertEntry("BroadlinkCodeDeleted").ActorUserId.Should().Be(context.UserId);
    }

    [Fact]
    public async Task A_step_on_the_follower_does_not_ask_for_the_button_when_the_remote_is_not_reachable()
    {
        await using var pair = await Pair.StartAsync("rm4mini", plugin => plugin.RequestTimeout = TimeSpan.FromMilliseconds(100));
        var form = new Dictionary<string, object?> { [BroadlinkLearnActionFlow.FieldName] = "tv.power" };
        pair.Simulated.Silent = true;
        await Wait.Until(() => pair.Holder.GetHealth().Status == PluginHealthStatus.Degraded, "the holder lost the remote");

        var result = await pair.Follower.InstanceActionFlows.Single(f => f.ActionId == "learn-code").SubmitAsync(
            BroadlinkLearnActionFlow.StepPress, form, new InstanceContext(pair.FollowerHost, form).Value, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("could not be asked");
    }

    [Fact]
    public async Task A_command_for_another_device_sent_through_the_follower_names_the_possible_reasons()
    {
        await using var pair = await Pair.StartAsync("sp2");

        var act = () => pair.Follower.SendDeviceCommandAsync(
            "broadlink-34ea340000ff",
            DeviceCommand.Single(DeviceType.Outlet, DeviceCommandValue.Toggle("outlet.channels[1].isOn", false)),
            CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*another device answers at its address*");
    }

    private sealed class InstanceContext(FakePluginHostServices host, Dictionary<string, object?> form)
    {
        public Reeve.PluginAbstractions.Actions.InstanceActionContext Value { get; } = new()
        {
            FlowId = "flow-1",
            UserId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
            PluginInstanceId = Guid.Parse("7a1f3c9e-2b64-4d0a-9c11-5e8f0a6b7d21"),
            ActionId = "learn-code",
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>
            {
                [BroadlinkLearnActionFlow.StepForm] = form,
            },
            HostServices = host,
        };
    }
}
