using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Reeve.Plugins.DenonAvr;

internal sealed record DenonAvrDeviceInfo(
    string? ModelName, string? ApiVersion, string? MacAddress,
    IReadOnlyDictionary<int, IReadOnlyList<DenonAvrSourceFunction>> SourcesByZone)
{
    public bool HasCommandInterface =>
        (ApiVersion is not null && DenonAvrXml.CommandApiVersions().IsMatch(ApiVersion))
        || (ModelName is not null && DenonAvrXml.CommandInterfaceModels().IsMatch(ModelName));
}

internal sealed record DenonAvrZoneReading(bool? On, string? SourceCode, double? VolumeDecibel, bool? Muted);

internal sealed record DenonAvrNowPlaying(bool Playing, string? Title, string? Artist);

internal sealed record DenonAvrStatusDocument(
    DenonAvrZoneReading Zone, string? SoundMode, string? FriendlyName,
    IReadOnlyList<DenonAvrSourceFunction> Functions, DenonAvrSourceChanges Changes);

internal static partial class DenonAvrXml
{
    public const string PowerStatus = "GetAllZonePowerStatus";
    public const string SourceStatus = "GetAllZoneSource";
    public const string VolumeStatus = "GetAllZoneVolume";
    public const string MuteStatus = "GetAllZoneMuteStatus";
    public const string SoundModeStatus = "GetSurroundModeStatus";
    public const string RenamedSources = "GetRenameSource";
    public const string DeletedSources = "GetDeletedSource";
    public const string FriendlyName = "GetFriendlyName";

    public const int MaxCommandsPerRequest = 5;

    private const string LowestVolume = "--";
    private const double LowestDecibel = -80;
    private const string NowPlayingMarker = "Now Playing";
    private const string ValueElement = "value";

    [GeneratedRegex("0210|0220|0250|0300|0301")]
    internal static partial Regex CommandApiVersions();

