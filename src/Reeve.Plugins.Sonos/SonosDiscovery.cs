using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.Sonos;

internal sealed partial class SonosDiscovery(
    SonosSoapClient soap, ILogger logger, Func<CancellationToken, Task<IReadOnlyList<Uri>>> searchLocations)
{
    internal const int DefaultPort = 1400;
    internal const int MaxLocationsPerScan = 64;
    internal const int MaxSpeakersPerHousehold = 64;

    public static async Task<IReadOnlyList<Uri>> SearchLanAsync(CancellationToken ct)
    {
        var answers = await LanDiscoveryHelper.SearchSsdpAsync(
            SonosSpeakerDescription.ZonePlayerDeviceType, TimeSpan.FromSeconds(3), ct);
        return SelectLocations(answers.Select(a => (a.Location, (string?)a.Address)));
    }

    internal static IReadOnlyList<Uri> SelectLocations(IEnumerable<(string? Location, string? Responder)> answers) =>
        answers
            .Select(a => LocationFromResponder(a.Location, a.Responder))
            .OfType<Uri>()
            .Distinct()
            .Take(MaxLocationsPerScan)
            .ToList();

    internal static Uri? LocationFromResponder(string? location, string? responder)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp) return null;
        if (uri.AbsolutePath != SonosSpeakerDescription.DescriptionPath) return null;
        if (!System.Net.IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var host)
            || !System.Net.IPAddress.TryParse(responder, out var from))
            return null;
        return Normalize(host).Equals(Normalize(from)) ? uri : null;

        static System.Net.IPAddress Normalize(System.Net.IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
    }

    internal static Uri? StaticLocation(string entry)
    {
        if (!entry.All(char.IsAscii) || entry.EndsWith(':')) return null;
        if (!Uri.TryCreate($"http://{entry}", UriKind.Absolute, out var uri) || uri.Port == 0) return null;
        if (uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0) return null;

        var typedHost = entry.StartsWith('[') ? entry[..(entry.IndexOf(']') + 1)] : entry.Split(':')[0];
        if (!string.Equals(uri.Host, typedHost, StringComparison.OrdinalIgnoreCase)) return null;
        if (uri.HostNameType == UriHostNameType.Basic) return null;
        if (uri.HostNameType == UriHostNameType.Dns && EndsLikeAnIPv4Address(typedHost)) return null;

        var port = entry.Length > typedHost.Length ? uri.Port : DefaultPort;
        return new UriBuilder(Uri.UriSchemeHttp, uri.Host, port, SonosSpeakerDescription.DescriptionPath).Uri;
    }

    private static bool EndsLikeAnIPv4Address(string host)
    {
        var lastLabel = host.TrimEnd('.').Split('.')[^1];
        return lastLabel.All(char.IsAsciiDigit) || lastLabel.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<SonosSpeakerDescription>> DiscoverAsync(CancellationToken ct)
    {
        var found = new Dictionary<string, SonosSpeakerDescription>(StringComparer.Ordinal);
        foreach (var location in await SearchAsync(ct))
            await ResolveHouseholdAsync(location, found, ct);
        return found.Values.ToList();
    }

    private async Task<IReadOnlyList<Uri>> SearchAsync(CancellationToken ct)
    {
        try
        {
            return await searchLocations(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[sonos] the SSDP search failed; only the static speakers are looked up this time.");
            return [];
        }
    }

    public async Task ResolveHouseholdAsync(Uri location, Dictionary<string, SonosSpeakerDescription> found, CancellationToken ct)
    {
        var baseUrl = new Uri(location.GetLeftPart(UriPartial.Authority));
        if (found.Values.Any(d => d.BaseUrl == baseUrl)) return;

        try
        {
            if (await DescribeAsync(location, ct) is not { } entry)
            {
                LogNotASpeaker(logger, location);
                return;
            }

            var reply = await soap.InvokeAsync(entry.BaseUrl, SonosService.ZoneGroupTopology, "GetZoneGroupState", ct);
            var topology = SonosTopology.TryParse(reply.Value("ZoneGroupState"));
            if (topology is null)
            {
                LogNoTopology(logger, location);
                return;
            }

            foreach (var member in topology.VisibleMembers.Take(MaxSpeakersPerHousehold))
                await AddMemberAsync(member, entry, found, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[sonos] failed to read the household behind {Location}", location);
        }
    }

    private async Task AddMemberAsync(
        SonosZoneMember member, SonosSpeakerDescription entry, Dictionary<string, SonosSpeakerDescription> found, CancellationToken ct)
    {
        if (found.ContainsKey(member.Uid)) return;
        if (member.Uid == entry.Uid)
        {
            found[member.Uid] = entry;
            return;
        }
        if (member.DescriptionUrl is not { } url) return;

        try
        {
            var described = await DescribeAsync(url, ct);
            if (described?.Uid == member.Uid) found[member.Uid] = described;
            else LogMemberMismatch(logger, member.Uid, url);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[sonos] failed to read the description of {Uid} at {Url}", member.Uid, url);
        }
    }

    private async Task<SonosSpeakerDescription?> DescribeAsync(Uri location, CancellationToken ct) =>
        SonosSpeakerDescription.TryParse(await soap.GetStringAsync(location, ct), location);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[sonos] {Location} does not describe a Sonos speaker; ignored.")]
    private static partial void LogNotASpeaker(ILogger logger, Uri location);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[sonos] the speaker at {Location} returned no zone group state; its household was not read.")]
    private static partial void LogNoTopology(ILogger logger, Uri location);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[sonos] {Url} does not describe speaker {Uid}, which the zone group state places there; ignored.")]
    private static partial void LogMemberMismatch(ILogger logger, string uid, Uri url);
}
