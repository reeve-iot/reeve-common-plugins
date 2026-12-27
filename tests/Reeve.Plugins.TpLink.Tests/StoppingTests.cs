using AwesomeAssertions;
using Reeve.Plugins.TpLink.Simulator;

namespace Reeve.Plugins.TpLink.Tests;

public sealed class StoppingTests
{
    [Theory]
    [InlineData(1, typeof(InvalidOperationException), "not sent")]
    [InlineData(2, typeof(TimeoutException), "may have been carried out")]
    public async Task Every_stop_waits_for_a_command_that_is_under_way(int heldRequest, Type outcome, string says)
    {
        var egress = new HoldingEgress();
        await using var rig = new Rig([Rig.Simulate("p100")], time: time => time with { Poll = TimeSpan.FromHours(1) }, egress: egress);
        await rig.StartAsync();
        await rig.HasStateAsync();
        var held = egress.Hold(heldRequest);
        var command = rig.SendAsync(Rig.Socket(1, true));
        await held.Reached.WaitAsync(TimeSpan.FromSeconds(15));

        var worker = rig.Plugin.Workers.Single();
        var first = rig.Plugin.StopAsync(CancellationToken.None);
        await held.Cancelled.WaitAsync(TimeSpan.FromSeconds(15));
        var second = rig.Plugin.StopAsync(CancellationToken.None);
        var ofTheWorker = worker.DisposeAsync().AsTask();

        second.IsCompleted.Should().BeFalse();
        ofTheWorker.IsCompleted.Should().BeFalse();
        held.Release();
        var failure = await command.Awaiting(task => task).Should().ThrowAsync<Exception>();
        failure.Which.Should().BeOfType(outcome);
        failure.Which.Message.Should().Contain(says);
        rig.Device.Face.On.Should().Be(heldRequest == 2);
        await Task.WhenAll(first, second, ofTheWorker);
    }

    [Fact]
    public async Task A_plugin_that_was_stopped_twice_at_once_starts_again()
    {
        await using var rig = await Rig.ServingAsync("p100");

        await Task.WhenAll(rig.Plugin.StopAsync(CancellationToken.None), rig.Plugin.StopAsync(CancellationToken.None), rig.StartAsync());
        await rig.StartAsync();

        await rig.NextStateAsync();
        await rig.SendAsync(Rig.Socket(1, true));
        rig.Device.Face.On.Should().BeTrue();
    }

    [Fact]
    public async Task A_second_start_that_runs_after_a_stop_was_asked_for_leaves_nothing_running()
    {
        var egress = new HoldingEgress();
        await using var rig = new Rig([Rig.Simulate("p100")], egress: egress);
        using var stopAsked = new ManualResetEventSlim();
        var resumesAfterTheStop = new AsyncLocal<bool>(change =>
        {
            if (change is { ThreadContextChanged: true, CurrentValue: true })
            {
                stopAsked.Wait(TimeSpan.FromSeconds(15));
            }
        });
        var second = Task.CompletedTask;
        egress.BeforeNextClient = () =>
        {
            resumesAfterTheStop.Value = true;
            second = rig.StartAsync();
            resumesAfterTheStop.Value = false;
        };

        var first = rig.StartAsync();
        second.IsCompleted.Should().BeFalse();
        var stop = rig.Plugin.StopAsync(CancellationToken.None);
        stopAsked.Set();
        await Task.WhenAll(first, second, stop);

        egress.OpenClients.Should().Be(0);
    }

    [Fact]
    public async Task A_start_that_failed_can_be_repeated()
    {
        var egress = new HoldingEgress { BeforeNextClient = () => throw new InvalidOperationException("no client") };
        await using var rig = new Rig([Rig.Simulate("p100")], egress: egress);
        await rig.Invoking(r => r.StartAsync()).Should().ThrowAsync<InvalidOperationException>().WithMessage("no client");

        await rig.StartAsync();
        await rig.HasStateAsync();
        await rig.Plugin.StopAsync(CancellationToken.None);

        egress.OpenClients.Should().Be(0);
    }

    [Fact]
    public async Task An_unexpected_failure_at_one_address_ends_the_logins_at_the_others()
    {
        SimulatedDevice[] devices = [Rig.Simulate("p100"), Rig.Simulate("p100")];
        var egress = new HoldingEgress();
        var held = egress.Hold(1);
        egress.BreakNextAfter(held.Reached);
        await using var rig = new Rig(devices, broadcast: true, egress: egress);
        await rig.StartAsync();

        await held.Cancelled.WaitAsync(TimeSpan.FromSeconds(15));
        held.Release();
    }
}
