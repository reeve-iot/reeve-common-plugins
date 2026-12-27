using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.Sonos;

internal sealed partial class SonosDiscovery(
    SonosSoapClient soap, ILogger logger, Func<CancellationToken, Task<IReadOnlyList<Uri>>> searchLocations,
    Func<SonosSpeakerDescription, bool> admit, Func<SonosSpeakerDescription, Task> connect)
{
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
        if (SonosAddress.FromDevice(location).BaseUrl is not { } baseUrl) return null;
        if (!IPAddress.TryParse(responder, out var from)) return null;
        var sender = from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from;
        return IPAddress.Parse(baseUrl.Host).Equals(sender) ? DescriptionOf(baseUrl) : null;
    }

    internal static (Uri? Location, string? Problem) StaticLocation(string entry)
    {
        const string notPlain = "not a plain host name or IP address";
        if (!entry.All(char.IsAscii) || entry.EndsWith(':')) return (null, notPlain);
        if (!Uri.TryCreate($"http://{entry}", UriKind.Absolute, out var uri)) return (null, notPlain);
        if (uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
            return (null, notPlain);

        var typedHost = entry.StartsWith('[') ? entry[..(entry.IndexOf(']') + 1)] : entry.Split(':')[0];
        if (!string.Equals(uri.Host, typedHost, StringComparison.OrdinalIgnoreCase)) return (null, notPlain);
        if (uri.HostNameType == UriHostNameType.Basic) return (null, notPlain);
        if (IsLocalhost(typedHost)) return (null, "a loopback address");
        if (uri.HostNameType == UriHostNameType.Dns && EndsLikeAnIPv4Address(typedHost)) return (null, notPlain);

        if (entry.Length > typedHost.Length && uri.Port != SonosAddress.Port)
            return (null, $"on a port other than {SonosAddress.Port}, the only one speakers use");
        if (IPAddress.TryParse(uri.IdnHost, out var ip) && SonosAddress.KindNoSpeakerHas(ip) is { } kind) return (null, kind);
        return (DescriptionOf(new UriBuilder(Uri.UriSchemeHttp, uri.Host, SonosAddress.Port).Uri), null);
    }

    private static bool IsLocalhost(string host) =>
        string.Equals(host.TrimEnd('.').Split('.')[^1], "localhost", StringComparison.OrdinalIgnoreCase);

    private static bool EndsLikeAnIPv4Address(string host)
    {
        var lastLabel = host.TrimEnd('.').Split('.')[^1];
        return lastLabel.All(char.IsAsciiDigit) || lastLabel.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
    }

    internal static Uri DescriptionOf(Uri baseUrl) => new(baseUrl, SonosSpeakerDescription.DescriptionPath);

    public async Task<IReadOnlyList<string>> RunAsync(
        IReadOnlyList<Uri> staticLocations, IReadOnlyList<Uri> movedTo, CancellationToken ct)
    {
        var scan = new Scan();
        var moved = Task.WhenAll(movedTo.Select(location => ReadHouseholdAsync(location, scan, ct)));
        var searched = SearchAsync(scan, ct);
        var problems = await Task.WhenAll(staticLocations.Select(async location =>
            await ReadHouseholdAsync(location, scan, ct) is { } problem ? $"static speaker {location.Host}: {problem}" : null));
        await Task.WhenAll(moved, searched);
        return problems.OfType<string>().ToList();
    }

    private async Task SearchAsync(Scan scan, CancellationToken ct)
    {
        IReadOnlyList<Uri> locations;
        try
        {
            locations = await searchLocations(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[sonos] the SSDP search failed; only the static speakers are looked up this time.");
            return;
        }
        await Task.WhenAll(locations.Select(location => ReadHouseholdAsync(location, scan, ct)));
    }

    private async Task<string?> ReadHouseholdAsync(Uri location, Scan scan, CancellationToken ct)
    {
        try
        {
            if (await DescribeAsync(location, ct) is not { } entry)
            {
                LogNotASpeaker(logger, location);
                return "it is not a Sonos speaker";
            }

            var reply = await soap.InvokeAsync(entry.BaseUrl, SonosService.ZoneGroupTopology, "GetZoneGroupState", ct);
            if (SonosTopology.TryParse(reply.Value("ZoneGroupState")) is not { } topology)
            {
                LogNoTopology(logger, location);
                return "it returned no zone group state";
            }

            scan.Described.TryAdd((entry.Uid, entry.BaseUrl), new(() => Task.FromResult(admit(entry) ? entry : null)));
            await Task.WhenAll(topology.Groups
                .SelectMany(group => group.Members.Where(m => !m.Invisible).Select(member => (group.Coordinator, Member: member)))
                .Take(MaxSpeakersPerHousehold)
                .Select(m => ConnectMemberAsync(m.Member, m.Coordinator, scan, ct)));

            var self = topology.GroupOf(entry.Uid)?.Members.First(m => m.Uid == entry.Uid);
            return self?.Address.Problem is { } problem ? $"it reports itself at {problem}" : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[sonos] failed to read the household behind {Location}", location);
            return SonosFailure.Describe(ex);
        }
    }

    private async Task ConnectMemberAsync(SonosZoneMember member, SonosZoneMember? coordinator, Scan scan, CancellationToken ct)
    {
        if (await DescribeMemberAsync(member, scan, ct) is not { } description) return;
        if (coordinator is not null && coordinator.Uid != member.Uid) await DescribeMemberAsync(coordinator, scan, ct);
        if (scan.Connected.TryAdd(member.Uid, 0)) await connect(description);
    }

    private Task<SonosSpeakerDescription?> DescribeMemberAsync(SonosZoneMember member, Scan scan, CancellationToken ct)
    {
        if (member.Address.BaseUrl is { } baseUrl)
            return scan.Described.GetOrAdd((member.Uid, baseUrl), key => new(() => ReadMemberAsync(key.Uid, key.BaseUrl, ct))).Value;

        if (scan.Refused.TryAdd(member.Uid, 0)) LogMemberRefused(logger, member.Uid, member.Address.Problem);
        return Task.FromResult<SonosSpeakerDescription?>(null);
    }

    private async Task<SonosSpeakerDescription?> ReadMemberAsync(string uid, Uri baseUrl, CancellationToken ct)
    {
        try
        {
            var described = await DescribeAsync(DescriptionOf(baseUrl), ct);
            if (described?.Uid == uid) return admit(described) ? described : null;
            LogMemberMismatch(logger, uid, baseUrl);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[sonos] failed to read the description of {Uid} at {Url}", uid, baseUrl);
        }
        return null;
    }

    private async Task<SonosSpeakerDescription?> DescribeAsync(Uri location, CancellationToken ct) =>
        SonosSpeakerDescription.TryParse(await soap.GetStringAsync(location, ct), location);

    private sealed class Scan
    {
        public ConcurrentDictionary<(string Uid, Uri BaseUrl), Lazy<Task<SonosSpeakerDescription?>>> Described { get; } = new();
        public ConcurrentDictionary<string, byte> Connected { get; } = new();
        public ConcurrentDictionary<string, byte> Refused { get; } = new();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[sonos] {Location} does not describe a Sonos speaker; ignored.")]
    private static partial void LogNotASpeaker(ILogger logger, Uri location);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[sonos] the speaker at {Location} returned no zone group state; its household was not read.")]
    private static partial void LogNoTopology(ILogger logger, Uri location);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[sonos] {Url} does not describe speaker {Uid}, which the zone group state places there; ignored.")]
    private static partial void LogMemberMismatch(ILogger logger, string uid, Uri url);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[sonos] the zone group state gives speaker {Uid} an address the plugin does not use: {Problem}; ignored.")]
    private static partial void LogMemberRefused(ILogger logger, string uid, string? problem);
}
