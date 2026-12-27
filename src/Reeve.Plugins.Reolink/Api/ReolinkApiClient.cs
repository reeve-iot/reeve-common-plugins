using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Authentication;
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

internal sealed class ReolinkUnansweredException(string message, Exception? inner = null) : ReolinkApiException(message, inner);

internal sealed class ReolinkDescriptionException(string message) : ReolinkApiException(message);

internal sealed class ReolinkIdentityException(string message) : ReolinkApiException(message);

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
    private const int MacDigits = 12;

    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _abort = new();
    private string? _token;
    private DateTimeOffset _tokenExpires;
    private bool _recognised;

    public string? Identity { get; private set; }

    public async Task<IReadOnlyList<ReolinkReply>> SendAsync(
        IReadOnlyList<ReolinkRequest> requests, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var replies = new List<ReolinkReply>(requests.Count);
            foreach (var chunk in requests.Chunk(MaxCommandsPerRequest))
            {
                replies.AddRange(await ExchangeAsync(chunk, cancellationToken).ConfigureAwait(false));
            }

            return replies;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void ForgetIdentity() => Identity = null;

    public void Abort() => _abort.Cancel();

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
        _abort.Dispose();
        http.Dispose();
    }

    private async Task<IReadOnlyList<ReolinkReply>> ExchangeAsync(
        ReolinkRequest[] requests, CancellationToken cancellationToken)
    {
        var answered = await DeliverAsync(requests, cancellationToken).ConfigureAwait(false);
        if (answered.Count > 0 && answered.All(IsSessionUnknown))
        {
            _token = null;
            answered = await DeliverAsync(requests, cancellationToken).ConfigureAwait(false);
        }

        if (answered.Any(IsSessionUnknown))
        {
            _token = null;
            var done = answered.Count(reply => reply.Succeeded);
            throw done == 0
                ? new ReolinkApiException("the device does not accept the session it has just opened")
                : new ReolinkUnansweredException(
                    $"the session was lost after {done} of {requests.Length} parts of the request were carried out");
        }

        return answered.Count == requests.Length
            ? answered
            : throw new ReolinkUnansweredException(
                $"the device answered {answered.Count} of {requests.Length} commands in one request");
    }

    private static bool IsSessionUnknown(ReolinkReply reply) => reply.ResponseCode == NotLoggedIn;

    private async Task<IReadOnlyList<ReolinkReply>> DeliverAsync(
        ReolinkRequest[] requests, CancellationToken cancellationToken)
    {
        string token;
        try
        {
            token = await TokenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransportFault(ex, cancellationToken))
        {
            throw new ReolinkApiException(Reason(ex), ex);
        }

        try
        {
            return await PostAsync($"?cmd={requests[0].Command}&token={token}", requests, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (NeverConnected(ex))
        {
            throw new ReolinkApiException(Reason(ex), ex);
        }
        catch (Exception ex) when (ex is ReolinkApiException || IsTransportFault(ex, cancellationToken))
        {
            throw new ReolinkUnansweredException(Reason(ex), ex);
        }
    }

    private static bool IsTransportFault(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static bool NeverConnected(HttpRequestException ex) =>
        ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
        || IsTlsRefusal(ex);

    private static bool IsTlsRefusal(Exception ex) =>
        ex is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
        || ex.InnerException is AuthenticationException;

    private static string Reason(Exception ex)
    {
        if (ex is ReolinkApiException)
        {
            return ex.Message;
        }

        return IsTlsRefusal(ex)
            ? "its HTTPS connection was refused; check that the port is the HTTPS port of the device and that "
              + "CertificateSha256 is the fingerprint of the certificate the device has now"
            : $"it did not answer ({ex.GetType().Name})";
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
        if (_token is null || clock.GetUtcNow() >= _tokenExpires - RenewBefore)
        {
            await LogoutCoreAsync(cancellationToken).ConfigureAwait(false);
            await LoginAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!_recognised)
        {
            await RecogniseAsync(_token!, cancellationToken).ConfigureAwait(false);
        }

        return _token!;
    }

    private async Task RecogniseAsync(string token, CancellationToken cancellationToken)
    {
        var replies = await PostAsync(
            $"?cmd=GetLocalLink&token={token}", [new ReolinkRequest("GetLocalLink", [])], cancellationToken).ConfigureAwait(false);
        var reply = replies.Count > 0 ? replies[0] : null;
        if (reply is not { Succeeded: true })
        {
            _token = reply is not null && IsSessionUnknown(reply) ? null : _token;
            throw new ReolinkApiException(
                "the device did not answer GetLocalLink "
                + $"(response code {reply?.ResponseCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}), "
                + "so Reeve cannot tell which device it is; use an administrator account");
        }

        if (MacOf(reply) is not { } found)
        {
            throw new ReolinkApiException("the device reports no MAC address, so Reeve cannot tell it from another device");
        }

        if (Contradicts(reply))
        {
            var known = Identity;
            await LogoutCoreAsync(cancellationToken).ConfigureAwait(false);
            throw new ReolinkIdentityException(
                $"another device answers at this address: its MAC address is {found} and this instance knows {known}");
        }

        Identity = found;
        _recognised = true;
    }

    private bool Contradicts(ReolinkReply reply) =>
        reply.Succeeded && MacOf(reply) is { } found && Identity is { } known && known != found;

    public void Recheck(ReolinkReply localLink)
    {
        if (Contradicts(localLink))
        {
            _recognised = false;
            throw new ReolinkIdentityException(
                $"another device answers at this address: its MAC address is {MacOf(localLink)} and this instance knows {Identity}");
        }
    }

    private static string? MacOf(ReolinkReply reply)
    {
        var hex = string.Concat((ReolinkJson.Text(ReolinkJson.Member(reply.Value, "LocalLink")?["mac"]) ?? string.Empty)
            .Where(char.IsAsciiHexDigit)).ToLowerInvariant();
        return hex.Length == MacDigits && hex.Any(digit => digit != '0') ? hex : null;
    }

    private async Task LoginAsync(CancellationToken cancellationToken)
    {
        var login = new ReolinkRequest("Login", new JsonObject
        {
            ["User"] = new JsonObject { ["userName"] = username, ["password"] = password },
        });
        var replies = await PostAsync("?cmd=Login", [login], CancellationToken.None).ConfigureAwait(false);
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
        _recognised = false;
        cancellationToken.ThrowIfCancellationRequested();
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
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abort.Token);
        return await http.PostAsync(new Uri(endpoint + query), content, bounded.Token).ConfigureAwait(false);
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
