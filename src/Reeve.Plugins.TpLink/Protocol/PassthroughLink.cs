using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.TpLink.Protocol;

internal sealed class PassthroughLink(HttpClient httpClient, IPEndPoint endPoint, TpLinkAccount account, int loginVersion, TimeProvider clock) : IDeviceLink
{
    private const int WrongCredentials = -1501;
    private const int BlockLength = 16;
    private const int RsaKeySize = 1024;

    private readonly DeviceHttp http = new(httpClient, endPoint, "application/json");
    private Session? session;

    public async Task<JsonObject> AskAsync(JsonObject message, bool maySignIn, CancellationToken cancellationToken)
    {
        var signedIn = false;
        while (true)
        {
            if (session is null)
            {
                if (!maySignIn || signedIn)
                {
                    throw new TpLinkSessionException("The device ended the session.");
                }

                signedIn = true;
                session = await SignInAsync(cancellationToken).ConfigureAwait(false);
            }

            if (await CarryAsync(session, message, cancellationToken).ConfigureAwait(false) is { } reply)
            {
                return reply;
            }

            session = null;
        }
    }

    private async Task<Session> SignInAsync(CancellationToken cancellationToken)
    {
        using var rsa = RSA.Create(RsaKeySize);
        var greeting = new JsonObject
        {
            ["method"] = "handshake",
            ["params"] = new JsonObject { ["key"] = rsa.ExportSubjectPublicKeyInfoPem() + "\n" },
            ["requestTimeMils"] = 0,
        };
        var reply = await http.PostAsync("app", TpLinkJson.Bytes(greeting), null, cancellationToken).ConfigureAwait(false);
        var answer = reply.IsOk ? TpLinkJson.Parse(reply.Body) : null;
        if (reply.Session is not { } cookie || answer.Integer("error_code") != 0 || answer.Child("result").Text("key") is not { } wrapped)
        {
            throw new TpLinkDamagedReplyException($"The device's answer to the login is not the expected one (HTTP {(int)reply.Status}).");
        }

        var opened = Unwrap(rsa, wrapped);
        var greeted = new Session(cookie, opened[..BlockLength], opened[BlockLength..], null);
        var login = new JsonObject
        {
            ["method"] = "login_device",
            ["params"] = loginVersion >= 2
                ? new JsonObject { ["username"] = account.PassthroughName, ["password2"] = account.PassthroughPasswordDigest }
                : new JsonObject { ["username"] = account.PassthroughName, ["password"] = account.PassthroughPassword },
        };
        var welcome = await CarryAsync(greeted, login, cancellationToken).ConfigureAwait(false)
            ?? throw new TpLinkSessionException("The device broke off the login.");
        return welcome.Integer("error_code") switch
        {
            0 when welcome.Child("result").Text("token") is { } token => greeted with { Token = token },
            WrongCredentials => throw new TpLinkCredentialsException(),
            var code => throw new TpLinkRefusedException(code),
        };
    }

    private async Task<JsonObject?> CarryAsync(Session current, JsonObject message, CancellationToken cancellationToken)
    {
        var stamped = message.DeepClone().AsObject();
        stamped["requestTimeMils"] = clock.GetUtcNow().ToUnixTimeMilliseconds();
        using var aes = Aes.Create();
        aes.Key = current.Key;
        var envelope = new JsonObject
        {
            ["method"] = "securePassthrough",
            ["params"] = new JsonObject { ["request"] = Convert.ToBase64String(aes.EncryptCbc(TpLinkJson.Bytes(stamped), current.Vector)) },
        };
        var path = current.Token is null ? "app" : $"app?token={Uri.EscapeDataString(current.Token)}";
        var reply = await http.PostAsync(path, TpLinkJson.Bytes(envelope), current.Cookie, cancellationToken).ConfigureAwait(false);
        if (!reply.IsOk)
        {
            return null;
        }

        var answer = TpLinkJson.Parse(reply.Body);
        if (answer.Integer("error_code") is not { } code)
        {
            throw new TpLinkDamagedReplyException("The device's answer carries no error code.");
        }

        return code != 0 ? null : Open(aes, current.Vector, answer.Child("result").Text("response"));
    }

    private static JsonObject Open(Aes aes, byte[] vector, string? response)
    {
        try
        {
            return TpLinkJson.Parse(aes.DecryptCbc(Convert.FromBase64String(response ?? string.Empty), vector));
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new TpLinkDamagedReplyException("The device's answer could not be decrypted.", ex);
        }
    }

    private static byte[] Unwrap(RSA rsa, string wrapped)
    {
        try
        {
            var opened = rsa.Decrypt(Convert.FromBase64String(wrapped), RSAEncryptionPadding.Pkcs1);
            if (opened.Length == 2 * BlockLength)
            {
                return opened;
            }
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new TpLinkDamagedReplyException("The session key of the device could not be decrypted.", ex);
        }

        throw new TpLinkDamagedReplyException("The session key of the device has the wrong length.");
    }

    private sealed record Session(string Cookie, byte[] Key, byte[] Vector, string? Token);
}
