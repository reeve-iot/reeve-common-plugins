namespace Reeve.Plugins.DenonAvr;

internal sealed record DenonAvrSource(string Name, string StatusCode, string SelectCode, bool NetworkAudio);

internal sealed record DenonAvrSourceFunction(string Function, string DefaultName);

internal sealed record DenonAvrSourceChanges(
    IReadOnlyDictionary<string, string> Renamed, IReadOnlySet<string> Deleted)
{
    public static readonly DenonAvrSourceChanges None =
        new(new Dictionary<string, string>(), new HashSet<string>());
}

internal sealed class DenonAvrSourceList
{
    private const string InternetRadio = "Internet Radio";

    private static readonly Dictionary<string, string> StatusCodeByFunction = new(StringComparer.Ordinal)
    {
        ["TV AUDIO"] = "TV",
        ["iPod/USB"] = "USB/IPOD",
        ["Bluetooth"] = "BT",
        ["Blu-ray"] = "BD",
        ["CBL/SAT"] = "SAT/CBL",
        ["NETWORK"] = "NET",
        ["Media Player"] = "MPLAY",
        ["AUX"] = "AUX1",
        ["Tuner"] = "TUNER",
        ["FM"] = "TUNER",
        ["SpotifyConnect"] = "Spotify Connect",
    };

    private static readonly Dictionary<string, string> SelectCodeByStatusCode = new(StringComparer.Ordinal)
    {
        ["Favorites"] = "FAVORITES",
        ["Flickr"] = "FLICKR",
        [InternetRadio] = "IRADIO",
        ["Media Server"] = "SERVER",
        ["Online Music"] = "NET",
        ["Spotify"] = "SPOTIFY",
    };

    private static readonly Dictionary<string, string> StatusCodeByPushedCode = new(StringComparer.Ordinal)
    {
        ["FAVORITES"] = "Favorites",
        ["FLICKR"] = "Flickr",
        ["IRADIO"] = InternetRadio,
        ["IRP"] = InternetRadio,
        ["NET"] = "Online Music",
        ["SERVER"] = "Media Server",
        ["SPOTIFY"] = "Spotify",
    };

    private static readonly HashSet<string> NetworkAudioFunctions = new(StringComparer.Ordinal)
    {
        "AirPlay", "Online Music", "Media Server", "iPod/USB", "Bluetooth", InternetRadio, "Favorites",
        "SpotifyConnect", "Flickr", "NET/USB", "Music Server", "NETWORK", "NET",
    };

    private readonly Dictionary<string, DenonAvrSource> byName;
    private readonly Dictionary<string, DenonAvrSource> byStatusCode;

    private DenonAvrSourceList(IReadOnlyList<DenonAvrSource> sources)
    {
        Sources = sources;
        byName = sources.GroupBy(s => s.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        byStatusCode = sources.GroupBy(s => s.StatusCode, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        Names = byName.Keys.ToArray();
    }

    public IReadOnlyList<DenonAvrSource> Sources { get; }

    public IReadOnlyList<string> Names { get; }

    public bool HasNetworkAudio => Sources.Any(s => s.NetworkAudio);

    public static DenonAvrSourceList Build(
        IReadOnlyList<DenonAvrSourceFunction> functions, DenonAvrSourceChanges changes, bool mapFunctionNames,
        bool showDeleted)
    {
        var shared = changes.Renamed.Values.GroupBy(name => name, StringComparer.Ordinal).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var known = functions.Select(f => f.Function).ToHashSet(StringComparer.Ordinal);
        var all = functions.Concat(changes.Renamed
            .Where(pair => !known.Contains(pair.Key))
            .Select(pair => new DenonAvrSourceFunction(pair.Key, pair.Value)));

        var sources = new List<DenonAvrSource>();
        foreach (var function in all)
        {
            if (!showDeleted && changes.Deleted.Contains(function.Function)) continue;
            var name = NameOf(function, changes, shared);
            if (name.Length == 0) continue;
            var statusCode = mapFunctionNames
                ? StatusCodeByFunction.GetValueOrDefault(function.Function, function.Function)
                : function.Function;
            var selectCode = mapFunctionNames
                ? SelectCodeByStatusCode.GetValueOrDefault(statusCode, statusCode)
                : function.Function;
            var networkAudio = NetworkAudioFunctions.Contains(function.Function)
                || NetworkAudioFunctions.Contains(function.DefaultName);
            sources.Add(new DenonAvrSource(name, statusCode, selectCode, networkAudio));
        }

        return new DenonAvrSourceList(sources);
    }

    private static string NameOf(
        DenonAvrSourceFunction function, DenonAvrSourceChanges changes, HashSet<string> shared)
    {
        if (!changes.Renamed.TryGetValue(function.Function, out var renamed) || renamed.Length == 0) return function.DefaultName;
        return shared.Contains(renamed) ? function.Function : renamed;
    }

    public DenonAvrSource? FindByName(string name) => byName.GetValueOrDefault(name);

    public DenonAvrSource? FindByStatusCode(string? statusCode)
    {
        if (statusCode is null) return null;
        if (byStatusCode.TryGetValue(statusCode, out var direct)) return direct;
        return StatusCodeByPushedCode.TryGetValue(statusCode, out var mapped)
            ? byStatusCode.GetValueOrDefault(mapped)
            : null;
    }

    public string? NameOf(string? statusCode) =>
        statusCode is null ? null : FindByStatusCode(statusCode)?.Name ?? statusCode;

    public bool IsShownAs(string name, string? statusCode) =>
        IsSelected(name, statusCode)
        || (FindByName(name) is { NetworkAudio: true }
            && (FindByStatusCode(statusCode)?.NetworkAudio ?? IsNetworkAudioReport(statusCode)));

    public bool IsSelected(string name, string? statusCode) =>
        NameOf(statusCode) == name
        || (statusCode is not null && FindByName(name)?.StatusCode == (FindByStatusCode(statusCode)?.StatusCode ?? statusCode));

    private static bool IsNetworkAudioReport(string? statusCode) =>
        IsNetworkAudioCode(statusCode)
        || (statusCode is not null
            && (statusCode == "HEOS" || StatusCodeByPushedCode.ContainsKey(statusCode) || SelectCodeByStatusCode.ContainsKey(statusCode)));

    public static bool IsNetworkAudioCode(string? statusCode) =>
        statusCode is not null && NetworkAudioFunctions.Contains(statusCode);
}
