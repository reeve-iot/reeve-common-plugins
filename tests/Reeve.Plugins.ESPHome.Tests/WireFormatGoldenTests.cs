using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class WireFormatGoldenTests
{
    private const string Node = "00:11:22:33:44:55";

    [Fact]
    public void Ble_telemetry_matches_the_golden_bytes()
    {
        var telemetry = new Dictionary<string, object>
        {
            ["battery"] = 80, ["temperature"] = 21.5, ["humidity"] = 46.7, ["illuminance"] = 1234u,
            ["conductivity"] = (ushort)300, ["smoke"] = true,
        };

        EspHomeBleCanonicalMapper.ToRawStateJson(telemetry).Should().Be(BleGolden);
    }

    [Fact]
    public async Task Node_states_and_stored_channel_numbers_match_the_golden_bytes()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        var hostServices = Substitute.For<IPluginHostServices>();
        var storage = TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(NullLogger.Instance);
        var plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "false" } }, hostServices);
        var emitted = DeviceEventLog.AttachTo(hostServices);
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await emitted.WaitForStateAsync($"{Node}/#switches");
        await emitted.WaitForStateAsync($"{Node}/temp1");
        await emitted.WaitForStateAsync($"{Node}/thermostat1");
        await plugin.StopAsync(default);

        Raw(emitted, "#switches").Should().Equal(SwitchesGolden);
        Raw(emitted, "temp1").Should().Equal(TemperatureGolden);
        Raw(emitted, "thermostat1").Should().Equal(ThermostatGolden);
        var stored = await storage.GetBytesAsync("channels/" + ObjectStorageBindkeyStore.Normalize(Node), default);
        Encoding.UTF8.GetString(stored!).Should().Be(ChannelNumbersGolden);
    }

    private static string[] Raw(DeviceEventLog log, string entity) =>
        log.States.Where(s => s.SourceId == $"{Node}/{entity}").Select(s => s.RawJson).Distinct().ToArray();

    private const string BleGolden = @"{""battery"":80,""temperature"":21.5,""humidity"":46.7,""illuminance"":1234,""conductivity"":300,""smoke"":true}";
    private static readonly string[] SwitchesGolden = [@"{""switch.channels[0].isOn"":true}"];
    private static readonly string[] TemperatureGolden = [@"{""temperature"":21.5}"];
    private static readonly string[] ThermostatGolden = [@"{""current_temperature"":20.5,""target_temperature"":22,""mode"":""Off""}"];
    private const string ChannelNumbersGolden = @"{""relay1"":0}";
}
