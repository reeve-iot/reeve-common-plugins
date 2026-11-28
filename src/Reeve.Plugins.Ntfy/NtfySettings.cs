using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace Reeve.Plugins.Ntfy;

internal sealed partial record NtfySettings(Uri ServerUri, string Topic, AuthenticationHeaderValue? Authorization)
{
    public const string ServerUrlKey = "ServerUrl";
    public const string TopicKey = "Topic";
    public const string AccessTokenKey = "AccessToken";
    public const string UsernameKey = "Username";
    public const string PasswordKey = "Password";
    public const string ForwardSystemAlertsKey = "ForwardSystemAlerts";

    public const string DefaultServerUrl = "https://ntfy.sh";

    [GeneratedRegex("^[-_A-Za-z0-9]{1,64}$")]
    private static partial Regex TopicRegex();

    public static bool IsValidTopic(string? topic) => topic is not null && TopicRegex().IsMatch(topic);

    public static bool TryParse(Func<string, string?> read, out NtfySettings? settings, out string? error)
    {
        settings = null;

        var serverUrl = Trimmed(read(ServerUrlKey)) ?? DefaultServerUrl;
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var serverUri)
            || (serverUri.Scheme != Uri.UriSchemeHttp && serverUri.Scheme != Uri.UriSchemeHttps))
        {
            error = "Server URL must be an absolute http:// or https:// URL, e.g. https://ntfy.sh.";
            return false;
        }

        if (!string.IsNullOrEmpty(serverUri.UserInfo) || !string.IsNullOrEmpty(serverUri.Query) || !string.IsNullOrEmpty(serverUri.Fragment))
        {
            error = "Server URL must not carry credentials, a query or a fragment. Put credentials in the token or username fields.";
            return false;
        }

        var topic = Trimmed(read(TopicKey));
        if (!IsValidTopic(topic))
        {
            error = "Topic is required and may contain only letters, digits, '-' and '_' (at most 64 characters).";
            return false;
        }

        var token = Trimmed(read(AccessTokenKey));
        var username = Trimmed(read(UsernameKey));
        var password = read(PasswordKey);
        if (string.IsNullOrWhiteSpace(password)) password = null;
        if (password is not null && password != password.Trim())
        {
            error = "A password must not begin or end with a space: Reeve stores it trimmed.";
            return false;
        }

        AuthenticationHeaderValue? authorization = null;
        if (token is not null)
        {
            if (username is not null || password is not null)
            {
                error = "Use either an access token or a username and password, not both.";
                return false;
            }

            if (token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                error = "An access token must be a single word, with no spaces or line breaks.";
                return false;
            }

            authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        else if (username is not null || password is not null)
        {
            if (username is null || password is null)
            {
                error = "A username needs a password, and a password needs a username.";
                return false;
            }

            if (username.Contains(':'))
            {
                error = "A username must not contain ':'.";
                return false;
            }

            authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
        }

        settings = new NtfySettings(serverUri, topic!, authorization);
        error = null;
        return true;
    }

    public static bool TryParse(IReadOnlyDictionary<string, string> config, out NtfySettings? settings, out string? error) =>
        TryParse(key => config.TryGetValue(key, out var value) ? value : null, out settings, out error);

    public static bool TryParse(IReadOnlyDictionary<string, object?> answers, out NtfySettings? settings, out string? error) =>
        TryParse(key => answers.TryGetValue(key, out var value) ? value?.ToString() : null, out settings, out error);

    public static bool ForwardsSystemAlerts(string? stored) => !bool.TryParse(Trimmed(stored), out var forward) || forward;

    public Uri PublishUri => new(ServerUri.AbsoluteUri.TrimEnd('/') + "/");

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public override string ToString() => $"NtfySettings {{ ServerUri = {ServerUri} }}";
}
