using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Protocol;

internal sealed record HomeConnectRoute(string Path, string Template)
{
    private const string Root = "/api/homeappliances";

    public static HomeConnectRoute Appliances { get; } = new(Root, Root);

    public static HomeConnectRoute Events { get; } = new($"{Root}/events", $"{Root}/events");

    public static HomeConnectRoute Of(string applianceId, string resource = "")
        => new($"{Root}/{Uri.EscapeDataString(applianceId)}{resource}", $"{Root}/{{haId}}{resource}");
}

internal sealed class HomeConnectClient(HttpClient http, Uri api, HomeConnectTokens tokens, RequestBudget budget)
{
    private const string MediaType = "application/vnd.bsh.sdk.v1+json";
    private const string EventStreamType = "text/event-stream";
    private const string Language = "en-GB";
    private const int LongestErrorBody = 64 * 1024;

    public DateTimeOffset LastReadSentAt { get; private set; }

    public DateTimeOffset? ReadsResumeAt(int requests) => budget.ReadsResumeAt(requests);

    public async Task<JsonElement> ReadAsync(HomeConnectRoute route, CancellationToken cancellationToken)
    {
        using var response = await SendReadAsync(route, cancellationToken).ConfigureAwait(false);
        return HomeConnectJson.Member(HomeConnectJson.TryParse(await BodyAsync(response, cancellationToken).ConfigureAwait(false)), "data")
            ?? throw new HomeConnectException(
                HomeConnectFailure.Unclear, "Home Connect gave an answer the plugin cannot read.");
    }

    private async Task<HttpResponseMessage> SendReadAsync(HomeConnectRoute route, CancellationToken cancellationToken)
    {
        while (true)
        {
            LastReadSentAt = await budget.WaitForReadAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await SendAsync(
                    HttpMethod.Get, route, null, MediaType, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            }
            catch (HomeConnectException ex) when (ex is { Failure: HomeConnectFailure.RateLimited, FromSignIn: false })
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    public async Task WriteAsync(
        HttpMethod method, HomeConnectRoute route, JsonObject? data, CancellationToken cancellationToken)
    {
        if (budget.TakeCommand() is { } wait)
        {
            throw new HomeConnectException(HomeConnectFailure.RateLimited,
                $"Home Connect takes no requests for another {Math.Ceiling(wait.TotalSeconds):0} seconds because its rate limit was reached.");
        }

        using var _ = await SendAsync(
            method, route, data, MediaType, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
    }

    public async Task<HttpResponseMessage> OpenEventsAsync(CancellationToken cancellationToken)
    {
        await budget.WaitForStreamAsync(cancellationToken).ConfigureAwait(false);
        var response = await SendAsync(
            HttpMethod.Get, HomeConnectRoute.Events, null, EventStreamType, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (response.Content.Headers.ContentType?.MediaType is EventStreamType)
        {
            return response;
        }

        response.Dispose();
        throw new HomeConnectException(HomeConnectFailure.Unclear, "Home Connect did not answer with an event stream.");
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, HomeConnectRoute route, JsonObject? data, string accept, HttpCompletionOption completion,
        CancellationToken cancellationToken)
    {
        var accessToken = await tokens.GetAsync(cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(method, new Uri(api, route.Path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.AcceptLanguage.ParseAdd(Language);
        request.Options.Set(PluginHttpRequestOptions.PathTemplate, route.Template);
        if (data is not null)
        {
            request.Content = new StringContent(new JsonObject { ["data"] = data }.ToJsonString(), Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(MediaType);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
        }
        catch (PluginEgressNotAllowedException ex)
        {
            throw new HomeConnectException(HomeConnectFailure.Unreachable, $"The plugin is not allowed to reach {api.Host}.", inner: ex);
        }
        catch (Exception ex) when (HomeConnectJson.IsTransportFailure(ex, cancellationToken))
        {
            if (!NeverSent(ex))
            {
                budget.Failed();
            }

            throw new HomeConnectException(
                NeverSent(ex) ? HomeConnectFailure.Unreachable : HomeConnectFailure.Unclear, $"{api.Host} did not answer.", inner: ex);
        }

        if (response.IsSuccessStatusCode)
        {
            budget.Accepted();
            return response;
        }

        budget.Failed();
        using (response)
        {
            throw await FailureAsync(response, accessToken, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<HomeConnectException> FailureAsync(
        HttpResponseMessage response, string accessToken, CancellationToken cancellationToken)
    {
        var error = HomeConnectJson.Member(
            HomeConnectJson.TryParse(await BodyAsync(response, cancellationToken).ConfigureAwait(false)), "error") ?? default;
        var key = HomeConnectJson.Member(error, "key").Text();
        var reason = HomeConnectJson.Member(error, "description").Text() ?? key ?? $"HTTP {(int)response.StatusCode}";
        reason = HomeConnectJson.Sentence(reason);
        switch (response.StatusCode)
        {
            case HttpStatusCode.TooManyRequests:
                budget.Block(RetryAfter(response.Headers.RetryAfter));
                return new HomeConnectException(HomeConnectFailure.RateLimited, $"Home Connect limits the requests: {reason}", key);
            case HttpStatusCode.Unauthorized:
                await tokens.DiscardAccessTokenAsync(accessToken, cancellationToken).ConfigureAwait(false);
                return new HomeConnectException(HomeConnectFailure.Unauthorized, $"Home Connect did not accept the access token: {reason}", key);
            case HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError:
                return new HomeConnectException(HomeConnectFailure.Unclear, $"Home Connect failed to answer: {reason}", key);
            default:
                return new HomeConnectException(HomeConnectFailure.Refused, $"Home Connect refused: {reason}", key);
        }
    }

    private static TimeSpan? RetryAfter(RetryConditionHeaderValue? header)
        => header?.Delta;

    private static bool NeverSent(Exception exception)
        => exception is HttpRequestException
        {
            HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError,
        };

    private static async Task<string> BodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[LongestErrorBody];
            var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception ex) when (HomeConnectJson.IsTransportFailure(ex, cancellationToken))
        {
            return "";
        }
    }
}
