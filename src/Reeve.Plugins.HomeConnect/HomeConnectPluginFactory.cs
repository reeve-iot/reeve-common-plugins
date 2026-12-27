using System.Collections.Concurrent;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect;

public sealed class HomeConnectPluginFactory : IPluginFactory, IConfigFlowFactory
{
    internal const string ApplicationStepId = "application";
    internal const string SignInStepId = "sign-in";

    private const int PollMilliseconds = 2000;

    private static readonly TimeSpan SlowDown = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, PendingSignIn> _pending = new(StringComparer.Ordinal);

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public string PluginTypeId => "home-connect";
    public string DisplayName => "Home Connect";

    public string Description =>
        "Connects Bosch, Siemens, Neff, Gaggenau and other Home Connect appliances through the official cloud API, with an "
      + "application you register yourself. One instance is one Home Connect account.";

    public PluginCategory Category => PluginCategory.Input;

    public IReadOnlyList<string> RequestedPermissions { get; } = [PluginPermissions.HttpOutbound, PluginPermissions.Settings];

    public IReadOnlyList<string> RequestedHosts { get; } = HomeConnectRegion.All.Select(region => region.Api.Host).ToArray();

    private static readonly PluginConfigField RegionField = new(
        HomeConnectSettings.RegionKey, "Region", PluginConfigFieldType.Select, Required: true, Sensitive: false,
        DefaultValue: HomeConnectRegion.World.Id, "Where the Home Connect account belongs.")
    {
        Options = HomeConnectRegion.All.Select(region => new PluginConfigFieldOption(region.Id, region.Label)).ToArray(),
    };

    private static readonly PluginConfigField ClientIdField = new(
        HomeConnectSettings.ClientIdKey, "Client ID", PluginConfigFieldType.Text, Required: true, Sensitive: false,
        DefaultValue: null, "From your own application at developer.home-connect.com, registered with the OAuth flow 'Device Flow'.");

    private static readonly PluginConfigField ClientSecretField = new(
        HomeConnectSettings.ClientSecretKey, "Client secret", PluginConfigFieldType.Password, Required: false, Sensitive: true,
        DefaultValue: null, "From the same application. Leave it empty to keep the saved one, or for the simulated appliances.");

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema { get; } =
    [
        RegionField,
        ClientIdField,
        ClientSecretField,
        new(HomeConnectSettings.RefreshTokenKey, "Refresh token", PluginConfigFieldType.Password, Required: true, Sensitive: true,
            DefaultValue: null, "Filled in by the sign-in."),
        new(HomeConnectSettings.AccessTokenKey, "Access token", PluginConfigFieldType.Password, Required: false, Sensitive: true,
            DefaultValue: null, "Filled in by the sign-in."),
        new(HomeConnectSettings.AccessTokenExpiresKey, "Access token valid until", PluginConfigFieldType.Text, Required: false,
            Sensitive: false, DefaultValue: null, "Filled in by the sign-in."),
    ];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new HomeConnectPlugin(instanceId, config, host);

    public ConfigFlowStep? StartStep => ApplicationStep(null);

    private static ConfigFlowStep ApplicationStep(string? problem) => ConfigFlowStep.Form(
        ApplicationStepId, "Your Home Connect application", [RegionField, ClientIdField, ClientSecretField],
        problem ?? "Register an application of your own at developer.home-connect.com with the OAuth flow 'Device Flow', "
                 + "and enter its client ID and secret.");

    private static ConfigFlowStep SignInStep(DeviceAuthorization authorization) => ConfigFlowStep.Polling(
        SignInStepId, "Sign in to Home Connect", PollMilliseconds,
        $"Open {authorization.VerificationUri} in a browser on any device, check that it shows the code {authorization.UserCode} "
      + "or enter it, and sign in with your Home Connect account. This page goes on by itself.", allowBack: true);

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(answers);
        ArgumentNullException.ThrowIfNull(context);
        if (context.HostServices.TryGet<IHttpEgress>() is not { } egress)
        {
            return new ConfigFlowResult.Error("The plugin needs the 'http.outbound' permission to reach Home Connect.");
        }

