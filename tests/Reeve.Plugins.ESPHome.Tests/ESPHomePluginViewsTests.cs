using AwesomeAssertions;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomePluginViewsTests
{
    private static IPluginHostServices NewHost()
    {
        var host = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(host);
        host.Logger.Returns(NullLogger.Instance);
        host.AuditSink.Returns(Substitute.For<IPluginAuditSink>());
        return host;
    }

    private static ESPHomePlugin NewPlugin(IPluginHostServices host) =>
        new(Guid.NewGuid(), new Dictionary<string, string> { { "MdnsEnabled", "false" } }, host);

    [Fact]
    public void Views_ExposesObservedAndBindkeyViews()
    {
        var plugin = NewPlugin(NewHost());

        plugin.Views.Select(v => v.ViewId).Should().BeEquivalentTo(new[] { "observed", "bindkeys", "api-keys" });
    }

    [Fact]
    public async Task BuildView_UnknownId_ReturnsNull()
    {
        var plugin = NewPlugin(NewHost());

        (await plugin.BuildViewAsync("does-not-exist", default)).Should().BeNull();
    }

    [Fact]
    public async Task BuildView_Bindkeys_EmptyThenListsProvisionedMacAfterSet()
    {
        var host = NewHost();
        var plugin = NewPlugin(host);

        var empty = await plugin.BuildViewAsync("bindkeys", default);
        empty!.ComponentKind.Should().Be("Markdown");
        empty.Payload.Should().Contain("No bindkeys provisioned");

        var setFlow = plugin.InstanceActionFlows.Single(f => f.ActionId == "set-bindkey");
        var ctx = new InstanceActionContext
        {
            FlowId = "flow-1",
            UserId = Guid.NewGuid(),
            PluginInstanceId = Guid.NewGuid(),
            ActionId = "set-bindkey",
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = host,
        };
        await setFlow.SubmitAsync(
            ESPHomeSetBindkeyActionFlow.StepForm,
            new Dictionary<string, object?>
            {
                [ESPHomeSetBindkeyActionFlow.FieldMac] = "A4:C1:38:00:00:01",
                [ESPHomeSetBindkeyActionFlow.FieldBindkey] = "00112233445566778899aabbccddeeff",
            },
            ctx,
            default);

        var after = await plugin.BuildViewAsync("bindkeys", default);
        after!.Payload.Should().NotContain("No bindkeys provisioned");
        after.Payload.Should().Contain("A4_C1_38_00_00_01");
    }

    [Fact]
    public async Task BuildView_Observed_ListsEntities_AndMarksUnknownAsNotImported()
    {
        await using var server = new MockESPHomeServer(includeUnknownEntity: true);
        server.Start();
        var host = NewHost();
        var plugin = NewPlugin(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("node1", "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        var view = await plugin.BuildViewAsync("observed", default);
        view!.ComponentKind.Should().Be("Markdown");
        var md = view.Payload;

        md.Split('\n').Single(line => line.Contains("node1/#switches")).TrimEnd().Should().EndWith("| Yes |");
        md.Should().Contain("node1/reset_button");
        md.Should().Contain("No — unmapped/unknown type");

        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task BuildView_Observed_ListsEncryptedMiBeacon_AwaitingBindkey()
    {
        await using var server = new MockESPHomeServer(bluetoothProxy: true);
        server.Start();
        var host = NewHost();
        var plugin = NewPlugin(host);

        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync("proxy1", "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        var encryptedFrame = new byte[] { 0x48, 0x20, 0x5B, 0x05, 0x01, 0x04, 0x10, 0x02, 0xFA, 0x00 };
        await server.PushBleAdvertisementAsync(new BluetoothLEAdvertisementResponse
        {
            Address = 0xA4C138000001,
            Rssi = -55,
            ServiceData = { new BluetoothServiceData { Uuid = "fe95", Data = ByteString.CopyFrom(encryptedFrame) } },
        });

        await TestWaits.WaitUntilAsync(
            async () => (await plugin.BuildViewAsync("observed", default))!.Payload.Contains("awaiting a bindkey"),
            "the keyless encrypted beacon to be listed as a bindkey candidate");

        var view = await plugin.BuildViewAsync("observed", default);
        var md = view!.Payload;
        md.Should().Contain("awaiting a bindkey");
        md.Should().Contain("A4:C1:38:00:00:01");

        await plugin.StopAsync(default);
    }
}
