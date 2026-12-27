using System.Text.Json;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Protocol;

internal sealed record DeviceAuthorization(
    string DeviceCode, string UserCode, string VerificationUri, TimeSpan Interval, DateTimeOffset Expires)
{
    public override string ToString() => $"device authorization until {Expires:O}";
}

internal enum SignInAnswer
{
    Granted,
    Pending,
    SlowDown,
    Denied,
    Expired,
}

internal sealed class HomeConnectAuthorization(HttpClient http, Uri api, TimeProvider clock)
{
    public const string Scope = "IdentifyAppliance Monitor Control Settings";

    private const string DevicePath = "/security/oauth/device_authorization";
    private const string TokenPath = "/security/oauth/token";

    private static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(5);

    public async Task<DeviceAuthorization> RequestDeviceCodeAsync(string clientId, CancellationToken cancellationToken)
    {
        var (status, answer, retryAfter) = await PostAsync(
            DevicePath, [new("client_id", clientId), new("scope", Scope)], cancellationToken).ConfigureAwait(false);
        ThrowIfBusy(status, retryAfter);
        if (status is < 200 or > 299)
        {
            throw Refused(answer, "Home Connect refused the application");
        }

        if (Text(answer, "device_code") is not { } deviceCode || Text(answer, "user_code") is not { } userCode
            || Text(answer, "verification_uri") is not { } address)
        {
            throw Unreadable();
        }

        return new DeviceAuthorization(
            deviceCode, userCode, Text(answer, "verification_uri_complete") ?? address,
            Seconds(answer, "interval") ?? DefaultInterval,
            clock.GetUtcNow() + (Seconds(answer, "expires_in") ?? TimeSpan.FromMinutes(5)));
    }

    public async Task<(SignInAnswer Answer, HomeConnectSignIn? SignIn)> AskForTokensAsync(
        string clientId, string deviceCode, CancellationToken cancellationToken)
    {
        var (status, answer, retryAfter) = await PostAsync(
            TokenPath,
            [new("grant_type", "device_code"), new("device_code", deviceCode), new("client_id", clientId)],
            cancellationToken).ConfigureAwait(false);
        if (status is >= 200 and <= 299)
        {
            return (SignInAnswer.Granted, ReadSignIn(answer, null));
        }

        switch (Text(answer, "error"))
        {
            case "authorization_pending":
                return (SignInAnswer.Pending, null);
            case "slow_down":
                return (SignInAnswer.SlowDown, null);
            case "access_denied":
                return (SignInAnswer.Denied, null);
            case "expired_token":
                return (SignInAnswer.Expired, null);
            default:
                ThrowIfBusy(status, retryAfter);
                throw Refused(answer, "Home Connect refused the sign-in");
        }
    }

    public async Task<HomeConnectSignIn> RefreshAsync(
        string clientId, string clientSecret, string refreshToken, CancellationToken cancellationToken)
    {
        List<KeyValuePair<string, string>> form =
        [
            new("grant_type", "refresh_token"), new("refresh_token", refreshToken), new("client_id", clientId),
        ];
        if (clientSecret.Length > 0)
        {
            form.Add(new("client_secret", clientSecret));
        }

        var (status, answer, retryAfter) = await PostAsync(TokenPath, form, cancellationToken).ConfigureAwait(false);
        ThrowIfBusy(status, retryAfter);
        if (status is >= 200 and <= 299)
        {
            return ReadSignIn(answer, refreshToken);
        }

        throw Text(answer, "error") switch
        {
            "invalid_grant" => new HomeConnectException(HomeConnectFailure.SignInRequired,
                "Home Connect no longer accepts the saved sign-in. Edit the instance to sign in again.", "invalid_grant"),
            "invalid_client" => new HomeConnectException(HomeConnectFailure.SignInRequired,
                "Home Connect does not accept the client ID or the client secret. Edit the instance to correct them.", "invalid_client"),
            _ => Refused(answer, $"Home Connect did not renew the sign-in (HTTP {status})"),
        };
    }

    private HomeConnectSignIn ReadSignIn(JsonElement answer, string? previousRefreshToken)
    {
        if (Text(answer, "access_token") is not { } accessToken
            || (Text(answer, "refresh_token") ?? previousRefreshToken) is not { } refreshToken)
        {
            throw Unreadable();
        }

        return new HomeConnectSignIn(
            refreshToken, accessToken, clock.GetUtcNow() + (Seconds(answer, "expires_in") ?? TimeSpan.FromHours(1)));
    }

    private async Task<(int Status, JsonElement Answer, TimeSpan? RetryAfter)> PostAsync(
        string path, IEnumerable<KeyValuePair<string, string>> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(api, path))
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Options.Set(PluginHttpRequestOptions.PathTemplate, path);
        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ((int)response.StatusCode, HomeConnectJson.TryParse(body), response.Headers.RetryAfter?.Delta);
        }
        catch (Exception ex) when (HomeConnectJson.IsTransportFailure(ex, cancellationToken))
        {
            throw new HomeConnectException(
                HomeConnectFailure.Unreachable, $"The sign-in server of Home Connect ({api.Host}) did not answer.", inner: ex);
        }
    }

    private static void ThrowIfBusy(int status, TimeSpan? retryAfter)
    {
        if (status == 429)
        {
            throw new HomeConnectException(HomeConnectFailure.RateLimited,
                "Home Connect has had too many sign-in requests from this application. Wait a few minutes.",
                retryAfter: retryAfter ?? RequestBudget.DefaultBlock) { FromSignIn = true };
        }

        if (status >= 500)
        {
            throw new HomeConnectException(
                HomeConnectFailure.Unreachable, $"The sign-in server of Home Connect answered with HTTP {status}.",
                retryAfter: retryAfter) { FromSignIn = true };
        }
    }

    private static HomeConnectException Refused(JsonElement answer, string what)
    {
        var key = Text(answer, "error");
        var reason = Text(answer, "error_description") ?? key;
        return new HomeConnectException(HomeConnectFailure.Refused,
            reason is null ? $"{what}." : $"{what}: {HomeConnectJson.Sentence(reason)}", key) { FromSignIn = true };
    }

    private static HomeConnectException Unreadable()
        => new(HomeConnectFailure.Unreachable, "The sign-in server of Home Connect gave an answer the plugin cannot read.");

    private static string? Text(JsonElement answer, string name)
        => HomeConnectJson.Member(answer, name) is { ValueKind: JsonValueKind.String } value
           && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static TimeSpan? Seconds(JsonElement answer, string name)
        => HomeConnectJson.Member(answer, name) is { ValueKind: JsonValueKind.Number } value
           && value.TryGetDouble(out var seconds) && seconds is > 0 and < 31_536_000
            ? TimeSpan.FromSeconds(seconds)
            : null;
}
