namespace Reeve.Plugins.TpLink.Protocol;

internal static class AutokeyCipher
{
    private const byte InitialKey = 171;

    public static byte[] Encrypt(ReadOnlySpan<byte> plain)
    {
        var cipher = new byte[plain.Length];
        var key = InitialKey;
        for (var i = 0; i < plain.Length; i++)
        {
            key = cipher[i] = (byte)(plain[i] ^ key);
        }

        return cipher;
    }

    public static byte[] Decrypt(ReadOnlySpan<byte> cipher)
    {
        var plain = new byte[cipher.Length];
        var key = InitialKey;
        for (var i = 0; i < cipher.Length; i++)
        {
            plain[i] = (byte)(cipher[i] ^ key);
            key = cipher[i];
        }

        return plain;
    }
}
