using AwesomeAssertions;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Ble.Decoding;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class EspHomeAdvertisementMapperTests
{
    [Fact]
    public void FormatMac_PacksLow6BytesBigEndian_AsUppercaseColonHex()
    {
        EspHomeAdvertisementMapper.FormatMac(0xA4C138000001).Should().Be("A4:C1:38:00:00:01");
    }

    [Fact]
    public void FormatMac_PadsLeadingZeroBytes()
    {
        EspHomeAdvertisementMapper.FormatMac(0x0000000000FF).Should().Be("00:00:00:00:00:FF");
    }

    [Theory]
    [InlineData("FE95", "0000fe95-0000-1000-8000-00805f9b34fb")]
    [InlineData("fe95", "0000fe95-0000-1000-8000-00805f9b34fb")]
    [InlineData("0xFE95", "0000fe95-0000-1000-8000-00805f9b34fb")]
    [InlineData("FCD2", "0000fcd2-0000-1000-8000-00805f9b34fb")]
    [InlineData("0000FE95-0000-1000-8000-00805F9B34FB", "0000fe95-0000-1000-8000-00805f9b34fb")]
    public void NormalizeUuid_ExpandsShortAndLowercases(string input, string expected)
    {
        EspHomeAdvertisementMapper.NormalizeUuid(input).Should().Be(expected);
    }

    [Fact]
    public void NormalizeUuid_UShort_ExpandsToCanonicalBaseForm()
    {
        EspHomeAdvertisementMapper.NormalizeUuid((ushort)0xFE95).Should().Be("0000fe95-0000-1000-8000-00805f9b34fb");
    }

    [Fact]
    public void FromPerDeviceAdvertisement_MapsAddressNameRssiServiceAndManufacturerData()
    {
        var m = new BluetoothLEAdvertisementResponse
        {
            Address = 0xA4C138000001,
            Name = ByteString.CopyFromUtf8("LYWSD03"),
            Rssi = -63,
            ServiceData = { new BluetoothServiceData { Uuid = "FE95", Data = ByteString.CopyFrom(0x01, 0x02) } },
            ManufacturerData = { new BluetoothServiceData { Uuid = "0499", Data = ByteString.CopyFrom(0x0A, 0x0B) } },
        };

        var adv = EspHomeAdvertisementMapper.FromPerDeviceAdvertisement(m);

        adv.Address.Should().Be("A4:C1:38:00:00:01");
        adv.Name.Should().Be("LYWSD03");
        adv.Rssi.Should().Be((short)-63);
        adv.ServiceData.Should().ContainKey("0000fe95-0000-1000-8000-00805f9b34fb");
        adv.ManufacturerData.Should().ContainKey((ushort)0x0499);
    }

    [Fact]
    public void FromRaw_WalksGap_ToServiceDataAndName()
    {
        var gap = new byte[] { 0x03, 0x09, 0x41, 0x42, 0x06, 0x16, 0x95, 0xFE, 0x01, 0x02, 0x03 };
        var m = new BluetoothLERawAdvertisement { Address = 0xA4C138000001, Rssi = -50, Data = ByteString.CopyFrom(gap) };

        var adv = EspHomeAdvertisementMapper.FromRaw(m);

        adv.Address.Should().Be("A4:C1:38:00:00:01");
        adv.Name.Should().Be("AB");
        adv.ServiceData.Should().ContainKey("0000fe95-0000-1000-8000-00805f9b34fb");
        adv.ServiceData["0000fe95-0000-1000-8000-00805f9b34fb"].Should().Equal(0x01, 0x02, 0x03);
    }

    [Fact]
    public void GoldenFixture_MappedAdvertisement_DecryptsThroughMiBeaconDecoder()
    {
        const string mac = "A4:C1:38:02:83:F4";
        var store = new InMemoryBindkeyStore();
        store.SetBindkey(mac, Convert.FromHexString("e9ea895fac7cca6d30532432a516f3a8"));

        var fe95 = new byte[]
        {
            0x58, 0x58, 0x5B, 0x05, 0x50, 0xF4, 0x83, 0x02, 0x38, 0xC1, 0xA4,
            0x95, 0xEF, 0x58, 0x76, 0x3C, 0x26, 0x00, 0x00, 0x97, 0xE2, 0xAB, 0xB5,
        };

        var response = new BluetoothLEAdvertisementResponse
        {
            Address = 0xA4C1380283F4,
            Rssi = -60,
            ServiceData = { new BluetoothServiceData { Uuid = "fe95", Data = ByteString.CopyFrom(fe95) } },
        };

        var adv = EspHomeAdvertisementMapper.FromPerDeviceAdvertisement(response);
        adv.Address.Should().Be(mac);

        var parser = new BleAdvertisementParser(new IBleDecoder[]
        {
            new MiBeaconDecoder(store, NullLogger<MiBeaconDecoder>.Instance),
            new BTHomeDecoder(),
        });

        var data = parser.Parse(adv)!;

        data.Vendor.Should().Be("Xiaomi");
        data.Telemetry.Should().ContainKey("humidity").WhoseValue.Should().Be(46.7);
        data.Capabilities.Should().Contain("Humidity");
    }

    [Theory]
    [InlineData(new byte[] { 0x02, 0x01, 0x06, 0x05, 0x16, 0x95, 0xFE, 0x30, 0x58 }, true)]
    [InlineData(new byte[] { 0x04, 0x16, 0xD2, 0xFC, 0x40 }, true)]
    [InlineData(new byte[] { 0x05, 0x16, 0x0F, 0x18, 0x64, 0x00 }, false)]
    [InlineData(new byte[] { 0x05, 0xFF, 0x95, 0xFE, 0x01, 0x02 }, false)]
    [InlineData(new byte[] { 0x02, 0x01, 0x06, 0x00, 0x04, 0x16, 0xD2, 0xFC, 0x40 }, false)]
    [InlineData(new byte[] { 0x09, 0x16, 0x95, 0xFE }, false)]
    [InlineData(new byte[] { 0x02, 0x16, 0x95 }, false)]
    [InlineData(new byte[] { 0x03, 0x16, 0x95, 0xFE }, true)]
    [InlineData(new byte[] { }, false)]
    public void CarriesSensorServiceData_Raw_AgreesWithWhatTheGapParserWouldHandTheDecoders(byte[] gap, bool expected)
    {
        EspHomeAdvertisementMapper.CarriesSensorServiceData(gap).Should().Be(expected);

        var parsed = GapAdvertisementParser.Parse(gap).ServiceData.Keys;
        parsed.Any(u => u is 0xFE95 or 0xFCD2).Should().Be(expected);
    }

    [Theory]
    [InlineData("FE95", true)]
    [InlineData("0xFE95", true)]
    [InlineData("0000fcd2-0000-1000-8000-00805f9b34fb", true)]
    [InlineData("180F", false)]
    public void CarriesSensorServiceData_PerDeviceAdvertisement_MatchesAnyUuidForm(string uuid, bool expected)
    {
        var m = new BluetoothLEAdvertisementResponse
        {
            ServiceData = { new BluetoothServiceData { Uuid = uuid, Data = ByteString.CopyFrom(0x40) } },
        };

        EspHomeAdvertisementMapper.CarriesSensorServiceData(m).Should().Be(expected);
    }
}
