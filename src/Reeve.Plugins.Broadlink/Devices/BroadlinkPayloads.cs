using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Reeve.Plugins.Broadlink.Protocol;

namespace Reeve.Plugins.Broadlink.Devices;

internal static class BroadlinkPayloads
{
    public static byte[] Sp2CheckPower() => Sixteen(1);

    public static byte[] Sp2SetPower(byte state)
    {
        var packet = Sixteen(2);
        packet[4] = state;
        return packet;
    }

    public static byte[] Sp2sGetEnergy() => Sixteen(4);

    public static double Sp2sEnergy(ReadOnlySpan<byte> payload)
    {
        Require(payload, 7);
        return (payload[4] | payload[5] << 8 | payload[6] << 16) / 1000.0;
    }

    public static byte[] Sp3sGetEnergy() => [8, 0, 254, 1, 5, 1, 0, 0, 0, 45];

    public static double Sp3sEnergy(ReadOnlySpan<byte> payload)
    {
        Require(payload, 8);
        return (Bcd(payload[7]) * 10000 + Bcd(payload[6]) * 100 + Bcd(payload[5])) / 100.0;
    }

    public static byte PowerByte(ReadOnlySpan<byte> payload)
    {
        Require(payload, 5);
        return payload[4];
    }

    public static byte[] JsonRequest(BroadlinkFamily family, byte flag, string json)
    {
        var data = Encoding.UTF8.GetBytes(json);
        if (family == BroadlinkFamily.Sp4)
        {
            var packet = new byte[12 + data.Length];
            WriteJsonHeader(packet, flag, data.Length);
            data.CopyTo(packet, 12);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), BroadlinkWire.Checksum(packet));
            return packet;
        }

        var framed = new byte[14 + data.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(framed, (ushort)(12 + data.Length));
        WriteJsonHeader(framed.AsSpan(2), flag, data.Length);
        data.CopyTo(framed, 14);
        BinaryPrimitives.WriteUInt16LittleEndian(framed.AsSpan(6), BroadlinkWire.Checksum(framed.AsSpan(2)));
        return framed;
    }

    public static JsonObject JsonReply(BroadlinkFamily family, ReadOnlySpan<byte> payload)
    {
        var lengthAt = family == BroadlinkFamily.Sp4 ? 0x08 : 0x0A;
        Require(payload, lengthAt + 4);
        var length = BinaryPrimitives.ReadInt32LittleEndian(payload[lengthAt..]);
        var start = lengthAt + 4;
        if (length < 0 || start + length > payload.Length)
        {
            throw new BroadlinkProtocolException("The device sent a state whose stated length exceeds the reply.");
        }

        try
        {
            return JsonNode.Parse(payload.Slice(start, length)) as JsonObject
                ?? throw new BroadlinkProtocolException("The device sent a state that is not a JSON object.");
        }
        catch (System.Text.Json.JsonException)
        {
            throw new BroadlinkProtocolException("The device sent a state that is not valid JSON.");
        }
    }

    public static byte[] Mp1CheckPower()
    {
        var packet = Mp1Header(0x0A, 0xAE);
        packet[0x08] = 0x01;
        return packet;
    }

    public static byte[] Mp1SetPower(int socket, bool on)
    {
        var mask = (byte)(1 << (socket - 1));
        var packet = Mp1Header(0x0D, (byte)(0xB2 + (on ? mask << 1 : mask)));
        packet[0x08] = 0x02;
        packet[0x0A] = 0x03;
        packet[0x0D] = mask;
        packet[0x0E] = on ? mask : (byte)0;
        return packet;
    }

    public static bool[] Mp1Sockets(ReadOnlySpan<byte> payload)
    {
        Require(payload, 0x0F);
        var bits = payload[0x0E];
        return [(bits & 1) != 0, (bits & 2) != 0, (bits & 4) != 0, (bits & 8) != 0];
    }

    public static byte[] Mp1sGetState()
    {
        var packet = Mp1Header(0x0E, 0xB2);
        packet[0x08] = 0x01;
        packet[0x0A] = 0x04;
        return packet;
    }

    public static BroadlinkReading Mp1sState(ReadOnlySpan<byte> payload, IReadOnlyList<bool> sockets)
    {
        Require(payload, 32);
        return new BroadlinkReading
        {
            Channels = sockets,
            Volts = Bcd(payload[18]) * 10 + Bcd(payload[17]) * 0.1,
            Amperes = Bcd(payload[21]) + Bcd(payload[20]) * 0.01 + Bcd(payload[19]) * 0.0001,
            PowerWatts = Bcd(payload[24]) * 100 + Bcd(payload[23]) + Bcd(payload[22]) * 0.01,
            EnergyKilowattHours = Bcd(payload[28]) * 10000 + Bcd(payload[27]) * 100 + Bcd(payload[26]) + Bcd(payload[25]) * 0.01,
        };
    }

    public static byte[] A1CheckSensors() => [0x01];

    public static BroadlinkReading A1Sensors(ReadOnlySpan<byte> payload)
    {
        Require(payload, 0x0D);
        return new BroadlinkReading
        {
            TemperatureCelsius = payload[0x04] + payload[0x05] / 10.0,
            HumidityPercent = payload[0x06] + payload[0x07] / 10.0,
            LightLevel = payload[0x08],
            AirQualityLevel = payload[0x0A],
            NoiseLevel = payload[0x0C],
        };
    }

    public static BroadlinkReading A2Sensors(ReadOnlySpan<byte> payload)
    {
        Require(payload, 0x17);
        return new BroadlinkReading
        {
            Pm10 = BinaryPrimitives.ReadUInt16BigEndian(payload[0x0D..]),
            Pm25 = BinaryPrimitives.ReadUInt16BigEndian(payload[0x0F..]),
            Pm1 = BinaryPrimitives.ReadUInt16BigEndian(payload[0x11..]),
            TemperatureCelsius = BinaryPrimitives.ReadUInt16BigEndian(payload[0x13..]),
            HumidityPercent = BinaryPrimitives.ReadUInt16BigEndian(payload[0x15..]),
        };
    }

    public static byte[] RemoteRequest(BroadlinkFamily family, uint command, ReadOnlySpan<byte> data)
    {
        if (family is BroadlinkFamily.RmMini or BroadlinkFamily.RmPro)
        {
            var packet = new byte[4 + data.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(packet, command);
            data.CopyTo(packet.AsSpan(4));
            return packet;
        }

        var framed = new byte[6 + data.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(framed, (ushort)(data.Length + 4));
        BinaryPrimitives.WriteUInt32LittleEndian(framed.AsSpan(2), command);
        data.CopyTo(framed.AsSpan(6));
        return framed;
    }

    public static byte[] RemoteReply(BroadlinkFamily family, ReadOnlySpan<byte> payload)
    {
        if (family is BroadlinkFamily.RmMini or BroadlinkFamily.RmPro)
        {
            return payload.Length <= 4 ? [] : payload[4..].ToArray();
        }

        Require(payload, 2);
        var end = BinaryPrimitives.ReadUInt16LittleEndian(payload) + 2;
        if (end > payload.Length)
        {
            throw new BroadlinkProtocolException("The remote sent a reply whose stated length exceeds the datagram.");
        }

        return end <= 6 ? [] : payload[6..end].ToArray();
    }

    public static BroadlinkReading RmProSensors(ReadOnlySpan<byte> data)
    {
        Require(data, 2);
        return new BroadlinkReading { TemperatureCelsius = (sbyte)data[0] + (sbyte)data[1] / 10.0 };
    }

    public static BroadlinkReading Rm4Sensors(ReadOnlySpan<byte> data)
    {
        Require(data, 4);
        if (!data[..4].ContainsAnyExcept((byte)0))
        {
            return new BroadlinkReading();
        }

        return new BroadlinkReading
        {
            TemperatureCelsius = (sbyte)data[0] + (sbyte)data[1] / 100.0,
            HumidityPercent = data[2] + data[3] / 100.0,
        };
    }

    public static (bool Found, double Megahertz) Frequency(ReadOnlySpan<byte> data)
    {
        Require(data, 5);
        return (data[0] != 0, BinaryPrimitives.ReadUInt32LittleEndian(data[1..]) / 1000.0);
    }

    public static byte[] FrequencyArgument(double megahertz)
    {
        var data = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)(megahertz * 1000));
        return data;
    }

    private static byte[] Sixteen(byte first)
    {
        var packet = new byte[16];
        packet[0] = first;
        return packet;
    }

    private static byte[] Mp1Header(byte length, byte checksum)
    {
        var packet = new byte[16];
        packet[0x00] = length;
        packet[0x02] = 0xA5;
        packet[0x03] = 0xA5;
        packet[0x04] = 0x5A;
        packet[0x05] = 0x5A;
        packet[0x06] = checksum;
        packet[0x07] = 0xC0;
        return packet;
    }

    private static void WriteJsonHeader(Span<byte> header, byte flag, int dataLength)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(header, 0xA5A5);
        BinaryPrimitives.WriteUInt16LittleEndian(header[2..], 0x5A5A);
        header[6] = flag;
        header[7] = 0x0B;
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], dataLength);
    }

    private static int Bcd(byte value)
    {
        var high = value >> 4;
        var low = value & 0x0F;
        if (high > 9 || low > 9)
        {
            throw new BroadlinkProtocolException(
                string.Create(CultureInfo.InvariantCulture, $"The device sent 0x{value:X2} where a decimal digit pair was expected."));
        }

        return high * 10 + low;
    }

    private static void Require(ReadOnlySpan<byte> payload, int length)
    {
        if (payload.Length < length)
        {
            throw new BroadlinkProtocolException(
                $"The device sent {payload.Length} bytes where at least {length} were expected.");
        }
    }
}
