using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.TpLink.Simulator;

internal sealed class PassthroughDoor(int loginVersion, Func<Account> account, Faults faults, DeviceLog log, Func<string, string> handle)
{
    private sealed class Visit
    {
        public required byte[] Key { get; init; }
        public required byte[] Vector { get; init; }
        public string? Token { get; set; }
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Visit> visits = [];

    public HttpAnswer Answer(HttpAsk ask)
    {
        lock (gate)
        {
            if (ask.Path != "/app" || Parse(ask.Body) is not { } message)
            {
                return new HttpAnswer(ask.Path == "/app" ? 400 : 404, []);
            }

            return (string?)message["method"] switch
            {
                "handshake" => Greet(message),
                "securePassthrough" => Carry(ask, message),
                _ => Say(new JsonObject { ["error_code"] = -1 }),
            };
        }
    }

    private HttpAnswer Greet(JsonObject message)
    {
        log.Greeted();
        using var rsa = RSA.Create();
        rsa.ImportFromPem((string)message["params"]!["key"]!);
        var visit = new Visit { Key = RandomNumberGenerator.GetBytes(16), Vector = RandomNumberGenerator.GetBytes(16) };
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        visits[id] = visit;
        var wrapped = rsa.Encrypt([.. visit.Key, .. visit.Vector], RSAEncryptionPadding.Pkcs1);
        return Say(new JsonObject { ["error_code"] = 0, ["result"] = new JsonObject { ["key"] = Convert.ToBase64String(wrapped) } },
            $"TP_SESSIONID={id};TIMEOUT=1440");
    }

    private HttpAnswer Carry(HttpAsk ask, JsonObject message)
    {
        if (faults.TakeExpiry())
        {
            visits.Clear();
        }

        var id = ask.Cookie?.Split(';', StringSplitOptions.TrimEntries)
            .FirstOrDefault(part => part.StartsWith("TP_SESSIONID=", StringComparison.Ordinal))?["TP_SESSIONID=".Length..];
        if (id is null || !visits.TryGetValue(id, out var visit))
        {
            return Say(new JsonObject { ["error_code"] = 9999 });
        }

        using var aes = Aes.Create();
        aes.Key = visit.Key;
        var asked = Encoding.UTF8.GetString(aes.DecryptCbc(Convert.FromBase64String((string)message["params"]!["request"]!), visit.Vector));
        var inner = (JsonObject)JsonNode.Parse(asked)!;
        string reply;
        if ((string?)inner["method"] == "login_device")
        {
            reply = SignIn(visit, inner);
        }
        else if (faults.RejectsEverySession || visit.Token is null || ask.Query.GetValueOrDefault("token") != visit.Token)
        {
            return Say(new JsonObject { ["error_code"] = 9999 });
        }
        else
        {
            reply = handle(asked);
        }

        var sealedReply = aes.EncryptCbc(faults.Spoil(Encoding.UTF8.GetBytes(reply)), visit.Vector);
        if (faults.TakeDamage())
        {
            sealedReply = sealedReply[..^3];
        }

        return Say(new JsonObject { ["error_code"] = 0, ["result"] = new JsonObject { ["response"] = Convert.ToBase64String(sealedReply) } });
    }

    private string SignIn(Visit visit, JsonObject message)
    {
        var given = message["params"]!;
        var passwordMatches = loginVersion == 1
            ? (string?)given["password"] == account().PassthroughPassword
            : (string?)given["password2"] == account().PassthroughPasswordDigest;
        if ((string?)given["username"] != account().PassthroughUser || !passwordMatches)
        {
            log.SignInRefused();
            return """{"error_code":-1501}""";
        }

        log.SignedIn();
        visit.Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        return new JsonObject { ["error_code"] = 0, ["result"] = new JsonObject { ["token"] = visit.Token } }.ToJsonString();
    }

    private static JsonObject? Parse(byte[] body)
    {
        try
        {
            return JsonNode.Parse(body) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static HttpAnswer Say(JsonObject body, string? cookie = null) =>
        new(200, Encoding.UTF8.GetBytes(body.ToJsonString()), cookie, "application/json");
}