    [GeneratedRegex(@"AV[CR]-[XSA]|SR500[6-9]|SR60(07|08|09|10|11|12|13)|SR70(07|08|09|10|11|12|13)|SR501[3-4]|NR1604|NR1710")]
    internal static partial Regex CommandInterfaceModels();

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        MaxCharactersInDocument = 1024 * 1024,
        MaxCharactersFromEntities = 1024,
    };

    public static XElement? ParseRoot(string xml)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), ReaderSettings);
            return XDocument.Load(reader).Root;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    public static DenonAvrDeviceInfo? ParseDeviceInfo(string xml)
    {
        if (ParseRoot(xml) is not { } root || root.Name.LocalName != "Device_Info") return null;

        var zones = new Dictionary<int, IReadOnlyList<DenonAvrSourceFunction>>();
        foreach (var capabilities in root.Elements("DeviceZoneCapabilities"))
        {
            if (!int.TryParse(capabilities.Element("Zone")?.Element("No")?.Value, out var number)) continue;
            var functions = capabilities.Element("InputSource")?.Element("List")?.Elements("Source")
                .Select(source => (Function: Text(source.Element("FuncName")), Name: Text(source.Element("DefaultName"))))
                .Where(source => source.Function is not null)
                .Select(source => new DenonAvrSourceFunction(source.Function!, source.Name ?? source.Function!))
                .ToArray();
            if (functions is not null) zones[number + 1] = functions;
        }

        return new DenonAvrDeviceInfo(
            Text(root.Element("ModelName")),
            Text(root.Element("CommApiVers")),
            Text(root.Element("MacAddress")),
            zones);
    }

    public static string BuildCommandRequest(IReadOnlyList<string> commands)
    {
        if (commands.Count is 0 or > MaxCommandsPerRequest)
            throw new ArgumentOutOfRangeException(nameof(commands), "A receiver answers one to five commands per request.");
        var builder = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<tx>");
        foreach (var command in commands)
            builder.Append("<cmd id=\"1\">").Append(command).Append("</cmd>");
        return builder.Append("</tx>").ToString();
    }

    public static IReadOnlyDictionary<string, XElement> ParseCommandResponse(string xml, IReadOnlyList<string> commands)
    {
        if (ParseRoot(xml) is not { } root || root.Name.LocalName != "rx")
            throw new InvalidDataException("The receiver did not answer the command request with a command response.");
        var answers = root.Elements().ToArray();
        if (answers.Length != commands.Count)
            throw new InvalidDataException(
                $"The receiver answered {answers.Length} of {commands.Count} commands in one request.");

        var byCommand = new Dictionary<string, XElement>(StringComparer.Ordinal);
        for (var i = 0; i < answers.Length; i++)
            if (answers[i].Name.LocalName == "cmd") byCommand[commands[i]] = answers[i];
        return byCommand;
    }

    public static DenonAvrZoneReading ReadZone(IReadOnlyDictionary<string, XElement> answers, int zone)
    {
        var element = "zone" + zone.ToString(CultureInfo.InvariantCulture);
        return new DenonAvrZoneReading(
            OnOff(Text(answers.GetValueOrDefault(PowerStatus)?.Element(element))),
            Text(answers.GetValueOrDefault(SourceStatus)?.Element(element)?.Element("source")),
            Decibel(Text(answers.GetValueOrDefault(VolumeStatus)?.Element(element)?.Element("volume"))),
            OnOff(Text(answers.GetValueOrDefault(MuteStatus)?.Element(element))));
    }

    public static bool HasZone(IReadOnlyDictionary<string, XElement> answers, int zone) =>
        answers.GetValueOrDefault(PowerStatus)?.Element("zone" + zone.ToString(CultureInfo.InvariantCulture)) is not null;

    public static string? ReadSoundMode(IReadOnlyDictionary<string, XElement> answers) =>
        Text(answers.GetValueOrDefault(SoundModeStatus)?.Element("surround"));

    public static string? ReadFriendlyName(IReadOnlyDictionary<string, XElement> answers) =>
        Text(answers.GetValueOrDefault(FriendlyName)?.Element("friendlyname"));

    public static DenonAvrSourceChanges ReadSourceChanges(IReadOnlyDictionary<string, XElement> answers)
    {
        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in answers.GetValueOrDefault(RenamedSources)?.Element("functionrename")?.Elements("list") ?? [])
            if (Text(row.Element("name")) is { } function && Text(row.Element("rename")) is { } name)
                renamed[function] = name;

        var deleted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in answers.GetValueOrDefault(DeletedSources)?.Element("functiondelete")?.Elements("list") ?? [])
            if (Text(row.Element("FuncName")) is { } function && Text(row.Element("use")) == "0")
                deleted.Add(function);

        return new DenonAvrSourceChanges(renamed, deleted);
    }

    public static DenonAvrStatusDocument? ParseStatus(params string?[] documents)
    {
        var roots = documents
            .Select(document => document is null ? null : ParseRoot(document))
            .Where(root => root is not null && root.Name.LocalName == "item")
            .Select(root => root!)
            .ToArray();
        if (roots.Length == 0) return null;

        string? Value(string name) => roots.Select(root => Text(root.Element(name)?.Element(ValueElement))).FirstOrDefault(v => v is not null);

        var listing = roots.Where(root => root.Element("InputFuncList") is not null).ToArray();
        var lists = Array.Find(listing, root => root.Element("SourceDelete") is not null) ?? listing.FirstOrDefault();
        var functions = lists?.Element("InputFuncList")!.Elements(ValueElement).Select(v => v.Value.Trim()).ToArray() ?? [];
        var renames = lists?.Element("RenameSource")?.Elements(ValueElement)
            .Select(v => (v.HasElements ? v.Elements().First().Value : v.Value).Trim()).ToArray() ?? [];
        var deletes = lists?.Element("SourceDelete")?.Elements(ValueElement).Select(v => v.Value.Trim()).ToArray() ?? [];

        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < functions.Length; i++)
        {
            if (i < renames.Length && renames[i].Length > 0) renamed[functions[i]] = renames[i];
            if (i < deletes.Length && deletes[i] == "DEL") deleted.Add(functions[i]);
        }

        return new DenonAvrStatusDocument(
            new DenonAvrZoneReading(
                OnOff(Value("ZonePower") ?? Value("Power")),
                Value("InputFuncSelect"),
                Decibel(Value("MasterVolume")),
                OnOff(Value("Mute"))),
            Value("selectSurround") ?? Value("SurrMode"),
            Value("FriendlyName"),
            functions.Where(f => f.Length > 0).Select(f => new DenonAvrSourceFunction(f, f)).ToArray(),
            new DenonAvrSourceChanges(renamed, deleted));
    }

    public static DenonAvrNowPlaying? ParseNowPlaying(string xml)
    {
        if (ParseRoot(xml) is not { } root || root.Element("szLine") is not { } lines) return null;
        var values = lines.Elements(ValueElement).Select(v => v.Value.Trim()).ToArray();
        if (values.Length == 0 || !values[0].StartsWith(NowPlayingMarker, StringComparison.Ordinal))
            return new DenonAvrNowPlaying(false, null, null);
        return new DenonAvrNowPlaying(true, NonEmpty(values.ElementAtOrDefault(1)), NonEmpty(values.ElementAtOrDefault(2)));
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string? Text(XElement? element) => NonEmpty(element?.Value.Trim());

    private static bool? OnOff(string? value) => value?.ToUpperInvariant() switch
    {
        "ON" => true,
        "OFF" or "STANDBY" => false,
        _ => null,
    };

    private static double? Decibel(string? value) => value == LowestVolume
        ? LowestDecibel
        : double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var decibel) ? decibel : null;
}
