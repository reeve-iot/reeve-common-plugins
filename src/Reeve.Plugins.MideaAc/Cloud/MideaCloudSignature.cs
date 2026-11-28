using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Reeve.Plugins.MideaAc.Cloud;

internal static class MideaCloudSignature
{
    public const string AppKey = "3742e9e5842d4ad59c2db887e12449f9";

    public static string Sign(string path, IEnumerable<KeyValuePair<string, string>> body)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(body);

        var query = new StringBuilder();
        foreach (var pair in body.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (query.Length > 0)
            {
                query.Append('&');
            }

            query.Append(pair.Key).Append('=').Append(pair.Value);
        }

        return Sha256Hex(path + query + AppKey);
    }

    public static string EncryptPassword(string loginId, string password)
    {
        ArgumentNullException.ThrowIfNull(loginId);
        ArgumentNullException.ThrowIfNull(password);

        return Sha256Hex(loginId + Sha256Hex(password) + AppKey);
    }

    public static string Udpid(ulong deviceId, bool littleEndian)
    {
        var bytes = new byte[6];
        for (var i = 0; i < 6; i++)
        {
            var shift = littleEndian ? i : 5 - i;
            bytes[i] = (byte)(deviceId >> (8 * shift));
        }

        var hash = SHA256.HashData(bytes);
        var folded = new byte[16];
        for (var i = 0; i < 16; i++)
        {
            folded[i] = (byte)(hash[i] ^ hash[i + 16]);
        }

        return Convert.ToHexString(folded).ToLowerInvariant();
    }

    private static string Sha256Hex(string ascii) =>
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(ascii))).ToLowerInvariant();

    public static string Stamp(DateTimeOffset moment) =>
        moment.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
}
