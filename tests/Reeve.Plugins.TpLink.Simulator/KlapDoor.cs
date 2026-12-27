using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.Plugins.TpLink.Simulator;

internal sealed class KlapDoor(int loginVersion, Func<Account> account, Faults faults, DeviceLog log, Func<string, string> handle)
{
    private sealed class Visit
    {
        public required byte[] ClientSeed { get; init; }
        public required byte[] DeviceSeed { get; init; }
        public required byte[] Secret { get; init; }
        public required object Connection { get; init; }
        public bool Open { get; set; }
        public int LastNumber { get; set; }

        public byte[] Derive(string label) =>
            SHA256.HashData([.. Encoding.ASCII.GetBytes(label), .. ClientSeed, .. DeviceSeed, .. Secret]);
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Visit> visits = [];

    public HttpAnswer Answer(HttpAsk ask)
    {
        lock (gate)
        {
            return ask.Path switch
            {
                "/app/handshake1" => First(ask),
                "/app/handshake2" => Second(ask),
                "/app/request" => Request(ask),
                "/app" => new HttpAnswer(200, """{"error_code":1003}"""u8.ToArray(), ContentType: "application/json"),
                _ => Refuse(404),
            };
        }
    }

    private HttpAnswer First(HttpAsk ask)
    {
        log.Greeted();
        if (faults.NeedsThirdPartyCompatibility)
        {
            return Refuse(403);
        }

        if (ask.Body.Length != 16)
        {
            return Refuse(400);
        }

        var visit = new Visit { ClientSeed = ask.Body, DeviceSeed = RandomNumberGenerator.GetBytes(16), Connection = ask.Connection, Secret = account().KlapSecret(loginVersion) };
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        visits[id] = visit;
        byte[] proof = loginVersion == 1
            ? SHA256.HashData([.. visit.ClientSeed, .. visit.Secret])
            : SHA256.HashData([.. visit.ClientSeed, .. visit.DeviceSeed, .. visit.Secret]);
        return new HttpAnswer(200, [.. visit.DeviceSeed, .. proof], $"TP_SESSIONID={id};TIMEOUT=86400");
    }

    private HttpAnswer Second(HttpAsk ask)
    {
        if (Find(ask) is not { } visit || !ReferenceEquals(visit.Connection, ask.Connection))
        {
            return Refuse(403);
        }

        byte[] expected = loginVersion == 1
            ? SHA256.HashData([.. visit.DeviceSeed, .. visit.Secret])
            : SHA256.HashData([.. visit.DeviceSeed, .. visit.ClientSeed, .. visit.Secret]);
        if (!expected.AsSpan().SequenceEqual(ask.Body))
        {
            log.SignInRefused();
            return Refuse(403);
        }

        log.SignedIn();
        visit.Open = true;
        visit.LastNumber = BinaryPrimitives.ReadInt32BigEndian(visit.Derive("iv").AsSpan(28));
        return new HttpAnswer(200, []);
    }

    private HttpAnswer Request(HttpAsk ask)
    {
        if (faults.TakeExpiry())
        {
            visits.Clear();
        }

        if (faults.RejectsEverySession || Find(ask) is not { Open: true } visit
            || !ask.Query.TryGetValue("seq", out var text) || !int.TryParse(text, out var number)
            || number <= visit.LastNumber || ask.Body.Length < 48)
        {
            return Refuse(403);
        }

        var numberBytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(numberBytes, number);
        var signingKey = visit.Derive("ldk").AsSpan(0, 28).ToArray();
        var sealedText = ask.Body[32..];
        if (!SHA256.HashData([.. signingKey, .. numberBytes, .. sealedText]).AsSpan().SequenceEqual(ask.Body.AsSpan(0, 32)))
        {
            return Refuse(403);
        }

        visit.LastNumber = number;
        using var aes = Aes.Create();
        aes.Key = visit.Derive("lsk")[..16];
        byte[] vector = [.. visit.Derive("iv")[..12], .. numberBytes];
        var reply = handle(Encoding.UTF8.GetString(aes.DecryptCbc(sealedText, vector)));
        var sealedReply = aes.EncryptCbc(faults.Spoil(Encoding.UTF8.GetBytes(reply)), vector);
        var signature = SHA256.HashData([.. signingKey, .. numberBytes, .. sealedReply]);
        if (faults.TakeBadSignature())
        {
            signature[0] ^= 1;
        }

        if (faults.TakeDamage())
        {
            sealedReply[^20] ^= 0x40;
        }

        return new HttpAnswer(200, [.. signature, .. sealedReply]);
    }

    private Visit? Find(HttpAsk ask) =>
        ask.Cookie?.Split(';', StringSplitOptions.TrimEntries).FirstOrDefault(part => part.StartsWith("TP_SESSIONID=", StringComparison.Ordinal)) is { } cookie
            ? visits.GetValueOrDefault(cookie["TP_SESSIONID=".Length..])
            : null;

    private static HttpAnswer Refuse(int status) => new(status, []);
}
