using System.Globalization;
using System.Net;
using Reeve.Plugins.HomeKitController.Protocol;
using Zeroconf;

namespace Reeve.Plugins.HomeKitController;

internal interface IHapEndpointResolver
{
    Task<HapEndpoint> ResolveAsync(HomeKitConfig config, string? accessoryPairingId, CancellationToken cancellationToken);
}

internal interface IHapBrowser
{
    Task<IReadOnlyList<HapAdvertisement>> BrowseAsync(CancellationToken cancellationToken);
}

internal sealed record HapAdvertisement(IReadOnlyList<string> Addresses, int Port, string? Id, bool HasAuthenticationCoprocessor = false)
{
    public bool IsAt(IReadOnlyCollection<IPAddress> hostAddresses) =>
        Addresses.Any(address => IPAddress.TryParse(address, out var parsed) && hostAddresses.Contains(parsed));
}

internal sealed class MdnsHapEndpointResolver(IHapBrowser browser) : IHapEndpointResolver
{
    public async Task<HapEndpoint> ResolveAsync(HomeKitConfig config, string? accessoryPairingId, CancellationToken cancellationToken)
    {
        if (config.Port is { } port)
        {
            return new HapEndpoint(config.Host, port);
        }

        var hostAddresses = IPAddress.TryParse(config.Host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(config.Host, cancellationToken).ConfigureAwait(false);
        var advertisements = await browser.BrowseAsync(cancellationToken).ConfigureAwait(false);
        var selected = Select(config.Host, hostAddresses, accessoryPairingId, advertisements);
        return new HapEndpoint(config.Host, selected.Port, selected.HasAuthenticationCoprocessor, selected.Id);
    }

    private static HapAdvertisement Select(
        string host, IPAddress[] hostAddresses, string? accessoryPairingId, IReadOnlyList<HapAdvertisement> advertisements)
    {
        var candidates = accessoryPairingId is null
            ? advertisements
            : advertisements.Where(candidate => string.Equals(candidate.Id, accessoryPairingId, StringComparison.OrdinalIgnoreCase)).ToList();
        var here = candidates.Where(candidate => candidate.IsAt(hostAddresses)).DistinctBy(candidate => candidate.Port).ToList();
        if (here.Count == 1)
        {
            return here[0];
        }

        if (here.Count > 1)
        {
            var ports = string.Join(", ", here.Select(candidate => candidate.Port.ToString(CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal));
            throw new InvalidOperationException(
                $"Several HomeKit accessories answer at {host}, on ports {ports}. Set the Port field to the one this instance is for.");
        }

        if (accessoryPairingId is not null && candidates.Count > 0)
        {
            throw new InvalidOperationException(
                $"The paired accessory is no longer at {host}; it announces itself at {string.Join(", ", candidates.SelectMany(candidate => candidate.Addresses).Distinct())}. " +
                "Change the accessory address.");
        }

        if (accessoryPairingId is not null)
        {
            throw new InvalidOperationException(
                $"The accessory {accessoryPairingId} was not found at {host} over mDNS. Another device may have this address: check it, and " +
                "correct the accessory address if it is wrong. If multicast does not reach this backend, set the Port field.");
        }

        throw new InvalidOperationException(
            $"No HomeKit accessory at {host} answered the mDNS query. If multicast does not reach this backend, set the Port field.");
    }
}

internal sealed class ZeroconfHapBrowser : IHapBrowser
{
    private const string ServiceType = "_hap._tcp.local.";
    private const string IdProperty = "id";
    private const string FeatureFlagsProperty = "ff";
    private const int AuthenticationCoprocessorFlag = 1;
    private static readonly TimeSpan ScanTime = TimeSpan.FromSeconds(3);

    public async Task<IReadOnlyList<HapAdvertisement>> BrowseAsync(CancellationToken cancellationToken)
    {
        var hosts = await ZeroconfResolver.ResolveAsync(ServiceType, ScanTime, cancellationToken: cancellationToken).ConfigureAwait(false);
        return hosts.SelectMany(host => host.Services.Values
            .Where(service => service.Name == ServiceType)
            .Select(service => Read(host.IPAddresses, service))).ToList();
    }

    internal static HapAdvertisement Read(IReadOnlyList<string> addresses, IService service) =>
        new(addresses, service.Port, Property(service, IdProperty),
            int.TryParse(Property(service, FeatureFlagsProperty), NumberStyles.None, CultureInfo.InvariantCulture, out var flags)
            && (flags & AuthenticationCoprocessorFlag) != 0);

    private static string? Property(IService service, string name)
    {
        foreach (var record in service.Properties)
        {
            if (record.TryGetValue(name, out var value))
            {
                return value;
            }
        }

        return null;
    }
}
