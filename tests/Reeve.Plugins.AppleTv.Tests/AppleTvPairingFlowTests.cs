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

        public Task<(int Port, string Name)> FindAsync(string host, CancellationToken cancellationToken) =>
            throw new AppleTvUnreachableException("No Apple TV answers.");

        public Task<IPinPairing> StartCompanionAsync(string host, int port, CancellationToken cancellationToken) => Start($"companion {host}:{port}");

        public Task<IPinPairing> StartAirPlayAsync(string host, int port, CancellationToken cancellationToken) =>
            AirPlayOff ? throw new AppleTvUnreachableException("AirPlay is off.") : Start($"airplay {host}:{port}");

        private Task<IPinPairing> Start(string what)
        {
            Started.Add(what);
            return Task.FromResult<IPinPairing>(new Pairing());
        }

        private sealed class Pairing : IPinPairing
        {
            public Task<HapCredentials> FinishAsync(int pin, CancellationToken cancellationToken) =>
                Task.FromResult(new HapCredentials([1], [2], "tv-1"u8.ToArray(), [4]));

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
        step.Description.Should().Be("AirPlay is off.");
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
