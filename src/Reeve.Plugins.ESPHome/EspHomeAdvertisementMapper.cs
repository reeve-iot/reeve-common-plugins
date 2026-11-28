using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Reeve.Ble.Decoding;

namespace Reeve.Plugins.ESPHome;

internal static class EspHomeAdvertisementMapper
{
    private const ushort MiBeaconUuid = 0xFE95;
    private const ushort BTHomeUuid = 0xFCD2;

    public static bool CarriesSensorServiceData(ReadOnlySpan<byte> gap)
    {
        var pos = 0;
        while (pos < gap.Length)
        {
            int length = gap[pos];
            if (length == 0 || pos + 1 + length > gap.Length)
            {
                return false;
            }

            if (gap[pos + 1] == 0x16 && length >= 3 && IsSensorUuid(BinaryPrimitives.ReadUInt16LittleEndian(gap.Slice(pos + 2, 2))))
            {
                return true;
            }

            pos += 1 + length;
        }

        return false;
    }

    public static bool CarriesSensorServiceData(BluetoothLEAdvertisementResponse m)
    {
        foreach (var sd in m.ServiceData)
        {
            var uuid = NormalizeUuid(sd.Uuid);
            if (uuid == MiBeaconUuid128 || uuid == BTHomeUuid128)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSensorUuid(ushort uuid) => uuid is MiBeaconUuid or BTHomeUuid;

    private static readonly string MiBeaconUuid128 = NormalizeUuid(MiBeaconUuid);
    private static readonly string BTHomeUuid128 = NormalizeUuid(BTHomeUuid);

    public static BluetoothAdvertisement FromPerDeviceAdvertisement(BluetoothLEAdvertisementResponse m)
    {
        var serviceData = new Dictionary<string, byte[]>();
        foreach (var sd in m.ServiceData)
        {
            serviceData[NormalizeUuid(sd.Uuid)] = sd.Data.ToByteArray();
        }

        var manufacturerData = new Dictionary<ushort, byte[]>();
        foreach (var md in m.ManufacturerData)
        {
            if (TryParseCompanyId(md.Uuid, out var companyId))
            {
                manufacturerData[companyId] = md.Data.ToByteArray();
            }
        }

        var name = m.Name.Length > 0 ? m.Name.ToStringUtf8() : null;
        return new BluetoothAdvertisement(FormatMac(m.Address), name, (short)m.Rssi, manufacturerData, serviceData, DateTimeOffset.UtcNow);
    }

    public static BluetoothAdvertisement FromRaw(BluetoothLERawAdvertisement m)
    {
        var gap = GapAdvertisementParser.Parse(m.Data.Span);

        var serviceData = new Dictionary<string, byte[]>();
        foreach (var kv in gap.ServiceData)
        {
            serviceData[NormalizeUuid(kv.Key)] = kv.Value;
        }

        var manufacturerData = new Dictionary<ushort, byte[]>(gap.ManufacturerData);
        return new BluetoothAdvertisement(FormatMac(m.Address), gap.LocalName, (short)m.Rssi, manufacturerData, serviceData, DateTimeOffset.UtcNow);
    }

    public static string FormatMac(ulong address)
    {
        var sb = new StringBuilder(17);
        for (var shift = 40; shift >= 0; shift -= 8)
        {
            if (sb.Length > 0) sb.Append(':');
            sb.Append(((address >> shift) & 0xFF).ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    public static string NormalizeUuid(string uuid)
    {
        var u = uuid.Trim();
        if (u.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            u = u[2..];
        }

        if (u.Contains('-'))
        {
            return u.ToLowerInvariant();
        }

        if (u.Length <= 4 && ushort.TryParse(u, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var short16))
        {
            return NormalizeUuid(short16);
        }

        return u.Length switch
        {
            <= 8 => $"{u.PadLeft(8, '0').ToLowerInvariant()}-0000-1000-8000-00805f9b34fb",
            _ => u.ToLowerInvariant(),
        };
    }

    public static string NormalizeUuid(ushort uuid) =>
        $"0000{uuid.ToString("x4", CultureInfo.InvariantCulture)}-0000-1000-8000-00805f9b34fb";

    private static bool TryParseCompanyId(string raw, out ushort companyId)
    {
        var s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            s = s[2..];
        }
        return ushort.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out companyId);
    }
}
