using System.Globalization;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Plugins.MideaAc.Canonical;
using Reeve.Plugins.MideaAc.Device;
using Reeve.Plugins.MideaAc.Protocol;

namespace Reeve.Plugins.MideaAc.Tests;

[Collection("real-device")]
public class RealDeviceE2ETests
{
    private static string? Host => Environment.GetEnvironmentVariable("MIDEA_E2E_HOST");

    private static string? DeviceId => Environment.GetEnvironmentVariable("MIDEA_E2E_DEVICE_ID");

    private static string? Token => Environment.GetEnvironmentVariable("MIDEA_E2E_TOKEN");

    private static string? Key => Environment.GetEnvironmentVariable("MIDEA_E2E_KEY");

    private static bool WritesAllowed =>
        Environment.GetEnvironmentVariable("MIDEA_E2E_ALLOW_WRITE") is "1" or "true";

    [SkippableFact]
    public async Task Reads_state_and_capabilities_from_the_real_air_conditioner()
    {
        SkipUnlessConfigured();

        await using var connection = await OpenAsync();
        var device = new MideaAcDevice(connection, NullLogger.Instance);

        var capabilities = await device.QueryCapabilitiesAsync(CancellationToken.None);
        var state = await device.QueryStateAsync(CancellationToken.None);

        capabilities.SupportedModes.Should().NotBeEmpty();
        capabilities.MinTargetTemperature.Should().BeLessThan(capabilities.MaxTargetTemperature);

        state.TargetTemperature.Should().BeInRange(capabilities.MinTargetTemperature, capabilities.MaxTargetTemperature);
        state.IndoorTemperature.Should().NotBeNull("the indoor sensor is the one reading the plugin publishes");
        state.IndoorTemperature.Should().BeInRange(-20, 60, "a plausible indoor reading, not a decoding artefact");
        state.ErrorCode.Should().Be(0, "the unit should not be reporting a fault");

        var canonical = MideaCanonicalMapper.BuildState(
            Guid.NewGuid(), "e2e", "Klimatyzacja", state, capabilities, online: true, DateTimeOffset.UtcNow);
        canonical.Should().NotBeNull();

        var descriptor = MideaCanonicalMapper.BuildDescriptor("e2e", "Klimatyzacja", capabilities, state);
        descriptor.TargetTemperature!.MinValue.Should().Be(capabilities.MinTargetTemperature);
        descriptor.CurrentHumidity.Should().BeNull("the unit reports no humidity capability");
    }

    [SkippableFact]
    public async Task Writes_a_setpoint_verifies_it_and_restores_the_original()
    {
        SkipUnlessConfigured();
        Skip.IfNot(WritesAllowed, "Set MIDEA_E2E_ALLOW_WRITE=1 to let this test move a real setpoint.");

        await using var connection = await OpenAsync();
        var device = new MideaAcDevice(connection, NullLogger.Instance);

        var capabilities = await device.QueryCapabilitiesAsync(CancellationToken.None);
        var original = await device.QueryStateAsync(CancellationToken.None);

        var midpoint = (capabilities.MinTargetTemperature + capabilities.MaxTargetTemperature) / 2;
        var probe = original.TargetTemperature < midpoint
            ? original.TargetTemperature + 1
            : original.TargetTemperature - 1;

        try
        {
            var afterWrite = await device.ApplyAsync(
                MideaAcSetpoint.FromState(original) with { TargetTemperature = probe }, CancellationToken.None);

            afterWrite.TargetTemperature.Should().Be(probe, "the reply to a write carries the new state");
            afterWrite.OperationMode.Should().Be(original.OperationMode, "a write restates everything and must not disturb the mode");
            afterWrite.RawFanSpeed.Should().Be(original.RawFanSpeed, "nor the fan");
            afterWrite.PowerOn.Should().Be(original.PowerOn, "nor the power state");
        }
        finally
        {
            var restored = await device.ApplyAsync(MideaAcSetpoint.FromState(original), CancellationToken.None);
            restored.TargetTemperature.Should().Be(original.TargetTemperature, "the setpoint must be put back");
        }
    }

    [SkippableFact]
    public async Task Controls_the_device_while_the_midea_cloud_is_unreachable()
    {
        SkipUnlessConfigured();

        var cloudReachable = await IsReachableAsync("mapp.appsmb.com", 443);
        Skip.If(cloudReachable,
            "The Midea cloud is reachable from here, so this run cannot prove independence from it. " +
            "Re-run with the endpoint blocked (e.g. point its DNS at 127.0.0.1).");

        await using var connection = await OpenAsync();
        var device = new MideaAcDevice(connection, NullLogger.Instance);

        var state = await device.QueryStateAsync(CancellationToken.None);

        state.IndoorTemperature.Should().NotBeNull("the device answered with the cloud unreachable");
    }

    private static void SkipUnlessConfigured() =>
        Skip.If(
            string.IsNullOrWhiteSpace(Host) || string.IsNullOrWhiteSpace(DeviceId) ||
            string.IsNullOrWhiteSpace(Token) || string.IsNullOrWhiteSpace(Key),
            "Set MIDEA_E2E_HOST, MIDEA_E2E_DEVICE_ID, MIDEA_E2E_TOKEN and MIDEA_E2E_KEY to run against the real unit.");

    private static async Task<MideaConnection> OpenAsync()
    {
        var transport = new MideaTcpTransport(IPAddress.Parse(Host!), 6444, TimeSpan.FromSeconds(10));

        var connection = new MideaConnection(
            transport,
            new MideaConnectionOptions
            {
                DeviceId = ulong.Parse(DeviceId!, CultureInfo.InvariantCulture),
                Token = Convert.FromHexString(Token!),
                Key = Convert.FromHexString(Key!),
            },
            NullLogger.Instance);

        await connection.OpenAsync(CancellationToken.None);
        return connection;
    }

    private static async Task<bool> IsReachableAsync(string host, int port)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await client.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

[CollectionDefinition("real-device", DisableParallelization = true)]
public sealed class RealDeviceCollection;
