using System.Globalization;
using System.Net;
using System.Text;
using Reeve.Plugins.MideaAc.Protocol;

namespace Reeve.Plugins.MideaAc.Discovery;

internal static class MideaDiscoveryProtocol
{
    public const int DiscoveryPort = 6445;

    private static readonly byte[] ProbeBytes =
    [
        0x5a, 0x5a, 0x01, 0x11, 0x48, 0x00, 0x92, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x7f, 0x75, 0xbd, 0x6b, 0x3e, 0x4f, 0x8b, 0x76,
        0x2e, 0x84, 0x9c, 0x6e, 0x57, 0x8d, 0x65, 0x90,
        0x03, 0x6e, 0x9d, 0x43, 0x42, 0xa5, 0x0f, 0x1f,
        0x56, 0x9e, 0xb8, 0xec, 0x91, 0x8e, 0x92, 0xe5,
    ];

    private const int V3EnvelopeLength = 8;

    private const int ReplyTrailerLength = 16;

    private const int DeviceIdOffset = 20;

    private const int DeviceIdLength = 6;

    private const int EncryptedSectionOffset = 40;

    private const int MinimumDecryptedLength = 41;

    public static ReadOnlySpan<byte> Probe => ProbeBytes;

    public static bool TryParseReply(
        ReadOnlySpan<byte> reply,
        out MideaDiscoveredDevice? device,
        out string? error)
    {
        device = null;

        if (!TryExtractBody(reply, out var version, out var body, out error))
        {
            return false;
        }

        if (!TryReadDeviceId(body, out var deviceId, out error))
        {
            return false;
        }

        if (!TryDecryptSection(body, out var plain, out error))
        {
            return false;
        }

        if (!TryReadSsid(plain, out var ssid, out var deviceType, out error))
        {
            return false;
        }

        var addressBytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            addressBytes[i] = plain[3 - i];
        }

        device = new MideaDiscoveredDevice
        {
            DeviceId = deviceId,
            DeviceType = deviceType,
            ProtocolVersion = version,
            ReportedAddress = new IPAddress(addressBytes),
            Port = plain[4] | (plain[5] << 8),
            SerialNumber = Encoding.ASCII.GetString(plain, 8, 32),
            Ssid = ssid,
        };

        error = null;
        return true;
    }

    private static bool TryExtractBody(
        ReadOnlySpan<byte> reply,
        out int version,
        out ReadOnlySpan<byte> body,
        out string? error)
    {
        version = 0;
        body = default;

        if (reply.Length >= 2 && reply[0] == 0x83 && reply[1] == 0x70)
        {
            version = 3;
            if (reply.Length <= V3EnvelopeLength + ReplyTrailerLength)
            {
                error = $"V3 discovery reply is {reply.Length} bytes, too short to contain a body.";
                return false;
            }

            body = reply[V3EnvelopeLength..^ReplyTrailerLength];
        }
        else if (reply.Length >= 2 && reply[0] == 0x5a && reply[1] == 0x5a)
        {
            version = 2;
            if (reply.Length <= ReplyTrailerLength)
            {
                error = $"V2 discovery reply is {reply.Length} bytes, too short to contain a body.";
                return false;
            }

            body = reply[..^ReplyTrailerLength];
        }
        else
        {
            error = reply.Length < 2
                ? $"Discovery reply is {reply.Length} bytes."
                : $"Discovery reply starts with 0x{reply[0]:X2}{reply[1]:X2}, which is neither 5a5a (V2) nor 8370 (V3).";
            return false;
        }

        if (body.Length < EncryptedSectionOffset + ReplyTrailerLength)
        {
            error = $"Discovery reply body is {body.Length} bytes, too short to hold an encrypted section.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryReadDeviceId(ReadOnlySpan<byte> body, out ulong deviceId, out string? error)
    {
        deviceId = 0UL;
        for (var i = DeviceIdLength - 1; i >= 0; i--)
        {
            deviceId = (deviceId << 8) | body[DeviceIdOffset + i];
        }

        if (deviceId == 0)
        {
            error = "Discovery reply carries device id 0.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryDecryptSection(ReadOnlySpan<byte> body, out byte[] plain, out string? error)
    {
        plain = [];

        var encrypted = body[EncryptedSectionOffset..^ReplyTrailerLength];
        if (encrypted.Length == 0 || encrypted.Length % 16 != 0)
        {
            error = $"Discovery reply's encrypted section is {encrypted.Length} bytes, not a whole number of AES blocks.";
            return false;
        }

        try
        {
            plain = MideaSecurity.DecryptCommandBody(encrypted);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            error = "Discovery reply's encrypted section did not decrypt with the published protocol key.";
            return false;
        }

        if (plain.Length < MinimumDecryptedLength)
        {
            error = $"Decrypted discovery section is {plain.Length} bytes, minimum is {MinimumDecryptedLength}.";
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryReadSsid(byte[] plain, out string ssid, out byte deviceType, out string? error)
    {
        ssid = string.Empty;
        deviceType = 0;

        var nameLength = plain[40];
        if (nameLength == 0 || 41 + nameLength > plain.Length)
        {
            error = $"Decrypted discovery section declares an SSID of {nameLength} bytes, which does not fit.";
            return false;
        }

        // The SSID is whatever the replying host put there; it reaches the log and the health text, so control
        // characters (CR/LF forging log lines, terminal escapes) are replaced first.
        ssid = Printable(Encoding.ASCII.GetString(plain, 41, nameLength));

        var segments = ssid.Split('_');
        if (segments.Length < 2 || !byte.TryParse(segments[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out deviceType))
        {
            error = $"Cannot read an appliance type out of SSID '{ssid}' (expected a form like 'net_ac_EEFF').";
            return false;
        }

        error = null;
        return true;
    }

    internal static string Printable(string text) =>
        string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
                span[i] = char.IsControl(source[i]) ? '?' : source[i];
        });
}
