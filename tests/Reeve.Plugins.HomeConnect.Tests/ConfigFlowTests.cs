using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.HomeConnect.Tests;

public sealed class ConfigFlowTests
{
    private static Dictionary<string, object?> Application(string? secret = HomeConnectSimulator.ClientSecret, string region = "world") => new()
    {
        [HomeConnectSettings.RegionKey] = region,
        [HomeConnectSettings.ClientIdKey] = HomeConnectSimulator.ClientId,
        [HomeConnectSettings.ClientSecretKey] = secret,
    };

    private sealed class Flow : IAsyncDisposable
    {
        private readonly Dictionary<string, IReadOnlyDictionary<string, object?>> _prior = [];

        private Flow(HomeConnectSimulator simulator)
        {
            (Simulator, Factory) = (simulator, new HomeConnectPluginFactory { Clock = Clock });
            Host = new FakePluginHostServices().With<IHttpEgress>(new LoopbackEgress(simulator.Address));
        }

        public HomeConnectSimulator Simulator { get; }
        public ManualClock Clock { get; } = new();
        public HomeConnectPluginFactory Factory { get; set; }
        public FakePluginHostServices Host { get; }

        public static async Task<Flow> StartAsync(Dictionary<string, object?>? saved = null)
        {
            var flow = new Flow(await HomeConnectSimulator.StartAsync("Washer"));
            if (saved is not null)
            {
                flow._prior[OptionsFlow.PriorAnswersKey] = saved;
            }

            return flow;
        }

        public Task<ConfigFlowResult> SubmitAsync(string step, Dictionary<string, object?>? answers = null)
        {
            var task = Factory.SubmitAsync(step, answers ?? [], new ConfigFlowContext
            {
                FlowId = "flow-1", UserId = Guid.NewGuid(), PluginTypeId = Factory.PluginTypeId,
                PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(_prior), HostServices = Host,
            }, CancellationToken.None);
            if (answers is not null)
            {
                _prior[step] = answers;
            }

            return task;
        }

        public Task<ConfigFlowResult> PollAsync()
        {
            Clock.Advance(TimeSpan.FromSeconds(6));
            return SubmitAsync(HomeConnectPluginFactory.SignInStepId);
        }

