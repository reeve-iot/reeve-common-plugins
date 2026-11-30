using AwesomeAssertions;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ReportedKeysTests
{
    private const string Node = "esphome-proxy";
    private const ulong Address = 0xA4C138000001;
    private const string BleSourceId = Node + "/ble/A4:C1:38:00:00:01";
    private const string MiUuid = "fe95";

    private static readonly byte[] TempFrame = { 0x40, 0x20, 0x5B, 0x05, 0x01, 0x04, 0x10, 0x02, 0xFA, 0x00 };
    private static readonly byte[] BatteryFrame = { 0x40, 0x20, 0x5B, 0x05, 0x03, 0x0A, 0x10, 0x01, 0x64 };

    private static readonly Guid DeviceId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static readonly DiscoveredSensorDevice Meter = new(
        "meter", "meter", SourceTopic: null,
        Temperature: new DiscoveredNumericFeature("temperature", "Temperature", IsControllable: false),
        Energy: new DiscoveredNumericFeature("energy", "Energy", IsControllable: false));

    [Fact]
    public void A_message_reports_the_canonical_key_of_the_state_key_it_carried()
    {
        var canonical = Parse("""{"temperature":21.5,"energy":5}""", Keys("energy"));

        canonical!.ReportedKeys.Should().BeEquivalentTo(["sensor.energy"]);
    }

    [Fact]
    public void A_caller_that_says_nothing_about_the_message_leaves_the_keys_unknown()
    {
        var canonical = ESPHomeStateParser.Parse(
            Meter, DeviceId, sourceId: "meter", friendlyName: "meter",
            rawPayload: """{"energy":5}""", online: true, lastUpdateUtc: null);

        canonical!.ReportedKeys.Should().BeNull();
    }

    [Fact]
    public void A_message_that_carried_nothing_reports_no_keys()
    {
        var canonical = Parse("""{"energy":5}""", Keys());

        canonical!.ReportedKeys.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task A_BLE_state_reports_only_the_keys_of_the_advertisement_behind_it()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: true);
        server.Start();
        var host = NewHost();
        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["MdnsEnabled"] = "false" }, host);
        var emitted = DeviceEventLog.AttachTo(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        await server.PushBleAdvertisementAsync(Advert(TempFrame));
        await emitted.WaitForStateAsync(BleSourceId, raw => raw.Contains("temperature", StringComparison.Ordinal));
        await server.PushBleAdvertisementAsync(Advert(BatteryFrame));
        await emitted.WaitForStateAsync(BleSourceId, raw => raw.Contains("battery", StringComparison.Ordinal));

        var last = emitted.States.Last(s => s.SourceId == BleSourceId);
        last.RawJson.Should().Contain("temperature", "the merge keeps what earlier frames decoded");
        last.Device.ReportedKeys.Should().BeEquivalentTo(["sensor.batteryLevel"],
            "only the battery object arrived in the advertisement that produced this state");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task The_state_a_node_dumps_when_it_subscribes_reports_no_keys_and_the_next_one_reports_its_own()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var host = NewHost();
        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["MdnsEnabled"] = "false" }, host);
        var emitted = DeviceEventLog.AttachTo(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);
        await emitted.WaitForStateAsync($"{Node}/temp1");

        emitted.States.First(s => s.SourceId == $"{Node}/temp1").Device.ReportedKeys
            .Should().NotBeNull().And.BeEmpty("the dump re-sends what the node already held");

        await server.PushSensorStateAsync(102, 22.5f);
        await emitted.WaitForStateAsync($"{Node}/temp1", raw => raw.Contains("22.5", StringComparison.Ordinal));

        emitted.States.Last(s => s.SourceId == $"{Node}/temp1").Device.ReportedKeys
            .Should().BeEquivalentTo(["sensor.temperature"]);

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_reconnect_arms_the_dump_again_so_the_replayed_state_reports_no_keys()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var host = NewHost();
        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["MdnsEnabled"] = "false" }, host);
        var emitted = DeviceEventLog.AttachTo(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);
        await emitted.WaitForStateAsync($"{Node}/temp1");
        await server.PushSensorStateAsync(102, 22.5f);
        await TestWaits.WaitUntilAsync(
            () => emitted.States.Count(s => s.SourceId == $"{Node}/temp1") >= 2, "the node's own reading");

        var before = emitted.States.Count(s => s.SourceId == $"{Node}/temp1");
        server.DropConnections();
        await TestWaits.WaitUntilAsync(
            () => emitted.States.Count(s => s.SourceId == $"{Node}/temp1") > before,
            "the dump of the reconnected node", TimeSpan.FromSeconds(30));

        emitted.States.Last(s => s.SourceId == $"{Node}/temp1").Device.ReportedKeys
            .Should().NotBeNull().And.BeEmpty();

        await plugin.StopAsync(default);
    }

    private static IPluginHostServices NewHost()
    {
        var host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);
        return host;
    }

    private static BluetoothLEAdvertisementResponse Advert(byte[] fe95) => new()
    {
        Address = Address,
        Rssi = -58,
        ServiceData = { new BluetoothServiceData { Uuid = MiUuid, Data = ByteString.CopyFrom(fe95) } },
    };

    private static CanonicalDevice? Parse(string payload, IReadOnlySet<string> reported) =>
        ESPHomeStateParser.Parse(
            Meter, DeviceId, sourceId: "meter", friendlyName: "meter",
            rawPayload: payload, online: true, lastUpdateUtc: null, reportedStateKeys: reported);

    private static IReadOnlySet<string> Keys(params string[] keys) =>
        new HashSet<string>(keys, StringComparer.Ordinal);
}
