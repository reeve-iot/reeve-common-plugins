using System.Buffers.Binary;

namespace Reeve.Plugins.Broadlink.Devices;

internal static class BroadlinkCodes
{
    private const byte InfraredType = 0x26;
    private const byte Rm4RfType = 0xB1;
    private const byte Rm4RfSecondByte = 0xC0;
    private const int Rm4RfHeaderLength = 8;
    private const int LongGapTicks = 100;
    private const uint MinCarrierKilohertz = 300_000;
    private const uint MaxCarrierKilohertz = 950_000;

    public static bool IsRadioCode(ReadOnlySpan<byte> packet) =>
        (!packet.IsEmpty && packet[0] is Rm4RfType or 0xB2 or 0xB4 or 0xD7) || IsRm4RfPacket(packet);

    public static bool IsRm4RfPacket(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < Rm4RfHeaderLength)
        {
            return false;
        }

        if (packet[0] == Rm4RfType)
        {
            return true;
        }

        if (packet[0] == InfraredType || packet[1] != Rm4RfSecondByte || BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]) < 4)
        {
            return false;
        }

        var carrier = BinaryPrimitives.ReadUInt32LittleEndian(packet[4..]);
        return carrier is >= MinCarrierKilohertz and <= MaxCarrierKilohertz;
    }

    public static byte[] RealignRfCapture(byte[] packet)
    {
        if (packet.Length <= Rm4RfHeaderLength || !IsRm4RfPacket(packet))
        {
            return packet;
        }

        var statedLength = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(2));
        var end = Math.Min(4 + statedLength, packet.Length);
        var offsets = new List<int>();
        var gapOnOffSlot = false;
        var gaps = 0;
        var index = Rm4RfHeaderLength;
        while (index < end)
        {
            offsets.Add(index);
            int ticks = packet[index++];
            if (ticks == 0)
            {
                if (index + 2 > end)
                {
                    return packet;
                }

                ticks = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(index));
                index += 2;
            }

            if (ticks >= LongGapTicks)
            {
                gaps++;
                gapOnOffSlot |= (offsets.Count - 1) % 2 != 0;
            }
        }

        if (gaps < 2 || gapOnOffSlot)
        {
            return packet;
        }

        var drop = offsets[1] - offsets[0];
        var realigned = new byte[packet.Length - drop];
        packet.AsSpan(0, offsets[0]).CopyTo(realigned);
        packet.AsSpan(offsets[1]).CopyTo(realigned.AsSpan(offsets[0]));
        BinaryPrimitives.WriteUInt16LittleEndian(realigned.AsSpan(2), (ushort)(statedLength - drop));
        return realigned;
    }
}
