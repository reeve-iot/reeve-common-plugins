using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Ble.Decoding;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeBleProxyTests
{
    private const string Node = "esphome-proxy";
    private const ulong Address = 0xA4C138000001;
    private const string BleSourceId = Node + "/ble/A4:C1:38:00:00:01";
    private const string MiUuid = "fe95";

    private static readonly byte[] TempFrame = { 0x40, 0x20, 0x5B, 0x05, 0x01, 0x04, 0x10, 0x02, 0xFA, 0x00 };
    private static readonly byte[] HumidityFrame = { 0x40, 0x20, 0x5B, 0x05, 0x02, 0x06, 0x10, 0x02, 0xD3, 0x01 };
    private static readonly byte[] BatteryFrame = { 0x40, 0x20, 0x5B, 0x05, 0x03, 0x0A, 0x10, 0x01, 0x64 };

    private static BluetoothLEAdvertisementResponse Advert(byte[] fe95, ulong address = Address) => new()
    {
        Address = address,
        Rssi = -58,
        ServiceData = { new BluetoothServiceData { Uuid = MiUuid, Data = ByteString.CopyFrom(fe95) } },
    };

    private static ESPHomePlugin NewPlugin(MockESPHomeServer server, out IPluginHostServices host,
        BleSensorTable? sensors = null, params IBleDecoder[] leadingDecoders)
    {
        host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);
        return new ESPHomePlugin(
            Guid.NewGuid(), new Dictionary<string, string> { ["MdnsEnabled"] = "false" }, host, leadingDecoders)
        {
            BleSensors = sensors ?? new BleSensorTable(),
        };
    }

    [Fact]
    public async Task ProxyNode_SubscribesToBleAdvertisements_AndReDiscoversAsCapabilitiesGrow()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: true);
        server.Start();
        var plugin = NewPlugin(server, out var host);
        var emitted = DeviceEventLog.AttachTo(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        server.ReceivedMessages.OfType<SubscribeBluetoothLEAdvertisementsRequest>().Should().NotBeEmpty();

        await server.PushBleAdvertisementAsync(Advert(TempFrame));
        await server.PushBleAdvertisementAsync(Advert(HumidityFrame));
        await server.PushBleAdvertisementAsync(Advert(BatteryFrame));

        await emitted.WaitForStateAsync(
            BleSourceId,
            raw => HasNumber(raw, "temperature", 25.0) && HasNumber(raw, "humidity", 46.7) && HasNumber(raw, "battery", 100));

        await host.DeviceEvents.Received().DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d =>
                d.SourceId == BleSourceId &&
                d is DiscoveredSensorDevice &&
                ((DiscoveredSensorDevice)d).Temperature != null &&
                ((DiscoveredSensorDevice)d).Humidity != null &&
                ((DiscoveredSensorDevice)d).BatteryLevel != null),
            Arg.Any<CancellationToken>());

        await host.DeviceEvents.Received().DeviceStateChangedAsync(
            BleSourceId,
            Arg.Any<CanonicalDevice>(),
            Arg.Is<string>(s => HasNumber(s, "temperature", 25.0) && HasNumber(s, "humidity", 46.7) && HasNumber(s, "battery", 100)),
            Arg.Any<CancellationToken>());

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task UndecodableAdvertisement_IsNotAnnouncedAsAnEmptyDevice()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: true);
        server.Start();
        var plugin = NewPlugin(server, out var host);
        var emitted = DeviceEventLog.AttachTo(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        await server.PushBleAdvertisementAsync(new BluetoothLEAdvertisementResponse
        {
            Address = 0x001122334455,
            Rssi = -70,
            ManufacturerData = { new BluetoothServiceData { Uuid = "004C", Data = ByteString.CopyFrom(0x02, 0x15) } },
        });

        await server.PushBleAdvertisementAsync(Advert(TempFrame));
        await emitted.WaitForDiscoveryAsync(d => d.SourceId == BleSourceId, "the following decodable beacon");

        await host.DeviceEvents.DidNotReceive().DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d.SourceId == Node + "/ble/00:11:22:33:44:55"),
            Arg.Any<CancellationToken>());

        await plugin.StopAsync(default);
    }

    private const ulong FaultyAddress = 0x001122334455;

    private static readonly byte[] TruncatedBTHome = { 0x40, 0x02, 0x10 };

    [Fact]
    public async Task TruncatedBTHomeObject_DoesNotCostTheConnection()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: true);
        server.Start();
        var plugin = NewPlugin(server, out var host);
        var emitted = DeviceEventLog.AttachTo(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        await server.PushBleAdvertisementAsync(new BluetoothLEAdvertisementResponse
        {
            Address = FaultyAddress,
            Rssi = -70,
            ServiceData = { new BluetoothServiceData { Uuid = "fcd2", Data = ByteString.CopyFrom(TruncatedBTHome) } },
        });
        await server.PushBleAdvertisementAsync(Advert(TempFrame));
        await emitted.WaitForStateAsync(BleSourceId, raw => HasNumber(raw, "temperature", 25.0));

        server.ReceivedMessages.OfType<HelloRequest>().Should().ContainSingle(
            "one advertisement from any transmitter in range must not reconnect the node and its native entities");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task DecoderFault_IsCountedAndDropsThatAdvertisementAlone()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: true);
        server.Start();
        var plugin = NewPlugin(server, out var host, null, new FaultyDecoder());
        var emitted = DeviceEventLog.AttachTo(host);
        using var failures = new DecodeFailureCounter(plugin.MetricsMeter);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        await server.PushBleAdvertisementAsync(Advert(TempFrame, FaultyAddress));
        await server.PushBleAdvertisementAsync(Advert(TempFrame));
        await emitted.WaitForStateAsync(BleSourceId, raw => HasNumber(raw, "temperature", 25.0));

        failures.Total.Should().Be(1, "a dropped advertisement must still show up somewhere an operator can see");
        server.ReceivedMessages.OfType<HelloRequest>().Should().ContainSingle(
            "a decoder fault belongs to one advertisement, not to the node's connection");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task DecoderFault_InARawBatch_DoesNotDropTheRestOfTheBatch()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: true);
        server.Start();
        var plugin = NewPlugin(server, out var host, null, new FaultyDecoder());
        var emitted = DeviceEventLog.AttachTo(host);
        using var failures = new DecodeFailureCounter(plugin.MetricsMeter);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        await server.PushBleRawAdvertisementsAsync(new BluetoothLERawAdvertisementsResponse
        {
            Advertisements =
            {
                Raw(FaultyAddress, Gap(ServiceData16(0xFE95, TempFrame))),
                Raw(Address, Gap(ServiceData16(0xFE95, TempFrame))),
            },
        });
        await emitted.WaitForStateAsync(BleSourceId, raw => HasNumber(raw, "temperature", 25.0));

        failures.Total.Should().Be(1);
        server.ReceivedMessages.OfType<HelloRequest>().Should().ContainSingle();

        await plugin.StopAsync(default);
    }

    private sealed class FaultyDecoder : IBleDecoder
    {
        public string Name => "Faulty";
        public bool CanDecode(BluetoothAdvertisement advertisement) => advertisement.Address == "00:11:22:33:44:55";
        public DeviceData Decode(BluetoothAdvertisement advertisement) => throw new ArgumentOutOfRangeException("data");
    }

    [Fact]
    public async Task RotatingPhoneAddresses_LeaveNoPerDeviceState()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: true);
        server.Start();
        var plugin = NewPlugin(server, out var host);
        var emitted = DeviceEventLog.AttachTo(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        const int batches = 20, perBatch = 10;
        for (var b = 0; b < batches; b++)
        {
            var batch = new BluetoothLERawAdvertisementsResponse();
            for (var i = 0; i < perBatch; i++)
            {
                var address = RandomResolvableAddress(b * perBatch + i);
                batch.Advertisements.Add(Raw(address, i % 2 == 0 ? AppleContinuityGap : Fe95WithoutObjectGap));
            }
            await server.PushBleRawAdvertisementsAsync(batch);
        }

        await server.PushBleRawAdvertisementsAsync(new BluetoothLERawAdvertisementsResponse
        {
            Advertisements = { Raw(Address, Gap(ServiceData16(0xFE95, TempFrame))) },
        });
        await emitted.WaitForDiscoveryAsync(d => d.SourceId == BleSourceId, "the sensor behind the phone adverts");

        plugin.BleSensors.Count.Should().Be(1, "only the sensor decoded a capability; no phone may leave state");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task SensorForgottenAfterSilence_ReturnsWithoutNarrowingItsAnnouncedCapabilities()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: true);
        server.Start();
        var clock = new ManualClock();
        var plugin = NewPlugin(server, out var host, new BleSensorTable(clock, idleTtl: TimeSpan.FromHours(1)));
        var emitted = DeviceEventLog.AttachTo(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        await server.PushBleAdvertisementAsync(Advert(TempFrame));
        await server.PushBleAdvertisementAsync(Advert(HumidityFrame));
        await emitted.WaitForDiscoveryAsync(d => IsSensor(d, BleSourceId, temperature: true, humidity: true), "both slots");

        clock.Now += TimeSpan.FromHours(3);
        const ulong other = 0xA4C138000002;
        await server.PushBleAdvertisementAsync(Advert(TempFrame, other));
        await emitted.WaitForDiscoveryAsync(d => d.SourceId == Node + "/ble/A4:C1:38:00:00:02", "the other sensor");
        plugin.BleSensors.Count.Should().Be(1, "the silent sensor was forgotten");

        await server.PushBleAdvertisementAsync(Advert(BatteryFrame));
        await emitted.WaitForDiscoveryAsync(d => IsSensor(d, BleSourceId, battery: true), "the returning sensor");

        emitted.Discovered.Last(d => d.SourceId == BleSourceId).Should().Match<TypedDiscoveredDevice>(
            d => IsSensor(d, BleSourceId, true, true, true), "discovery replaces the stored set, so it must not shrink");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task RawBTHomeAdvert_IsDecodedAndAnnounced()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: true);
        server.Start();
        var plugin = NewPlugin(server, out var host);
        var emitted = DeviceEventLog.AttachTo(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        byte[] bthome = { 0x40, 0x02, 0xC4, 0x09 };
        await server.PushBleRawAdvertisementsAsync(new BluetoothLERawAdvertisementsResponse
        {
            Advertisements = { Raw(Address, Gap(ServiceData16(0xFCD2, bthome))) },
        });

        await emitted.WaitForStateAsync(BleSourceId, raw => HasNumber(raw, "temperature", 25.0));

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task NonProxyNode_DoesNotSubscribe()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: false);
        server.Start();
        var plugin = NewPlugin(server, out _);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        server.ReceivedMessages.OfType<SubscribeBluetoothLEAdvertisementsRequest>().Should().BeEmpty();

        await plugin.StopAsync(default);
    }

    private static readonly byte[] AppleContinuityGap =
        { 0x02, 0x01, 0x1A, 0x0A, 0xFF, 0x4C, 0x00, 0x10, 0x05, 0x01, 0x18, 0x7A, 0x3B, 0x22 };

    private static readonly byte[] Fe95WithoutObjectGap = Gap(ServiceData16(0xFE95, new byte[] { 0x00, 0x20, 0x5B, 0x05, 0x07 }));

    private static ulong RandomResolvableAddress(int seed) =>
        0x4000_0000_0000UL | (unchecked((ulong)seed * 0x9E37_79B9_7F4A_7C15UL) & 0x3FFF_FFFF_FFFFUL);

    private static BluetoothLERawAdvertisement Raw(ulong address, byte[] gap) => new()
    {
        Address = address,
        Rssi = -70,
        AddressType = 1,
        Data = ByteString.CopyFrom(gap),
    };

    private static byte[] ServiceData16(ushort uuid, byte[] payload) =>
        new byte[] { 0x16, (byte)uuid, (byte)(uuid >> 8) }.Concat(payload).ToArray();

    private static byte[] Gap(byte[] record) => new[] { (byte)record.Length }.Concat(record).ToArray();

    private static bool IsSensor(TypedDiscoveredDevice d, string sourceId, bool temperature = false, bool humidity = false, bool battery = false) =>
        d is DiscoveredSensorDevice s && s.SourceId == sourceId
        && (!temperature || s.Temperature != null) && (!humidity || s.Humidity != null) && (!battery || s.BatteryLevel != null);

    private sealed class DecodeFailureCounter : IDisposable
    {
        private readonly MeterListener listener = new();
        private long total;

        public DecodeFailureCounter(Meter meter)
        {
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter, meter) && instrument.Name == "reeve_esphome_ble_decode_failures_total")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref total, value));
            listener.Start();
        }

        public long Total => Interlocked.Read(ref total);

        public void Dispose() => listener.Dispose();
    }

    private static bool HasNumber(string json, string key, double expected)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty(key, out var v)
            && v.ValueKind == System.Text.Json.JsonValueKind.Number
            && Math.Abs(v.GetDouble() - expected) < 1e-6;
    }
}
