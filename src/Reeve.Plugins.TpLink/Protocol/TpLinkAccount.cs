using System.Security.Cryptography;
using System.Text;

namespace Reeve.Plugins.TpLink.Protocol;

internal sealed class TpLinkAccount(string email, string password)
{
    public IEnumerable<(int Generation, byte[] Secret)> KlapSecrets()
    {
        foreach (var name in Spellings())
        {
            yield return (2, SHA256.HashData([.. SHA1.HashData(Utf8(name)), .. SHA1.HashData(Utf8(password))]));
            yield return (1, MD5.HashData([.. MD5.HashData(Utf8(name)), .. MD5.HashData(Utf8(password))]));
        }
    }

    public string PassthroughName => Base64OfHexDigest(email);

    public string PassthroughPassword => Convert.ToBase64String(Utf8(password));

    public string PassthroughPasswordDigest => Base64OfHexDigest(password);

    public override string ToString() => "TP-Link account";

    private IEnumerable<string> Spellings()
    {
        yield return email;
        var lower = email.ToLowerInvariant();
        if (lower != email)
        {
            yield return lower;
        }
    }

    private static string Base64OfHexDigest(string text) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA1.HashData(Utf8(text)))));

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
}
