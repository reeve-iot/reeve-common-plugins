using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.Ntfy;

public sealed class NtfyPluginFactory : IPluginFactory, IConfigFlowFactory
{
    public const string TypeId = "ntfy";

    internal const string FormStepId = "step-form";

    internal const string PriorConfigKey = "__options_flow_prior__";

    internal const string ProbeTitle = "Reeve is connected";
    internal const string ProbeMessage = "Reeve will send its notifications to this topic.";

    public string PluginTypeId => TypeId;
    public string DisplayName => "ntfy";
    public string Description => "Sends notifications, workflow messages and system alerts to an ntfy topic.";
    public PluginCategory Category => PluginCategory.Output;

    public IReadOnlyList<string> RequestedPermissions { get; } = [PluginPermissions.HttpOutbound, PluginPermissions.Settings];

    public IReadOnlyList<string> RequestedHosts { get; } = ["*"];

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Fields;

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
        new NtfyPlugin(instanceId, config, host);

    private static readonly IReadOnlyCollection<PluginConfigField> Fields =
    [
        new(NtfySettings.ServerUrlKey, "Server URL", PluginConfigFieldType.Text, false, false, null,
            "The ntfy server, e.g. your own instance such as https://ntfy.example.com. Blank means https://ntfy.sh, or the saved server when editing."),
        new(NtfySettings.TopicKey, "Topic", PluginConfigFieldType.Text, false, false, null,
            "The topic to publish to: letters, digits, '-' and '_'. On ntfy.sh anyone who knows it can read it, so pick one that is hard to guess."),
        new(NtfySettings.AccessTokenKey, "Access token", PluginConfigFieldType.Password, false, true, null,
            "An ntfy access token (tk_…). Leave empty to publish anonymously, or use a username and password instead. When editing, blank keeps the saved credential unless you change the server."),
        new(NtfySettings.UsernameKey, "Username", PluginConfigFieldType.Text, false, false, null,
            "An ntfy username, used with the password when no access token is given."),
        new(NtfySettings.PasswordKey, "Password", PluginConfigFieldType.Password, false, true, null,
            "The password for the username above."),
        new(NtfySettings.ForwardSystemAlertsKey, "Forward system alerts", PluginConfigFieldType.Boolean, false, false, "true",
            "Also publish Reeve's warning, error and critical system alerts to this topic."),
    ];

    public ConfigFlowStep? StartStep => ConfigFlowStep.Form(
        id: FormStepId,
        title: "Connect an ntfy topic",
        fields: Fields,
        description:
            "Reeve publishes to one ntfy topic. Subscribe to the same topic in the ntfy app to receive the messages. " +
            "When you save, Reeve sends one quiet test message to check the server, topic and credentials. " +
            "When editing, blank fields keep their saved values; the test message is sent only when you enter a new " +
            "token, password or server, and a new server without a new credential is used anonymously. Untick Forward system alerts again if it was off: the edit form always shows it ticked. " +
            "The check runs with the permissions the plugin requests; use Send test once saved to check the instance as granted.");