        using var http = egress.CreateHttpClient(new PluginHttpClientOptions { Timeout = HomeConnectPlugin.HttpTimeout });
        return stepId switch
        {
            ApplicationStepId => await SubmitApplicationAsync(answers, context, http, ct).ConfigureAwait(false),
            SignInStepId => await SubmitSignInAsync(context, http, ct).ConfigureAwait(false),
            _ => new ConfigFlowResult.Error($"Unknown Home Connect step '{stepId}'."),
        };
    }

    public ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
    {
        _pending.TryRemove(flowId, out _);
        return ValueTask.CompletedTask;
    }

    private async Task<ConfigFlowResult> SubmitApplicationAsync(
        IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, HttpClient http, CancellationToken ct)
    {
        _pending.TryRemove(context.FlowId, out _);
        var application = Application.Read(answers, context);
        if (application.Problem is { } problem)
        {
            return new ConfigFlowResult.Retry(problem);
        }

        try
        {
            return new ConfigFlowResult.NextStep(await BeginSignInAsync(application, context.FlowId, http, ct).ConfigureAwait(false));
        }
        catch (HomeConnectException ex)
        {
            return new ConfigFlowResult.Retry(ex.Message);
        }
    }

    private async Task<ConfigFlowStep> BeginSignInAsync(Application application, string flowId, HttpClient http, CancellationToken ct)
    {
        var authorization = await Authorization(application, http).RequestDeviceCodeAsync(application.ClientId, ct).ConfigureAwait(false);
        _pending[flowId] = new PendingSignIn(authorization, Clock.GetUtcNow() + authorization.Interval, authorization.Interval);
        return SignInStep(authorization);
    }

    private async Task<ConfigFlowResult> SubmitSignInAsync(ConfigFlowContext context, HttpClient http, CancellationToken ct)
    {
        if (!context.PriorStepAnswers.TryGetValue(ApplicationStepId, out var answers))
        {
            return new ConfigFlowResult.Error("The application was lost. Start again.");
        }

        var application = Application.Read(answers, context);
        try
        {
            return _pending.TryGetValue(context.FlowId, out var pending)
                ? await ContinueSignInAsync(application, pending, context.FlowId, http, ct).ConfigureAwait(false)
                : new ConfigFlowResult.NextStep(await BeginSignInAsync(application, context.FlowId, http, ct).ConfigureAwait(false));
        }
        catch (HomeConnectException ex) when (ex.Failure is HomeConnectFailure.Unreachable or HomeConnectFailure.RateLimited
            && _pending.TryGetValue(context.FlowId, out var waiting) && Clock.GetUtcNow() < waiting.Authorization.Expires)
        {
            _pending[context.FlowId] = waiting with { AskAt = Clock.GetUtcNow() + (ex.RetryAfter ?? waiting.Interval) };
            return new ConfigFlowResult.Poll(SignInStepId, PollMilliseconds);
        }
        catch (HomeConnectException ex)
        {
            return StartOver(context.FlowId, ex.Message);
        }
    }

    private async Task<ConfigFlowResult> ContinueSignInAsync(
        Application application, PendingSignIn pending, string flowId, HttpClient http, CancellationToken ct)
    {
        var now = Clock.GetUtcNow();
        if (pending.Granted is null && now >= pending.Authorization.Expires)
        {
            return StartOver(flowId, "Nobody signed in before the code expired. Continue to get a new one.");
        }

        if (now < pending.AskAt && now < pending.Authorization.Expires)
        {
            return new ConfigFlowResult.Poll(SignInStepId, PollMilliseconds);
        }

        _pending[flowId] = pending = pending with { AskAt = now + pending.Interval };
        if (pending.Granted is { } granted)
        {
            return await FinishAsync(application, granted, flowId, http, ct).ConfigureAwait(false);
        }

        var (answer, signIn) = await Authorization(application, http)
            .AskForTokensAsync(application.ClientId, pending.Authorization.DeviceCode, ct).ConfigureAwait(false);
        switch (answer)
        {
            case SignInAnswer.Granted:
                _pending[flowId] = pending with { Granted = signIn };
                return await FinishAsync(application, signIn!, flowId, http, ct).ConfigureAwait(false);
            case SignInAnswer.SlowDown:
                var slower = pending.Interval + SlowDown;
                _pending[flowId] = pending with { Interval = slower, AskAt = now + slower };
                return new ConfigFlowResult.Poll(SignInStepId, PollMilliseconds);
            case SignInAnswer.Denied:
                return StartOver(flowId, "Home Connect says that the access was denied. Continue to try again.");
            case SignInAnswer.Expired:
                return StartOver(flowId, "Nobody signed in before the code expired. Continue to get a new one.");
            default:
                return new ConfigFlowResult.Poll(SignInStepId, PollMilliseconds);
        }
    }

    private async Task<ConfigFlowResult> FinishAsync(
        Application application, HomeConnectSignIn signIn, string flowId, HttpClient http, CancellationToken ct)
    {
        if (application.SecretIsKept)
        {
            signIn = signIn with { AccessToken = "" };
        }
        else if (application.ClientSecret.Length > 0)
        {
            signIn = await Authorization(application, http)
                .RefreshAsync(application.ClientId, application.ClientSecret, signIn.RefreshToken, ct).ConfigureAwait(false);
        }

        _pending.TryRemove(flowId, out _);
        return new ConfigFlowResult.Finish(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [HomeConnectSettings.RegionKey] = application.Region!.Id,
            [HomeConnectSettings.ClientIdKey] = application.ClientId,
            [HomeConnectSettings.ClientSecretKey] = application.SecretIsKept ? OptionsFlow.RedactedValue : application.ClientSecret,
            [HomeConnectSettings.RefreshTokenKey] = signIn.RefreshToken,
            [HomeConnectSettings.AccessTokenKey] = signIn.AccessToken,
            [HomeConnectSettings.AccessTokenExpiresKey] = signIn.ExpiresText,
        });
    }

    private ConfigFlowResult.NextStep StartOver(string flowId, string problem)
    {
        _pending.TryRemove(flowId, out _);
        return new ConfigFlowResult.NextStep(ApplicationStep(problem));
    }

    private HomeConnectAuthorization Authorization(Application application, HttpClient http)
        => new(http, application.Region!.Api, Clock);

    private sealed record PendingSignIn(DeviceAuthorization Authorization, DateTimeOffset AskAt, TimeSpan Interval)
    {
        public HomeConnectSignIn? Granted { get; init; }

        public override string ToString() => $"pending sign-in, {Authorization}";
    }

    private sealed record Application(HomeConnectRegion? Region, string ClientId, string ClientSecret, bool SecretIsKept)
    {
        public string? Problem
            => Region is null
                ? "Choose the region of your Home Connect account."
                : HomeConnectSettings.ApplicationProblem(Region, ClientId, SecretIsKept ? OptionsFlow.RedactedValue : ClientSecret);

        public static Application Read(IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context)
        {
            static string Text(IReadOnlyDictionary<string, object?>? values, string key)
                => values?.GetValueOrDefault(key)?.ToString()?.Trim() ?? "";

            var saved = context.PriorStepAnswers.GetValueOrDefault(OptionsFlow.PriorAnswersKey);
            var (region, clientId, secret) = (
                Text(answers, HomeConnectSettings.RegionKey), Text(answers, HomeConnectSettings.ClientIdKey),
                Text(answers, HomeConnectSettings.ClientSecretKey));
            var untouched = secret.Length == 0 || secret == OptionsFlow.RedactedValue;
            var kept = untouched && Text(saved, HomeConnectSettings.ClientSecretKey).Length > 0
                && Text(saved, HomeConnectSettings.ClientIdKey) == clientId
                && Text(saved, HomeConnectSettings.RegionKey) == region;
            return new Application(HomeConnectRegion.Find(region), clientId, untouched ? "" : secret, kept);
        }

        public override string ToString() => $"application in region {Region?.Id}";
    }
}
