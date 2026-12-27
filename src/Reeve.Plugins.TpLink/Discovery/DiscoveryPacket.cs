using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Reeve.Plugins.TpLink.Devices;
using Reeve.Plugins.TpLink.Protocol;

namespace Reeve.Plugins.TpLink.Discovery;

internal sealed class DiscoveryPacket
{
    private const int HeaderLength = 16;
    private const int LengthAt = 4;
    private const int NonceAt = 8;
    private const int ChecksumAt = 12;
    private const uint ChecksumKey = 0x5A6B7C8D;
    private const uint ReversedPolynomial = 0xEDB88320;

    private readonly byte[] nonce = RandomNumberGenerator.GetBytes(4);

    public static byte[] KasaProbe { get; } = AutokeyCipher.Encrypt("""{"system":{"get_sysinfo":{}}}"""u8);

    public DiscoveryPacket(string publicKeyPem)
    {
        var body = TpLinkJson.Bytes(new JsonObject { ["params"] = new JsonObject { ["rsa_key"] = publicKeyPem } });
        Probe = [0x02, 0x00, 0x00, 0x01, 0, 0, 0x11, 0x00, .. nonce, 0, 0, 0, 0, .. body];
        BinaryPrimitives.WriteUInt16BigEndian(Probe.AsSpan(LengthAt), (ushort)body.Length);
        BinaryPrimitives.WriteUInt32BigEndian(Probe.AsSpan(ChecksumAt), Checksum(Probe));
    }

    public byte[] Probe { get; }

    public static FoundDevice? ReadKasaReply(byte[] reply, IPEndPoint sender)
    {
        var info = Parsed(AutokeyCipher.Decrypt(reply)).Child("system").Child("get_sysinfo");
        var type = info.Text("type") ?? info.Text("mic_type") ?? string.Empty;
        return MacAddress.Normalise(info.Text("mac") ?? info.Text("mic_mac")) is { } mac && IsSupportedType(type)
            ? new FoundDevice(mac, sender, DeviceSpeech.KasaTcp, true, 0, info.Text("model") ?? "Kasa device")
            : null;
    }

    public FoundDevice? ReadReply(byte[] reply, IPEndPoint sender)
    {
        if (reply.Length <= HeaderLength
            || !reply.AsSpan(NonceAt, nonce.Length).SequenceEqual(nonce)
            || BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(ChecksumAt)) != Checksum(reply))
        {
            return null;
        }

        var result = Parsed(reply.AsSpan(HeaderLength)).Child("result");
        var type = result.Text("device_type") ?? string.Empty;
        if (MacAddress.Normalise(result.Text("mac")) is not { } mac || !IsSupportedType(type))
        {
            return null;
        }

        var scheme = result.Child("mgt_encrypt_schm");
        var port = scheme.Integer("http_port") is > 0 and <= IPEndPoint.MaxPort and var announced ? announced : 80;
        var speech = scheme.Flag("is_support_https") == true
            ? DeviceSpeech.Unsupported
            : scheme.Text("encrypt_type") switch
            {
                "KLAP" => DeviceSpeech.Klap,
                "AES" => DeviceSpeech.Passthrough,
                _ => DeviceSpeech.Unsupported,
            };
        return new FoundDevice(
            mac, new IPEndPoint(sender.Address, port), speech, type.StartsWith("IOT.", StringComparison.OrdinalIgnoreCase),
            scheme.Integer("lv") ?? 1, result.Text("device_model") ?? "Tapo device");
    }

    private static bool IsSupportedType(string type) =>
        ((string[])["PLUG", "BULB", "SWITCH"]).Any(part => type.Contains(part, StringComparison.OrdinalIgnoreCase));

    private static JsonObject? Parsed(ReadOnlySpan<byte> body)
    {
        try
        {
            return TpLinkJson.Parse(body);
        }
        catch (TpLinkDamagedReplyException)
        {
            return null;
        }
    }

    private static uint Checksum(ReadOnlySpan<byte> packet)
    {
        Span<byte> key = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(key, ChecksumKey);
        var crc = Update(uint.MaxValue, packet[..ChecksumAt]);
        crc = Update(crc, key);
        return ~Update(crc, packet[HeaderLength..]);
    }

    private static uint Update(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ ReversedPolynomial;
            }
        }

        return crc;
    }
}
