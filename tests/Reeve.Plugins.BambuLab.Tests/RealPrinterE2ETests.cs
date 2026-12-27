using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.BambuLab.Canonical;

namespace Reeve.Plugins.BambuLab.Tests;

[Collection("real-device")]
public sealed class RealPrinterE2ETests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(45);

    private static string? Variable(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    private static bool WritesAllowed => Variable("BAMBU_E2E_ALLOW_WRITE") is "1" or "true";

    private static Dictionary<string, string> Settings()
    {
        Assert.SkipUnless(
            Variable("BAMBU_E2E_HOST") is not null && Variable("BAMBU_E2E_SERIAL") is not null
            && Variable("BAMBU_E2E_ACCESS_CODE") is not null && Variable("BAMBU_E2E_FINGERPRINT") is not null,
            "Set BAMBU_E2E_HOST, BAMBU_E2E_SERIAL, BAMBU_E2E_ACCESS_CODE and BAMBU_E2E_FINGERPRINT to run against a printer.");

        var settings = new Dictionary<string, string>
        {
            [BambuLabConfigKeys.Host] = Variable("BAMBU_E2E_HOST")!,
            [BambuLabConfigKeys.Serial] = Variable("BAMBU_E2E_SERIAL")!,
            [BambuLabConfigKeys.AccessCode] = Variable("BAMBU_E2E_ACCESS_CODE")!,
            [BambuLabConfigKeys.CertificateSha256] = Variable("BAMBU_E2E_FINGERPRINT")!,
        };
        if (Variable("BAMBU_E2E_PORT") is { } port)
        {
            settings[BambuLabConfigKeys.Port] = port;
        }

        return settings;
    }

    [Fact]
    public async Task Reads_the_printer_and_its_temperatures()
    {
        var settings = Settings();
        using var host = new FakePluginHostServices();
        await using var plugin = new BambuLabPlugin(Guid.NewGuid(), settings, host);

        await plugin.StartAsync(CancellationToken.None);
        await Wait.Until(
            () => plugin.GetHealth().Status is PluginHealthStatus.Healthy or PluginHealthStatus.NotConfigured,
            "the printer answers", Patience);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy, plugin.GetHealth().Message);
        var printer = host.DeviceEventSink.Latest<ApplianceDevice>(BambuDevices.Printer(plugin.Config!.Serial))!;
        printer.OperationalState.Should().NotBeNull("the printer reports a print state the plugin knows");
        printer.Channels!.Select(c => c.Label).Should().Contain("Bed");
        printer.Channels!.Should().OnlyContain(c => c.CurrentTemperature >= 0 && c.CurrentTemperature <= 400);
    }

    [Fact]
    public async Task Switches_the_chamber_light_and_restores_it()
    {
        var settings = Settings();
        Assert.SkipUnless(WritesAllowed, "Set BAMBU_E2E_ALLOW_WRITE=1 to let this test switch the chamber light.");
        using var host = new FakePluginHostServices();
        await using var plugin = new BambuLabPlugin(Guid.NewGuid(), settings, host);
        await plugin.StartAsync(CancellationToken.None);
        var lightId = BambuDevices.ChamberLight(plugin.Config!.Serial);
        await Wait.Until(() => host.DeviceEventSink.Latest<LightDevice>(lightId) is not null, "the light is reported", Patience);
        var original = host.DeviceEventSink.Latest<LightDevice>(lightId)!.IsOn;

        await SwitchAsync(!original);
        await Wait.Until(() => host.DeviceEventSink.Latest<LightDevice>(lightId)!.IsOn == !original, "the light follows", Patience);
        await SwitchAsync(original);
        await Wait.Until(() => host.DeviceEventSink.Latest<LightDevice>(lightId)!.IsOn == original, "the light is restored", Patience);

        Task SwitchAsync(bool on) => plugin.SendDeviceCommandAsync(
            lightId, DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle(BambuKeys.LightIsOn, on)),
            CancellationToken.None);
    }
}
