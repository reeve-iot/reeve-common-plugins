using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Plugins.MideaAc;
using Reeve.Plugins.MideaAc.Cloud;
using Reeve.Plugins.MideaAc.Credentials;
using Reeve.Plugins.MideaAc.Discovery;
using Reeve.Plugins.MideaAc.Protocol;

namespace Reeve.Plugins.MideaAc.Tests;

[Collection("real-device")]
public class RealDeviceCloudE2ETests
{
    private static string? Host => Environment.GetEnvironmentVariable("MIDEA_E2E_HOST");

    private static string? ExpectedDeviceId => Environment.GetEnvironmentVariable("MIDEA_E2E_DEVICE_ID");

    private static bool CloudAllowed =>
        Environment.GetEnvironmentVariable("MIDEA_E2E_ALLOW_CLOUD") is "1" or "true";

    [Fact]
    public async Task Discovers_the_device_id_from_nothing_but_the_address()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(Host), "MIDEA_E2E_HOST not set — the device is not available.");

        var client = new MideaDiscoveryClient(
            () => new MideaUdpDatagramTransport(
                System.Net.IPAddress.Parse(Host!), MideaDiscoveryProtocol.DiscoveryPort),
            NullLogger.Instance);

        var device = await client.DiscoverAsync(
            System.Net.IPAddress.Parse(Host!), MideaDiscoveryClient.DefaultTimeout, CancellationToken.None);

        device.DeviceId.Should().NotBe(0UL);
        device.IsAirConditioner.Should().BeTrue("this driver only speaks 0xAC");
        device.IsSupportedProtocolVersion.Should().BeTrue("V3 is the only version implemented");
        device.Port.Should().Be(6444);
        device.SerialNumber.Should().NotBeNullOrWhiteSpace();

        if (ulong.TryParse(ExpectedDeviceId, out var expected))
        {
            device.DeviceId.Should().Be(expected,
                "discovery must agree with the id the operator already knows — otherwise it found something else");
        }
    }

    [Fact]
    public async Task Fetches_credentials_from_the_cloud_and_the_device_accepts_them()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(Host), "MIDEA_E2E_HOST not set — the device is not available.");
        Assert.SkipUnless(CloudAllowed,
            "MIDEA_E2E_ALLOW_CLOUD is not set. This test performs a REAL Midea cloud fetch, whose result " +
            "is another credential pair for the device that cannot be revoked. It requires explicit consent.");

        var config = MideaAcConfig.Parse(new Dictionary<string, string> { ["DeviceIp"] = Host! });

        var discovery = new MideaDiscoveryClient(
            () => new MideaUdpDatagramTransport(config.DeviceIp, MideaDiscoveryProtocol.DiscoveryPort),
            NullLogger.Instance);

        var source = new MideaCredentialSource(
            config,
            new MideaCredentialStore(null, NullLogger.Instance),
            () => new MideaNetHomePlusCloud(
                new HttpClient { Timeout = TimeSpan.FromSeconds(30) },
                config.MideaRegion, config.MideaAccount, config.MideaPassword, NullLogger.Instance),
            discovery,
            ownership: null,
            NullLogger.Instance)
        {
            DeviceValidator = async (candidate, ct) =>
            {
                await using var transport = new MideaTcpTransport(config.DeviceIp, config.Port, TimeSpan.FromSeconds(10));
                await using var probe = new MideaConnection(
                    transport,
                    new MideaConnectionOptions
                    {
                        DeviceId = candidate.DeviceId,
                        Token = Convert.FromHexString(candidate.Token),
                        Key = Convert.FromHexString(candidate.Key),
                        HandshakeSettleDelay = TimeSpan.FromSeconds(1),
                    },
                    NullLogger.Instance);

                await probe.OpenAsync(ct);
                return true;
            },
        };

        MideaCredentials credentials;
        try
        {
            credentials = await source.GetAsync(CancellationToken.None);
        }
        catch (MideaCredentialException ex) when (ex.InnerException is MideaCloudApiException { EndpointRetired: true })
        {
            Assert.Skip(
                "The Midea cloud returned errorCode 3004 — the endpoint has been retired. " +
                "Automatic acquisition is no longer possible; the manual token/key path is the answer. " +
                $"({ex.Message})");
            return;
        }

        credentials.Token.Should().HaveLength(MideaAcConfig.TokenHexLength);
        credentials.Key.Should().HaveLength(MideaAcConfig.KeyHexLength);
        credentials.Origin.Should().Be(MideaCredentialOrigin.Cloud);
        credentials.DeviceId.Should().NotBe(0UL);

        await using var transport = new MideaTcpTransport(config.DeviceIp, config.Port, TimeSpan.FromSeconds(10));
        await using var connection = new MideaConnection(
            transport,
            new MideaConnectionOptions
            {
                DeviceId = credentials.DeviceId,
                Token = Convert.FromHexString(credentials.Token),
                Key = Convert.FromHexString(credentials.Key),
                HandshakeSettleDelay = TimeSpan.FromSeconds(1),
            },
            NullLogger.Instance);

        await connection.OpenAsync(CancellationToken.None);

        var state = await new Reeve.Plugins.MideaAc.Device.MideaAcDevice(connection, NullLogger.Instance)
            .QueryStateAsync(CancellationToken.None);

        state.Should().NotBeNull("a state read over a cloud-fetched credential proves the credential works");
    }

    [Fact]
    public async Task A_second_acquisition_within_the_hour_is_refused_without_calling_the_cloud()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(Host), "MIDEA_E2E_HOST not set — the device is not available.");
        Assert.SkipUnless(CloudAllowed, "MIDEA_E2E_ALLOW_CLOUD is not set.");

        var config = MideaAcConfig.Parse(new Dictionary<string, string> { ["DeviceIp"] = Host! });
        var calls = 0;

        var source = new MideaCredentialSource(
            config,
            new MideaCredentialStore(null, NullLogger.Instance),
            () =>
            {
                calls++;
                return new MideaNetHomePlusCloud(
                    new HttpClient { Timeout = TimeSpan.FromSeconds(30) },
                    config.MideaRegion, config.MideaAccount, config.MideaPassword, NullLogger.Instance);
            },
            new MideaDiscoveryClient(
                () => new MideaUdpDatagramTransport(config.DeviceIp, MideaDiscoveryProtocol.DiscoveryPort),
                NullLogger.Instance),
            ownership: null,
            NullLogger.Instance);

        try
        {
            await source.GetAsync(CancellationToken.None);
        }
        catch (MideaCredentialException)
        {
        }

        var callsAfterFirst = calls;

        var act = async () => await source.RenewAfterDeviceRejectionAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<MideaCredentialException>())
            .Which.Message.Should().Contain("one attempt per hour");

        calls.Should().Be(callsAfterFirst, "the fuse must block before a client is even constructed");
    }
}
