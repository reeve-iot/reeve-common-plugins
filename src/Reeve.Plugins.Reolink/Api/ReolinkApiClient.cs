using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.Reolink.Api;

internal sealed record ReolinkRequest(string Command, JsonObject Param, int Action = 0);

internal sealed record ReolinkReply(string Command, int Code, JsonObject? Value, JsonObject? Range, int? ResponseCode, string? Detail)
{
    public bool Succeeded => Code == 0;
}

internal class ReolinkApiException(string message, Exception? inner = null) : Exception(message, inner);

internal sealed class ReolinkLoginException(string message, bool accountRefused) : ReolinkApiException(message)
{
    public bool AccountRefused => accountRefused;
}

internal sealed class ReolinkApiClient(HttpClient http, Uri endpoint, string username, string password, TimeProvider clock)
    : IDisposable
{
    public const int MaxCommandsPerRequest = 30;

    private const int NotLoggedIn = -6;
    private const int LoginRefused = -7;
    private const int UnknownUser = -27;
    private const int MaxSessions = -5;

    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public async Task<IReadOnlyList<ReolinkReply>> SendAsync(
        IReadOnlyList<ReolinkRequest> requests, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var replies = new List<ReolinkReply>(requests.Count);
            foreach (var chunk in requests.Chunk(MaxCommandsPerRequest))
            {
                var token = await TokenAsync(cancellationToken).ConfigureAwait(false);
                var answered = await PostAsync($"?cmd={chunk[0].Command}&token={token}", chunk, cancellationToken)
                    .ConfigureAwait(false);
                if (answered.Any(reply => reply.ResponseCode == NotLoggedIn))
                {
                    _token = null;
                    throw new ReolinkApiException(
                        "the device no longer knows this session, which happens after it restarts; the next request logs in again");
                }

                if (answered.Count != chunk.Length)
                {
                    throw new ReolinkApiException(
                        $"the device answered {answered.Count} of {chunk.Length} commands in one request");
                }

                replies.AddRange(answered);
            }

            return replies;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task LogoutAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LogoutCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
        http.Dispose();
    }

    private async Task LogoutCoreAsync(CancellationToken cancellationToken)
    {
        if (_token is not { } token)
        {
            return;
        }

        _token = null;
        using var response = await SendRawAsync(
            $"?cmd=Logout&token={token}", [new ReolinkRequest("Logout", [])], cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> TokenAsync(CancellationToken cancellationToken)
    {
        if (_token is { } live && clock.GetUtcNow() < _tokenExpires - RenewBefore)
        {
            return live;
        }

        await LogoutCoreAsync(cancellationToken).ConfigureAwait(false);

        var login = new ReolinkRequest("Login", new JsonObject
        {
            ["User"] = new JsonObject { ["userName"] = username, ["password"] = password },
        });
        var replies = await PostAsync("?cmd=Login", [login], cancellationToken).ConfigureAwait(false);
        var reply = replies.Count > 0 ? replies[0] : null;
        if (reply is not { Succeeded: true })
        {
            throw reply?.ResponseCode switch
            {
                LoginRefused or UnknownUser => new ReolinkLoginException(
                    "the device refused the login: check the user name and the password", accountRefused: true),
                MaxSessions => new ReolinkLoginException(
                    "the device has no free session: it allows a limited number of logins at once", accountRefused: false),
                var code => new ReolinkLoginException(
                    $"the device refused the login with response code {code?.ToString(CultureInfo.InvariantCulture) ?? "none"}",
                    accountRefused: true),
            };
        }

        if (reply.Value?["Token"] is not JsonObject granted
            || ReolinkJson.Text(granted["name"]) is not { Length: > 0 } token
            || ReolinkJson.Number(granted["leaseTime"]) is not { } lease)
        {
            throw new ReolinkApiException("the device accepted the login and returned no session token");
        }

        _token = token;
        _tokenExpires = clock.GetUtcNow() + TimeSpan.FromSeconds(lease);
        return token;
    }

    private async Task<HttpResponseMessage> SendRawAsync(
        string query, IReadOnlyList<ReolinkRequest> requests, CancellationToken cancellationToken)
    {
        var body = new JsonArray();
        foreach (var request in requests)
        {
            body.Add((JsonNode)new JsonObject
            {
                ["cmd"] = request.Command,
                ["action"] = request.Action,
                ["param"] = request.Param.DeepClone(),
            });
        }

        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return await http.PostAsync(new Uri(endpoint + query), content, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ReolinkReply>> PostAsync(
        string query, IReadOnlyList<ReolinkRequest> requests, CancellationToken cancellationToken)
    {
        using var response = await SendRawAsync(query, requests, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ReolinkApiException($"the device answered HTTP {(int)response.StatusCode}");
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new ReolinkApiException(
                "the device did not answer with JSON; check that the address and the port are those of its web interface", ex);
        }

        if (parsed is not JsonArray array)
        {
            throw new ReolinkApiException("the device did not answer with a list of replies");
        }

        return [.. array.OfType<JsonObject>().Select(Read)];
    }

    private static ReolinkReply Read(JsonObject reply)
    {
        var value = reply["value"] as JsonObject;
        var error = reply["error"] as JsonObject;
        return new ReolinkReply(
            ReolinkJson.Text(reply["cmd"]) ?? string.Empty,
            ReolinkJson.Number(reply["code"]) ?? 1,
            value,
            reply["range"] as JsonObject,
            ReolinkJson.Number(error?["rspCode"]) ?? ReolinkJson.Number(value?["rspCode"]),
            ReolinkJson.Text(error?["detail"]));
    }
}
