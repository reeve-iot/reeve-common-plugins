using System.Text.Json;
using AppleTvControlLibrary.Auth;
using AwesomeAssertions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Plugins.AppleTv.Links;
using Reeve.Plugins.AppleTv.Pairing;
using Reeve.Plugins.AppleTv.Support;
using Xunit;

namespace Reeve.Plugins.AppleTv.Tests;

public sealed class AppleTvPairingFlowTests
{
    private sealed class FakePairer : IAppleTvPairer
    {
        public List<string> Started { get; } = [];

        public bool AirPlayOff { get; init; }

        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<(int Port, string Name)> FindAsync(string host, CancellationToken cancellationToken) =>
            throw new AppleTvUnreachableException("No Apple TV answers.");

        public Func<Task> BeforeThePin { get; set; } = () => Task.CompletedTask;

        public async Task<IPinPairing> StartCompanionAsync(string host, int port, CancellationToken cancellationToken)
        {
            await BeforeThePin();
            return await Start($"companion {host}:{port}");
        }

        public Task<IPinPairing> StartAirPlayAsync(string host, int port, CancellationToken cancellationToken) =>
            AirPlayOff ? throw new AppleTvUnreachableException("AirPlay is off.") : Start($"airplay {host}:{port}");

        private Task<IPinPairing> Start(string what)
        {
            Started.Add(what);
            return Task.FromResult<IPinPairing>(new Pairing(Closed));
        }

        private sealed class Pairing(TaskCompletionSource closed) : IPinPairing
        {
            public Task<HapCredentials> FinishAsync(int pin, CancellationToken cancellationToken) =>
                Task.FromResult(new HapCredentials([1], [2], "tv-1"u8.ToArray(), [4]));

            public ValueTask DisposeAsync()
            {
                closed.TrySetResult();
                return ValueTask.CompletedTask;
            }
        }
    }

    private static PairingRun Run(FakePairer pairer, ObservedHost host, params (string Key, object? Value)[] answers) =>
        new(new AppleTvPluginFactory { Pairer = pairer }, host, answers.ToDictionary(a => a.Key, a => a.Value));

    [Theory]
    [InlineData("two words", "49153")]
    [InlineData("192.0.2.20", "0")]
    [InlineData("192.0.2.20", null)]
    public async Task A_wrong_answer_or_an_Apple_TV_that_does_not_answer_can_be_corrected(string host, string? port)
    {
        using var services = new ObservedHost();
        var pairer = new FakePairer();

        var result = await Run(pairer, services, ("host", host), ("companionPort", port)).StartAsync();

        result.Should().BeOfType<ConfigFlowResult.Retry>();
        pairer.Started.Should().BeEmpty();
    }

    [Fact]
    public async Task Answers_as_JSON_values_pair_with_one_PIN_when_now_playing_is_off()
    {
        using var services = new ObservedHost();
        var pairer = new FakePairer();
        var run = Run(pairer, services,
            ("host", JsonElement.Parse("\"192.0.2.20\"")), ("companionPort", JsonElement.Parse("49160")), ("nowPlaying", JsonElement.Parse("false")));
        await run.StartAsync();

        var result = await run.EnterAsync(AppleTvPluginFactory.CompanionPinStepId, "1234");

        var config = PairingRun.ConfigOf(result);
        config.Should().Contain("deviceId", "tv-1").And.Contain("companionPort", "49160").And.Contain("airPlayCredentials", "");
        pairer.Started.Should().Equal("companion 192.0.2.20:49160");
        AppleTvSettings.TryParse(config, out var settings, out _).Should().BeTrue();
        settings!.AirPlayCredentials.Should().BeNull();
    }

    [Fact]
    public async Task An_Apple_TV_without_AirPlay_returns_to_the_first_step_with_the_reason()
    {
        using var services = new ObservedHost();
        var run = Run(new FakePairer { AirPlayOff = true }, services, ("host", "192.0.2.20"), ("companionPort", "49160"));
        await run.StartAsync();

        var result = await run.EnterAsync(AppleTvPluginFactory.CompanionPinStepId, "1234");

        var step = result.Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step;
        step.Id.Should().Be(AppleTvPluginFactory.DeviceStepId);
        step.Description.Should().StartWith("AirPlay is off.").And.Contain("Remove it there");
    }

    [Fact]
    public async Task A_pairing_nobody_finishes_expires_and_closes_its_connection()
    {
        using var services = new ObservedHost();
        var pairer = new FakePairer();
        var factory = new AppleTvPluginFactory { Pairer = pairer, Flows = new PairingFlows { Lifetime = TimeSpan.FromMilliseconds(1) } };
        var run = new PairingRun(factory, services, new() { ["host"] = "192.0.2.20", ["companionPort"] = "49160" });

        await run.StartAsync();

        await pairer.Closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        (await run.EnterAsync(AppleTvPluginFactory.CompanionPinStepId, "1234")).Should().BeOfType<ConfigFlowResult.Error>();
    }

    [Fact]
    public async Task A_PIN_shown_after_its_pairing_ended_is_closed_at_once()
    {
        var pairer = new FakePairer();
        var flow = new PairingFlow("192.0.2.20", 49160, 7000);
        await flow.DisposeAsync();

        var act = () => flow.StartCompanionAsync(pairer, CancellationToken.None);

        await act.Should().ThrowAsync<AppleTvUnreachableException>().WithMessage("*took too long*");
        pairer.Closed.Task.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task A_setup_abandoned_before_the_PIN_appears_closes_the_pairing_at_once()
    {
        using var services = new ObservedHost();
        var pairer = new FakePairer();
        var run = Run(pairer, services, ("host", "192.0.2.20"), ("companionPort", "49160"));
        pairer.BeforeThePin = () => run.AbandonAsync().AsTask();

        var result = await run.StartAsync();

        result.Should().BeOfType<ConfigFlowResult.Retry>();
        pairer.Closed.Task.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task A_lost_AirPlay_step_says_that_the_remote_control_stays_paired()
    {
        using var services = new ObservedHost();
        var run = Run(new FakePairer(), services, ("host", "192.0.2.20"), ("companionPort", "49160"));
        await run.StartAsync();
        await run.EnterAsync(AppleTvPluginFactory.CompanionPinStepId, "1234");
        await run.AbandonAsync();

        var result = await run.EnterAsync(AppleTvPluginFactory.AirPlayPinStepId, "1234");

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("Remotes and Devices");
    }

    [Theory]
    [InlineData("")]
    [InlineData("12")]
    [InlineData("12a4")]
    public async Task A_PIN_that_is_not_four_digits_is_asked_for_again(string pin)
    {
        using var services = new ObservedHost();
        var run = Run(new FakePairer(), services, ("host", "192.0.2.20"), ("companionPort", "49160"));
        await run.StartAsync();

        (await run.EnterAsync(AppleTvPluginFactory.CompanionPinStepId, pin)).Should().BeOfType<ConfigFlowResult.Retry>();
    }

    [Fact]
    public async Task A_PIN_for_a_pairing_this_process_does_not_know_starts_over()
    {
        using var services = new ObservedHost();
        var run = Run(new FakePairer(), services, ("host", "192.0.2.20"), ("companionPort", "49160"));
        await run.StartAsync();
        await run.AbandonAsync();

        (await run.EnterAsync(AppleTvPluginFactory.CompanionPinStepId, "1234")).Should().BeOfType<ConfigFlowResult.Error>();
    }
}
