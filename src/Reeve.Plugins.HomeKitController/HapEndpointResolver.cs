using System.Net;
using Reeve.Plugins.HomeKitController.Protocol;
using Zeroconf;

namespace Reeve.Plugins.HomeKitController;

internal interface IHapEndpointResolver
{
    Task<HapEndpoint> ResolveAsync(HomeKitConfig config, string? accessoryPairingId, CancellationToken cancellationToken);
}

internal sealed record HapAdvertisement(IReadOnlyList<string> Addresses, int Port, string? Id);

internal static class HapAdvertisementSelector
{
    public static HapAdvertisement? Select(
        IEnumerable<HapAdvertisement> advertisements, IReadOnlyCollection<IPAddress> hostAddresses, string? accessoryPairingId)
    {
        var candidates = advertisements.ToList();
        if (accessoryPairingId is not null)
        {
            return candidates.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, accessoryPairingId, StringComparison.OrdinalIgnoreCase));
        }

        var matches = candidates
            .Where(candidate => candidate.Addresses.Any(address =>
                IPAddress.TryParse(address, out var parsed) && hostAddresses.Contains(parsed)))
            .DistinctBy(candidate => (candidate.Id?.ToUpperInvariant(), candidate.Port))
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }
}

internal sealed class MdnsHapEndpointResolver : IHapEndpointResolver
{
    private const string ServiceType = "_hap._tcp.local.";
    private static readonly TimeSpan ScanTime = TimeSpan.FromSeconds(3);

    public async Task<HapEndpoint> ResolveAsync(HomeKitConfig config, string? accessoryPairingId, CancellationToken cancellationToken)
    {
        if (config.Port is { } port)
        {
            return new HapEndpoint(config.Host, port);
        }

        var hostAddresses = IPAddress.TryParse(config.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(config.Host, cancellationToken).ConfigureAwait(false);

        var hosts = await ZeroconfResolver.ResolveAsync(ServiceType, ScanTime, cancellationToken: cancellationToken).ConfigureAwait(false);
        var advertisements = new List<HapAdvertisement>();
        foreach (var host in hosts)
        {
            foreach (var service in host.Services.Values)
            {
                string? id = null;
                foreach (var record in service.Properties)
                {
                    if (record.TryGetValue("id", out var value))
                    {
                        id = value;
                    }
                }

                advertisements.Add(new HapAdvertisement(host.IPAddresses, service.Port, id));
            }
        }

        var selected = HapAdvertisementSelector.Select(advertisements, hostAddresses, accessoryPairingId)
            ?? throw new InvalidOperationException(
                $"No HomeKit accessory for {config.Host} answered an mDNS query for {ServiceType} " +
                "Multicast may not reach this backend, or several accessories share the address: set the Port field.");
        return new HapEndpoint(config.Host, selected.Port);
    }
}