    public async Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct) =>
        stepId == FormStepId
            ? await HandleFormAsync(answers, context, ct).ConfigureAwait(false)
            : new ConfigFlowResult.Error($"Unknown ntfy config-flow step '{stepId}'.");

    private static async Task<ConfigFlowResult> HandleFormAsync(
        IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
    {
        var entered = Fields
            .Where(f => f.Type != PluginConfigFieldType.Boolean)
            .Select(f => (f.Name, Value: f.Name == NtfySettings.PasswordKey
                ? Untrimmed(answers.GetValueOrDefault(f.Name))
                : Text(answers.GetValueOrDefault(f.Name))))
            .Where(f => f.Value is not null)
            .ToDictionary(f => f.Name, f => f.Value!, StringComparer.Ordinal);
        var forward = !bool.TryParse(answers.GetValueOrDefault(NtfySettings.ForwardSystemAlertsKey)?.ToString(), out var on) || on;

        var prior = context.PriorStepAnswers.GetValueOrDefault(PriorConfigKey);
        var plan = prior is null ? Create(entered) : Edit(entered, prior);
        if (plan.Error is { } refusal)
            return new ConfigFlowResult.Retry(refusal);

        if (!NtfySettings.TryParse(plan.Effective, out var settings, out var error))
            return new ConfigFlowResult.Retry(error!);

        var config = new Dictionary<string, object?>(plan.Stored.ToDictionary(kv => kv.Key, kv => (object?)kv.Value))
        {
            [NtfySettings.ForwardSystemAlertsKey] = forward ? "true" : "false",
        };
        if (!plan.Probe)
            return new ConfigFlowResult.Finish(config);

        var egress = context.HostServices.TryGet<IHttpEgress>();
        if (egress is null)
            return new ConfigFlowResult.Error(NtfyPlugin.MissingEgress);

        using var client = NtfyPublisher.CreateClient(egress);
        var result = await NtfyPublisher.PublishAsync(
            client,
            settings!,
            new NtfyMessage(settings!.Topic, ProbeMessage, ProbeTitle, NtfyPriority.Min, ["white_check_mark"]),
            ct).ConfigureAwait(false);

        return result.Success
            ? new ConfigFlowResult.Finish(config)
            : new ConfigFlowResult.Retry($"The test message was not accepted. {result.Error}");
    }

    private sealed record Plan(
        Dictionary<string, string> Effective, Dictionary<string, string> Stored, bool Probe, string? Error = null);

    private static Plan Create(Dictionary<string, string> entered)
    {
        var stored = Fields
            .Where(f => f.Type != PluginConfigFieldType.Boolean)
            .ToDictionary(f => f.Name, f => entered.GetValueOrDefault(f.Name) ?? string.Empty, StringComparer.Ordinal);
        if (stored[NtfySettings.ServerUrlKey].Length == 0)
            stored[NtfySettings.ServerUrlKey] = NtfySettings.DefaultServerUrl;
        return new Plan(stored, stored, Probe: true);
    }

    private static Plan Edit(Dictionary<string, string> entered, IReadOnlyDictionary<string, object?> prior)
    {
        var stored = new Dictionary<string, string>(entered, StringComparer.Ordinal);
        var newToken = entered.ContainsKey(NtfySettings.AccessTokenKey);
        var newPassword = entered.ContainsKey(NtfySettings.PasswordKey);
        if (entered.ContainsKey(NtfySettings.UsernameKey) && !newPassword && !newToken)
            return new Plan(stored, stored, false, "Enter the password again with a new username.");

        var savedServer = Text(prior.GetValueOrDefault(NtfySettings.ServerUrlKey)) ?? NtfySettings.DefaultServerUrl;
        var newServer = entered.TryGetValue(NtfySettings.ServerUrlKey, out var server) && !SameServer(server, savedServer);

        ClearSupersededCredentials(stored, entered, newToken, newPassword, newServer);

        var effective = BuildEffective(stored, prior, newPassword);

        var probe = newToken || newPassword || newServer;
        if (!probe)
            foreach (var key in CredentialKeys)
                effective.Remove(key);
        return new Plan(effective, stored, probe);
    }

    private static readonly string[] CredentialKeys = [NtfySettings.AccessTokenKey, NtfySettings.UsernameKey, NtfySettings.PasswordKey];

    private static void ClearSupersededCredentials(
        Dictionary<string, string> stored, Dictionary<string, string> entered, bool newToken, bool newPassword, bool newServer)
    {
        if (newToken && !entered.ContainsKey(NtfySettings.UsernameKey) && !newPassword)
            (stored[NtfySettings.UsernameKey], stored[NtfySettings.PasswordKey]) = (string.Empty, string.Empty);
        else if (newPassword && !newToken)
            stored[NtfySettings.AccessTokenKey] = string.Empty;
        else if (newServer && !newToken && !newPassword)
            foreach (var key in CredentialKeys)
                stored[key] = string.Empty;
    }

    private static Dictionary<string, string> BuildEffective(
        Dictionary<string, string> stored, IReadOnlyDictionary<string, object?> prior, bool newPassword)
    {
        var effective = new Dictionary<string, string>(stored, StringComparer.Ordinal);
        foreach (var key in new[] { NtfySettings.ServerUrlKey, NtfySettings.TopicKey })
            if (!effective.ContainsKey(key) && Text(prior.GetValueOrDefault(key)) is { } kept)
                effective[key] = kept;
        if (newPassword && !effective.ContainsKey(NtfySettings.UsernameKey) && Text(prior.GetValueOrDefault(NtfySettings.UsernameKey)) is { } username)
            effective[NtfySettings.UsernameKey] = username;
        return effective;
    }

    private static bool SameServer(string entered, string saved) =>
        Uri.TryCreate(entered, UriKind.Absolute, out var a) && Uri.TryCreate(saved, UriKind.Absolute, out var b)
        && string.Equals(a.AbsoluteUri.TrimEnd('/'), b.AbsoluteUri.TrimEnd('/'), StringComparison.Ordinal);

    private static string? Untrimmed(object? value) =>
        value?.ToString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static string? Text(object? value) =>
        value?.ToString() is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
}
