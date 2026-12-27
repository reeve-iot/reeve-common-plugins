using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.TpLink.Protocol;

internal sealed class KlapLink(HttpClient httpClient, IPEndPoint endPoint, TpLinkAccount account) : IDeviceLink
{
    private const int SeedLength = 16;
    private const int ProofLength = 32;

    internal const string CompatibilityOff =
        "The device refuses the local login. Turn on Third-Party Compatibility in the Tapo or Kasa app (Me, Third-Party Services).";

    private readonly DeviceHttp http = new(httpClient, endPoint, "application/octet-stream");
    private KlapSession? session;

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

            var body = session.Seal(message);
            var number = session.Number.ToString(CultureInfo.InvariantCulture);
            var reply = await http.PostAsync($"app/request?seq={number}", body, session.Cookie, cancellationToken).ConfigureAwait(false);
            if (reply.IsOk)
            {
                return OpenOrEnd(reply.Body);
            }

            session = null;
        }
    }

    private JsonObject OpenOrEnd(byte[] body)
    {
        try
        {
            return session!.Open(body);
        }
        catch (TpLinkDamagedReplyException)
        {
            session = null;
            throw;
        }
    }

    private async Task<KlapSession> SignInAsync(CancellationToken cancellationToken)
    {
        var localSeed = RandomNumberGenerator.GetBytes(SeedLength);
        var first = await http.PostAsync("app/handshake1", localSeed, null, cancellationToken).ConfigureAwait(false);
        if (first.Status == HttpStatusCode.Forbidden)
        {
            throw new TpLinkUnusableException(CompatibilityOff);
        }

        if (!first.IsOk || first.Session is not { } cookie || first.Body.Length != SeedLength + ProofLength)
        {
            throw new TpLinkDamagedReplyException($"The device's answer to the login is not the expected one (HTTP {(int)first.Status}).");
        }

        var remoteSeed = first.Body[..SeedLength];
        var (generation, secret) = FindSecret(localSeed, remoteSeed, first.Body.AsSpan(SeedLength));
        byte[] proof = generation == 1
            ? SHA256.HashData([.. remoteSeed, .. secret])
            : SHA256.HashData([.. remoteSeed, .. localSeed, .. secret]);
        var second = await http.PostAsync("app/handshake2", proof, cookie, cancellationToken).ConfigureAwait(false);
        return second.IsOk
            ? new KlapSession(cookie, localSeed, remoteSeed, secret)
            : throw new TpLinkSessionException($"The device broke off the login (HTTP {(int)second.Status}).");
    }

    private (int Generation, byte[] Secret) FindSecret(byte[] localSeed, byte[] remoteSeed, ReadOnlySpan<byte> proof)
    {
        foreach (var (generation, secret) in account.KlapSecrets())
        {
            byte[] expected = generation == 1
                ? SHA256.HashData([.. localSeed, .. secret])
                : SHA256.HashData([.. localSeed, .. remoteSeed, .. secret]);
            if (CryptographicOperations.FixedTimeEquals(expected, proof))
            {
                return (generation, secret);
            }
        }

        throw new TpLinkCredentialsException();
    }
}
