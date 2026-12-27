using System.Net;
using System.Net.Sockets;
using AppleTvControlLibrary.Discovery.Companion;

namespace Reeve.Plugins.AppleTv.Links;

internal sealed class AppleTvConnector : IAppleTvConnector
{
    private static readonly TimeSpan LookupTime = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AirPlayTimeout = TimeSpan.FromSeconds(20);

    public async Task<AppleTvSession> ConnectAsync(AppleTvSettings settings, CancellationToken cancellationToken)
    {
        var port = settings.CompanionPort
                   ?? (await FindAsync(settings.Host, cancellationToken).ConfigureAwait(false)).Port;
        var companion = await CompanionLink.OpenAsync(
            settings.Host, port, settings.CompanionCredentials, ConnectTimeout, cancellationToken).ConfigureAwait(false);
        if (settings.AirPlayCredentials is null) return new AppleTvSession(companion, null);
        try
        {
            var nowPlaying = await NowPlayingLink.OpenAsync(
                settings.Host, settings.AirPlayPort, settings.AirPlayCredentials, AirPlayTimeout, cancellationToken).ConfigureAwait(false);
            return new AppleTvSession(companion, nowPlaying);
        }
        catch
        {
            await companion.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task<(int Port, string Name)> FindAsync(string host, CancellationToken cancellationToken)
    {
        IPAddress address;
        try
        {
            address = (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, cancellationToken).ConfigureAwait(false))[0];
        }
        catch (Exception ex) when (ex is SocketException or IndexOutOfRangeException)
        {
            throw new AppleTvUnreachableException($"The name {host} has no IPv4 address.", ex);
        }

        var found = await new UnicastCompanionDiscovery(address).ScanAsync(LookupTime, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return found.FirstOrDefault(service => service.Port > 0) is { } service
            ? (service.Port, service.Name)
            : throw new AppleTvUnreachableException(
                $"No Apple TV at {host} answers mDNS queries on UDP port 5353. Check the address, wake the Apple TV, or set its Companion port.");
    }
}
