using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.MideaAc.Discovery;

internal sealed class MideaDiscoveryClient(
    Func<IMideaDatagramTransport> transportFactory,
    ILogger logger)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private const int MaxUnrelatedRepliesTolerated = 4;

    public async Task<MideaDiscoveredDevice> DiscoverAsync(
        IPAddress address,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);

        await using var transport = transportFactory();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await transport.SendAsync(MideaDiscoveryProtocol.Probe.ToArray(), timeoutCts.Token).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            throw new MideaDiscoveryException(
                $"Could not send the discovery probe to {address} (UDP {MideaDiscoveryProtocol.DiscoveryPort}): {ex.Message}",
                ex);
        }

        var rejected = new List<string>();

        for (var seen = 0; seen <= MaxUnrelatedRepliesTolerated; seen++)
        {
            byte[] reply;
            try
            {
                reply = await transport.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (SocketException ex)
            {
                throw new MideaDiscoveryException(
                    $"The socket failed while waiting for {address} to answer discovery " +
                    $"(UDP {MideaDiscoveryProtocol.DiscoveryPort}): {ex.Message}",
                    ex);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new MideaDiscoveryException(
                    $"Device {address} did not answer discovery (UDP {MideaDiscoveryProtocol.DiscoveryPort}) " +
                    $"within {timeout.TotalSeconds:0.#} s. " +
                    "Check whether UDP 6445 is filtered on the way to the device, and whether that address " +
                    "really hosts a Midea air conditioner." +
                    (rejected.Count > 0 ? $" Rejected replies: {string.Join("; ", rejected)}." : string.Empty));
            }

            if (MideaDiscoveryProtocol.TryParseReply(reply, out var device, out var error))
            {
                logger.LogInformation(
                    "Discovery: device {DeviceId}, appliance type 0x{DeviceType:X2}, protocol V{Version}, at {Address}:{Port}, SSID {Ssid}.",
                    device!.DeviceId, device.DeviceType, device.ProtocolVersion, device.ReportedAddress, device.Port, device.Ssid);

                return device;
            }

            rejected.Add(error!);
            logger.LogDebug("Discovery: skipped a {Length}-byte reply — {Error}", reply.Length, error);
        }

        throw new MideaDiscoveryException(
            $"Device {address} answered, but no reply could be parsed as Midea discovery. " +
            $"Reasons: {string.Join("; ", rejected)}.");
    }
}
