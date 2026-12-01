using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Reeve.Plugins.DiscordWebhook;

// The one check every path applies to a webhook URL: the setup flow before storing it, and the poster, the
// SendMessage block and health before using it. The URL carries the webhook token, so it must go only to Discord
// and only over https.
internal static partial class DiscordWebhookUrl
{
    public static readonly string[] Hosts = ["discord.com", "ptb.discord.com", "canary.discord.com"];

    public const string Invalid =
        "WebhookUrl is not an https://discord.com/api/webhooks/<id>/<token> URL, so nothing was posted. "
        + "Run the setup flow again with the webhook URL Discord shows.";

    // Optional API version (/api/v10/webhooks/...) and trailing slash, as Discord accepts both.
    [GeneratedRegex(@"^/api/(v\d+/)?webhooks/\d+/[A-Za-z0-9_\-]+/?$", RegexOptions.IgnoreCase)]
    private static partial Regex PathPattern();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex Digits();

    public static bool TryParse(string? value, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttps
            || !parsed.IsDefaultPort
            || parsed.UserInfo.Length > 0
            || parsed.Fragment.Length > 0
            || !Hosts.Contains(parsed.IdnHost, StringComparer.OrdinalIgnoreCase)
            || !PathPattern().IsMatch(parsed.AbsolutePath)
            || !QueryAllowed(parsed.Query))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    // Only the query parameters Discord documents for executing a webhook: thread_id posts into a forum or thread,
    // wait asks for the created message back.
    private static bool QueryAllowed(string query)
    {
        if (query.Length <= 1)
            return true;

        foreach (var pair in query[1..].Split('&'))
        {
            var separator = pair.IndexOf('=');
            if (separator < 0)
                return false;
            var (name, value) = (pair[..separator], pair[(separator + 1)..]);
            var ok = name switch
            {
                "thread_id" => Digits().IsMatch(value),
                "wait" => value is "true" or "false",
                _ => false,
            };
            if (!ok)
                return false;
        }

        return true;
    }
}
