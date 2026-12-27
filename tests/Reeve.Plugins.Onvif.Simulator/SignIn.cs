using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Reeve.Plugins.Onvif.Simulator;

internal sealed class SignIn(CameraModel camera)
{
    private const string Realm = "Acme, \"camera\"";

    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, bool> _seen = new();
    private string _nonce = Guid.NewGuid().ToString("N");

    public void NewNonce() => _nonce = Guid.NewGuid().ToString("N");

    public string Challenge => camera.SignIn switch
    {
        SignInMode.HttpBasicOnly => "Basic realm=\"camera\"",
        _ => $"Digest realm=\"{Realm.Replace("\"", "\\\"", StringComparison.Ordinal)}\", qop=\"auth,auth-int\", nonce=\"{_nonce}\", opaque=\"op\", algorithm={camera.DigestAlgorithm}",
    };

    public bool AcceptsMessage(XElement envelope, DateTimeOffset cameraNow)
    {
        var token = envelope.Descendants().FirstOrDefault(e => e.Name.LocalName == "UsernameToken");
        string Field(string name) => token?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value ?? "";
        if (token is null || Field("Username") != camera.Username || !DateTimeOffset.TryParse(Field("Created"), out var created)
            || (created - cameraNow).Duration() > Tolerance || !_seen.TryAdd(Field("Nonce"), true))
        {
            return false;
        }

        var hashed = SHA1.HashData([.. Convert.FromBase64String(Field("Nonce")), .. Encoding.UTF8.GetBytes(Field("Created") + camera.Password)]);
        return Field("Password") == Convert.ToBase64String(hashed);
    }

    public bool AcceptsHeader(string? authorization, string method, string target)
    {
        if (authorization is null || !authorization.StartsWith("Digest ", StringComparison.Ordinal))
        {
            return false;
        }

        var fields = Fields(authorization["Digest ".Length..]);
        string Field(string name) => fields.GetValueOrDefault(name, "");
        var account = Hash($"{camera.Username}:{Realm}:{camera.Password}");
        var request = Hash($"{method}:{target}");
        var expected = Hash($"{account}:{_nonce}:{Field("nc")}:{Field("cnonce")}:auth:{request}");
        return (fields.TryGetValue("username*", out var encoded)
                ? encoded.StartsWith("UTF-8''", StringComparison.Ordinal) && Uri.UnescapeDataString(encoded[7..]) == camera.Username
                : Field("username") == camera.Username) && Field("nonce") == _nonce && Field("uri") == target && Field("qop") == "auth"
            && Field("opaque") == "op" && Field("response") == expected && _seen.TryAdd($"{_nonce}{Field("nc")}", true);
    }

    private static Dictionary<string, string> Fields(string header)
    {
        var fields = new Dictionary<string, string>();
        var at = 0;
        while (at < header.Length)
        {
            var equals = header.IndexOf('=', at);
            if (equals < 0)
            {
                break;
            }

            var name = header[at..equals].Trim(' ', ',');
            at = equals + 1;
            var value = new StringBuilder();
            if (header[at] == '"')
            {
                for (at++; header[at] != '"'; at++)
                {
                    at += header[at] == '\\' ? 1 : 0;
                    value.Append(header[at]);
                }

                at++;
            }
            else
            {
                for (; at < header.Length && header[at] != ','; at++)
                {
                    value.Append(header[at]);
                }
            }

            fields[name] = value.ToString();
        }

        return fields;
    }

    private string Hash(string text) => Convert.ToHexString(camera.DigestAlgorithm == "SHA-256"
        ? SHA256.HashData(Encoding.UTF8.GetBytes(text))
        : MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
