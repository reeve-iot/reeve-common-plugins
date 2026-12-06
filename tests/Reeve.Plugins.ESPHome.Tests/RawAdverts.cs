using Google.Protobuf;

namespace Reeve.Plugins.ESPHome.Tests;

internal static class RawAdverts
{
    public static BluetoothLERawAdvertisement Raw(ulong address, byte[] gap, int rssi = -70) => new()
    {
        Address = address,
        Rssi = rssi,
        AddressType = 1,
        Data = ByteString.CopyFrom(gap),
    };

    public static byte[] ServiceData16(ushort uuid, byte[] payload) =>
        new byte[] { 0x16, (byte)uuid, (byte)(uuid >> 8) }.Concat(payload).ToArray();

    public static byte[] ManufacturerData(ushort companyId, byte[] payload) =>
        new byte[] { 0xFF, (byte)companyId, (byte)(companyId >> 8) }.Concat(payload).ToArray();

    public static byte[] Gap(params byte[][] records) =>
        records.SelectMany(record => new[] { (byte)record.Length }.Concat(record)).ToArray();
}
