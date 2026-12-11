using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.MideaAc.Cloud;

internal sealed partial class MideaNetHomePlusCloud : IMideaCloudClient
{
    public const string Host = "mapp.appsmb.com";

    public const string BaseUrl = $"https://{Host}";

    private const string AppId = "1017";

    private const string LoginIdPath = "/v1/user/login/id/get";
    private const string LoginPath = "/v1/user/login";
    private const string GetTokenPath = "/v1/iot/secure/getToken";

    private static readonly Dictionary<string, (string Account, string Password)> ServiceAccounts =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["DE"] = ("nethome+de@mailinator.com", "password1"),
            ["KR"] = ("nethome+sea@mailinator.com", "password1"),
            ["US"] = ("nethome+us@mailinator.com", "password1"),
        };

    private readonly HttpClient http;
    private readonly ILogger logger;
    private readonly string account;
    private readonly string password;
    private readonly bool usingServiceAccount;
    private readonly Func<DateTimeOffset> clock;

    private readonly string clientDeviceId = Convert.ToHexString(
        System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    private string? sessionId;

    public MideaNetHomePlusCloud(
        HttpClient http,
        string region,
        string? operatorAccount,
        string? operatorPassword,
        ILogger logger,
        Func<DateTimeOffset>? clock = null)
    {
        this.http = http ?? throw new ArgumentNullException(nameof(http));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);

        if (!string.IsNullOrWhiteSpace(operatorAccount) && !string.IsNullOrWhiteSpace(operatorPassword))
        {
            account = operatorAccount;
            password = operatorPassword;
            usingServiceAccount = false;
        }
        else
        {
            if (!ServiceAccounts.TryGetValue(region, out var builtin))
            {
                throw new MideaCloudException(
                    $"Region '{region}' has no built-in service account (available: {string.Join(", ", ServiceAccounts.Keys)}). " +
                    "Supply your own NetHome Plus account, or choose a supported region.");
            }

            account = builtin.Account;
            password = builtin.Password;
            usingServiceAccount = true;
        }
    }

    public async Task<IReadOnlyList<MideaCloudToken>> GetTokensAsync(ulong deviceId, CancellationToken cancellationToken)
    {
        LogFetchingCredentials(logger, deviceId, usingServiceAccount ? "service" : "operator");

        await LoginAsync(cancellationToken).ConfigureAwait(false);

        var found = new List<MideaCloudToken>(2);

        foreach (var littleEndian in (bool[])[true, false])
        {
            var udpid = MideaCloudSignature.Udpid(deviceId, littleEndian);

            var result = await PostAsync(
                GetTokenPath,
                new Dictionary<string, string> { ["udpid"] = udpid },
                $"getToken ({(littleEndian ? "little" : "big")}-endian udpid)",
                cancellationToken).ConfigureAwait(false);

            if (!result.TryGetProperty("tokenlist", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var entry in list.EnumerateArray())
            {
                if (TryReadToken(entry, udpid, littleEndian) is { } token)
                {
                    found.Add(token);
                }
            }
        }

        if (found.Count == 0)
        {
            throw new MideaCloudException(
                $"The Midea cloud holds no credentials for device {deviceId} (both byte orders were tried). " +
                "That usually means the device is not paired with this account — add it in the NetHome Plus app, " +
                "or enter the token and key manually in the configuration.");
        }

        LogCredentialsReturned(logger, deviceId);
        return found;
    }

    private static MideaCloudToken? TryReadToken(JsonElement entry, string udpid, bool littleEndian)
    {
        if (!string.Equals(StringOrNull(entry, "udpId"), udpid, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = StringOrNull(entry, "token");
        var key = StringOrNull(entry, "key");

        if (token is null || key is null)
        {
            return null;
        }

        return new MideaCloudToken
        {
            Token = token.ToLowerInvariant(),
            Key = key.ToLowerInvariant(),
            FromLittleEndianUdpid = littleEndian,
        };
    }

    private async Task LoginAsync(CancellationToken cancellationToken)
    {
        var idResult = await PostAsync(
            LoginIdPath,
            new Dictionary<string, string> { ["loginAccount"] = account },
            "login/id/get",
            cancellationToken).ConfigureAwait(false);

        var loginId = StringOrNull(idResult, "loginId")
            ?? throw new MideaCloudException("The cloud's login/id/get response contained no loginId field.");

        var loginResult = await PostAsync(
            LoginPath,
            new Dictionary<string, string>
            {
                ["loginAccount"] = account,
                ["password"] = MideaCloudSignature.EncryptPassword(loginId, password),
            },
            "login",
            cancellationToken).ConfigureAwait(false);

        sessionId = StringOrNull(loginResult, "sessionId")
            ?? throw new MideaCloudException("The cloud's login response contained no sessionId field.");
    }

    private async Task<JsonElement> PostAsync(
        string path,
        Dictionary<string, string> fields,
        string context,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, string>(fields, StringComparer.Ordinal)
        {
            ["appId"] = AppId,
            ["src"] = AppId,
            ["format"] = "2",
            ["clientType"] = "1",
            ["language"] = "en_US",
            ["deviceId"] = clientDeviceId,
            ["stamp"] = MideaCloudSignature.Stamp(clock()),
        };

        if (sessionId is not null)
        {
            body["sessionId"] = sessionId;
        }

        body["sign"] = MideaCloudSignature.Sign(path, body);

        using var content = new FormUrlEncodedContent(body);

        HttpResponseMessage response;
        try
        {
            response = await http.PostAsync(BaseUrl + path, content, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new MideaCloudException(
                $"Could not reach the Midea cloud ({context}): {ex.Message}", ex);
        }

        using (response)
        {
            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new MideaCloudException(
                    $"The Midea cloud answered HTTP {(int)response.StatusCode} to {context}.");
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(payload);
            }
            catch (JsonException ex)
            {
                throw new MideaCloudException($"The cloud's response to {context} is not valid JSON.", ex);
            }

            using (document)
            {
                var root = document.RootElement;
                var errorCode = ErrorCodeOf(root);

                if (errorCode != 0)
                {
                    var apiMessage = StringOrNull(root, "msg") ?? StringOrNull(root, "errorMsg") ?? "(no description)";
                    var exception = new MideaCloudApiException(errorCode, apiMessage, context);

                    if (exception.EndpointRetired)
                    {
                        logger.LogError(
                            "The Midea cloud returned errorCode {Code} — this endpoint has been retired. " +
                            "Automatic credential acquisition is no longer possible; enter the token and key manually.",
                            errorCode);
                    }

                    throw exception;
                }

                if (!root.TryGetProperty("result", out var result))
                {
                    throw new MideaCloudException($"The cloud's response to {context} contained no result field.");
                }

                return result.Clone();
            }
        }
    }

    // An errorCode that is present but not a 32-bit integer (1.5, 1e12, "abc", "99999999999") is still an error
    // answer, not success. An absent or null errorCode keeps meaning success.
    internal const int UnreadableErrorCode = -1;

    private static int ErrorCodeOf(JsonElement root)
    {
        if (!root.TryGetProperty("errorCode", out var code))
        {
            return 0;
        }

        return code.ValueKind switch
        {
            JsonValueKind.Number => code.TryGetInt32(out var number) ? number : UnreadableErrorCode,
            JsonValueKind.String => int.TryParse(code.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : UnreadableErrorCode,
            _ => 0,
        };
    }

    private static string? StringOrNull(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    [LoggerMessage(Level = LogLevel.Information, Message = "Fetching credentials from the NetHome Plus cloud for device {DeviceId} ({AccountKind} account).")]
    private static partial void LogFetchingCredentials(ILogger logger, ulong deviceId, string accountKind);

    [LoggerMessage(Level = LogLevel.Information, Message = "The cloud returned credentials for device {DeviceId}.")]
    private static partial void LogCredentialsReturned(ILogger logger, ulong deviceId);
}