        public async ValueTask DisposeAsync()
        {
            Host.Dispose();
            await Simulator.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_owner_signs_in_with_a_code_and_the_secret_is_proved_before_the_instance_is_saved()
    {
        await using var flow = await Flow.StartAsync();

        var step = (await flow.SubmitAsync(HomeConnectPluginFactory.ApplicationStepId, Application()))
            .Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step;
        step.Mode.Should().Be(ConfigFlowStepMode.Polling);
        step.Description.Should().Contain("https://verify.example/device").And.Contain(HomeConnectSimulator.UserCode);
        (await flow.PollAsync()).Should().BeOfType<ConfigFlowResult.Poll>();

        flow.Simulator.SignInAnswer = null;
        var config = (await flow.PollAsync()).Should().BeOfType<ConfigFlowResult.Finish>().Which.FinalConfig;

        config[HomeConnectSettings.RefreshTokenKey].Should().Be(flow.Simulator.CurrentRefreshToken);
        flow.Simulator.Received.Last().Body.Should().Contain("grant_type=refresh_token");
        HomeConnectSettings.TryRead(config.ToDictionary(field => field.Key, field => field.Value!.ToString()!), out _, out _)
            .Should().BeTrue();
        flow.Factory.ConfigurationSchema.Where(field => field.Sensitive).Select(field => field.Name)
            .Should().BeEquivalentTo(HomeConnectSettings.SecretKeys);
    }

    [Fact]
    public async Task The_code_is_not_asked_for_more_often_than_Home_Connect_allows()
    {
        await using var flow = await Flow.StartAsync();
        await flow.SubmitAsync(HomeConnectPluginFactory.ApplicationStepId, Application());

        await flow.SubmitAsync(HomeConnectPluginFactory.SignInStepId);
        flow.Simulator.Count("POST", "/security/oauth/token").Should().Be(0);
        flow.Simulator.SignInAnswer = "slow_down";
        await flow.PollAsync();
        await flow.PollAsync();
        flow.Simulator.Count("POST", "/security/oauth/token").Should().Be(1);
        await flow.PollAsync();

        flow.Simulator.Count("POST", "/security/oauth/token").Should().Be(2);
    }

    [Theory]
    [InlineData("access_denied", "denied")]
    [InlineData("expired_token", "expired")]
    public async Task A_refused_or_expired_code_goes_back_to_the_application(string answer, string told)
    {
        await using var flow = await Flow.StartAsync();
        await flow.SubmitAsync(HomeConnectPluginFactory.ApplicationStepId, Application());
        flow.Simulator.SignInAnswer = answer;

        (await flow.PollAsync()).Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step.Should().Match<ConfigFlowStep>(step =>
            step.Id == HomeConnectPluginFactory.ApplicationStepId && step.Description!.Contains(told));
    }

    [Fact]
    public async Task A_wrong_client_secret_shows_during_the_setup_and_not_a_day_later()
    {
        await using var flow = await Flow.StartAsync();
        await flow.SubmitAsync(HomeConnectPluginFactory.ApplicationStepId, Application("wrong"));
        flow.Simulator.SignInAnswer = null;

        (await flow.PollAsync()).Should().BeOfType<ConfigFlowResult.NextStep>()
            .Which.Step.Description.Should().Contain("client secret").And.NotContain("wrong");
    }

    [Fact]
    public async Task A_busy_sign_in_server_does_not_end_the_setup_while_the_code_is_valid()
    {
        await using var flow = await Flow.StartAsync();
        await flow.SubmitAsync(HomeConnectPluginFactory.ApplicationStepId, Application());
        flow.Simulator.SignInAnswer = null;
        flow.Simulator.Fail = _ => new SimulatedError(429, "429", "Too many requests", RetryAfter: 20);
        (await flow.PollAsync()).Should().BeOfType<ConfigFlowResult.Poll>();
        flow.Simulator.Fail = _ => null;

        (await flow.PollAsync()).Should().BeOfType<ConfigFlowResult.Poll>("the server asked to wait 20 seconds");
        flow.Simulator.Count("POST", "/security/oauth/token").Should().Be(1);
        await flow.PollAsync();
        await flow.PollAsync();

        (await flow.PollAsync()).Should().BeOfType<ConfigFlowResult.Finish>();
    }

    [Fact]
    public async Task A_failed_check_of_the_secret_is_repeated_without_a_new_sign_in()
    {
        await using var flow = await Flow.StartAsync();
        await flow.SubmitAsync(HomeConnectPluginFactory.ApplicationStepId, Application());
        flow.Simulator.SignInAnswer = null;
        flow.Simulator.RefreshIsUnavailable = true;
        (await flow.PollAsync()).Should().BeOfType<ConfigFlowResult.Poll>();
        flow.Simulator.RefreshIsUnavailable = false;

        (await flow.PollAsync()).Should().BeOfType<ConfigFlowResult.Finish>();

        flow.Simulator.Received.Count(request => request.Body.Contains("grant_type=device_code")).Should().Be(1);
    }

    [Fact]
    public async Task A_check_of_the_secret_that_never_succeeds_ends_with_the_reason()
    {
        await using var flow = await Flow.StartAsync();
        await flow.SubmitAsync(HomeConnectPluginFactory.ApplicationStepId, Application());
        flow.Simulator.SignInAnswer = null;
        flow.Simulator.RefreshIsUnavailable = true;
        await flow.PollAsync();

        flow.Clock.Advance(TimeSpan.FromMinutes(6));

        (await flow.PollAsync()).Should().BeOfType<ConfigFlowResult.NextStep>()
            .Which.Step.Description.Should().Contain("HTTP 503");
    }

    [Fact]
    public async Task An_unknown_client_id_is_refused_on_the_form()
    {
        await using var flow = await Flow.StartAsync();
        var answers = Application();
        answers[HomeConnectSettings.ClientIdKey] = "somebody-else";

        (await flow.SubmitAsync(HomeConnectPluginFactory.ApplicationStepId, answers))
            .Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("not registered");
    }

    [Theory]
    [InlineData("world", typeof(ConfigFlowResult.Retry))]
    [InlineData("simulator", typeof(ConfigFlowResult.NextStep))]
    public async Task Only_the_simulated_appliances_need_no_secret(string region, Type expected)
    {
        await using var flow = await Flow.StartAsync();

        (await flow.SubmitAsync(HomeConnectPluginFactory.ApplicationStepId, Application(null, region))).Should().BeOfType(expected);
    }

    [Fact]
    public async Task Signing_in_again_keeps_the_saved_secret_and_lets_the_instance_prove_it()
    {
        await using var flow = await Flow.StartAsync(Application(OptionsFlow.RedactedValue));
        await flow.SubmitAsync(HomeConnectPluginFactory.ApplicationStepId, Application(null));
        flow.Simulator.SignInAnswer = null;

        var config = (await flow.PollAsync()).Should().BeOfType<ConfigFlowResult.Finish>().Which.FinalConfig;

        config[HomeConnectSettings.ClientSecretKey].Should().Be(OptionsFlow.RedactedValue);
        config[HomeConnectSettings.AccessTokenKey].Should().Be("", "the instance then renews the sign-in at once");
    }

    [Fact]
    public async Task The_saved_secret_is_not_kept_for_another_application()
    {
        var saved = Application(OptionsFlow.RedactedValue);
        saved[HomeConnectSettings.ClientIdKey] = "the-application-before";
        await using var flow = await Flow.StartAsync(saved);

        (await flow.SubmitAsync(HomeConnectPluginFactory.ApplicationStepId, Application(null)))
            .Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("client secret");
    }

    [Fact]
    public async Task A_flow_that_lost_its_code_shows_a_new_one()
    {
        await using var flow = await Flow.StartAsync();
        await flow.SubmitAsync(HomeConnectPluginFactory.ApplicationStepId, Application());
        flow.Factory = new HomeConnectPluginFactory { Clock = flow.Clock };

        (await flow.PollAsync()).Should().BeOfType<ConfigFlowResult.NextStep>()
            .Which.Step.Id.Should().Be(HomeConnectPluginFactory.SignInStepId);
    }
}
