using System.Security.Cryptography;
using System.Text;

namespace Reeve.Plugins.TpLink.Simulator;

public sealed record Account(string Email, string Password)
{
    public static Account Example { get; } = new("owner@example.com", "correct horse");

    internal byte[] KlapSecret(int loginVersion) => loginVersion == 1
        ? MD5.HashData([.. MD5.HashData(Encoding.UTF8.GetBytes(Email)), .. MD5.HashData(Encoding.UTF8.GetBytes(Password))])
        : SHA256.HashData([.. SHA1.HashData(Encoding.UTF8.GetBytes(Email)), .. SHA1.HashData(Encoding.UTF8.GetBytes(Password))]);

    internal string PassthroughUser =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(Email)))));

    internal string PassthroughPassword => Convert.ToBase64String(Encoding.UTF8.GetBytes(Password));

    internal string PassthroughPasswordDigest =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(Password)))));
}
