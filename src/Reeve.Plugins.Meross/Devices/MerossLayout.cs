using System.Text.Json.Nodes;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Devices;

internal sealed record MerossLayout(IReadOnlyList<MerossUnit> Units, IReadOnlyList<MerossPoll> Polls)
{
    public string Signature => string.Join('|', Units.Select(unit => $"{unit.SourceId}={unit.Signature}"));
}

internal static class MerossLayoutBuilder
{
    private const int SubdevicesPerRequest = 4;

    private static readonly string[] OutletTypePrefixes = ["mss1", "mss2", "mss3", "mss4", "mss6", "mop"];
    private static readonly HashSet<string> ValveKeys = ["mts100", "mts100v3", "mts150", "mts150p"];
    private static readonly HashSet<string> TemperatureHumidityKeys = ["ms100", "tempHum"];
    private const string ContactKey = "doorWindow";
    private const string SmokeKey = "smokeAlarm";

    private static readonly Dictionary<string, string> Models = new()
    {
        ["tempHum"] = "ms100f",
        [ContactKey] = "ms200",
        [SmokeKey] = "gs559",
    };

    private static readonly Version FirstShutterFirmwareWithPositions = new(6, 6, 6);

    public static MerossLayout Build(
        MerossIdentity identity, JsonObject allPayload, string friendlyName, IDictionary<string, string> knownKinds)
    {
        var digest = new MerossSnapshot(allPayload, new Dictionary<string, IReadOnlyList<JsonObject>>()).Digest;
        var root = $"meross:{identity.Uuid}";
        var units = new List<MerossUnit>();
        var polls = new List<MerossPoll>();

        if (digest.Child("hub") is not null)
        {
            AddHub(identity, digest, knownKinds, root, friendlyName, units, polls);
        }
        else if (digest.Child(MerossKeys.Thermostat)?[MerossKeys.Mode] is { } modes)
        {
            AddThermostats(modes, digest.Child(MerossKeys.Thermostat)?[MerossKeys.SummerMode], root, friendlyName, units);
        }
        else if (digest["garageDoor"] is { } doors)
        {
            AddGarageDoors(doors, root, friendlyName, units);
        }
        else if (identity.Has(MerossNamespaces.RollerShutterState) && identity.Has(MerossNamespaces.RollerShutterPosition))
        {
            units.Add(new RollerShutterUnit(root, friendlyName, 0, MovesToPosition(identity)));
            polls.Add(new MerossPoll("shutter-state", MerossNamespaces.RollerShutterState, new JsonObject { [MerossKeys.State] = new JsonArray() }));
            polls.Add(new MerossPoll("shutter-position", MerossNamespaces.RollerShutterPosition, new JsonObject { [MerossKeys.Position] = new JsonArray() }));
        }
        else if (identity.Has(MerossNamespaces.Light) && MerossJson.Items(digest[MerossKeys.Light]).FirstOrDefault() is { } light)
        {
            var channel = light.Integer(MerossKeys.Channel) ?? 0;
            units.Add(new LightUnit(root, friendlyName, channel,
                identity.Ability(MerossNamespaces.Light).Integer(MerossKeys.Capacity) ?? MerossCanonicalMaps.LightCapacityLuminance,
                identity.Has(MerossNamespaces.ToggleX) && MerossJson.ByChannel(digest[MerossKeys.ToggleX], channel) is not null));
        }
        else
        {
            AddToggles(identity, digest, root, friendlyName, units, polls);
        }

        return new MerossLayout(units, polls);
    }

    private static bool MovesToPosition(MerossIdentity identity) =>
        Version.TryParse(identity.FirmwareVersion, out var firmware) && firmware >= FirstShutterFirmwareWithPositions;

    private static void AddToggles(
        MerossIdentity identity, JsonObject digest, string root, string friendlyName, List<MerossUnit> units, List<MerossPoll> polls)
    {
        var merossChannels = MerossJson.Items(digest[MerossKeys.ToggleX])
            .Select(entry => entry.Integer(MerossKeys.Channel) ?? 0)
            .Distinct()
            .Order()
            .ToList();
        var legacy = merossChannels.Count == 0 && digest.Child(MerossKeys.Toggle) is not null && identity.Has(MerossNamespaces.Toggle);

        if (merossChannels.Count == 0 && !legacy)
        {
            return;
        }

        var channels = merossChannels.Count <= 1
            ? [new ToggleChannel(1, merossChannels.FirstOrDefault())]
            : merossChannels.Where(channel => channel != 0).Select(channel => new ToggleChannel(channel, channel)).ToList();

        var metersPower = identity.Has(MerossNamespaces.Electricity);
        var metersEnergy = identity.Has(MerossNamespaces.ConsumptionX);
        var outlet = metersPower || metersEnergy
            || OutletTypePrefixes.Any(prefix => identity.Type.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        units.Add(new ToggleUnit(root, friendlyName, outlet, channels, legacy, outlet && metersPower, outlet && metersEnergy));

        if (metersPower)
        {
            polls.Add(new MerossPoll("electricity", MerossNamespaces.Electricity,
                new JsonObject { ["electricity"] = new JsonObject() }));
        }

        if (metersEnergy)
        {
            polls.Add(new MerossPoll("consumption", MerossNamespaces.ConsumptionX,
                new JsonObject { ["consumptionx"] = new JsonArray() }, Slow: true));
        }
    }

    private static void AddThermostats(
        JsonNode modes, JsonNode? summerModes, string root, string friendlyName, List<MerossUnit> units)
    {
        var entries = MerossJson.Items(modes).ToList();
        foreach (var entry in entries)
        {
            var channel = entry.Integer(MerossKeys.Channel) ?? 0;
            units.Add(new ThermostatUnit(
                entries.Count == 1 ? root : $"{root}:thermostat{channel}",
                entries.Count == 1 ? friendlyName : $"{friendlyName} {channel}",
                channel,
                MerossCanonicalMaps.Temperature(entry.Number(MerossKeys.Min)),
                MerossCanonicalMaps.Temperature(entry.Number(MerossKeys.Max)),
                MerossJson.ByChannel(summerModes, channel).Integer(MerossKeys.Mode) == MerossCanonicalMaps.ThermostatSummerModeCool
                    ? ClimateDirection.Cooling
                    : ClimateDirection.Heating));
        }
    }

    private static void AddGarageDoors(JsonNode doors, string root, string friendlyName, List<MerossUnit> units)
    {
        var entries = MerossJson.Items(doors).ToList();
        foreach (var entry in entries.Where(entry => entry.Integer("doorEnable") != 0))
        {
            var channel = entry.Integer(MerossKeys.Channel) ?? 0;
            units.Add(new GarageDoorUnit(
                entries.Count == 1 ? root : $"{root}:door{channel}",
                entries.Count == 1 ? friendlyName : $"{friendlyName} {channel}",
                channel));
        }
    }

    private static void AddHub(
        MerossIdentity identity, JsonObject digest, IDictionary<string, string> knownKinds, string root, string friendlyName,
        List<MerossUnit> units, List<MerossPoll> polls)
    {
        units.Add(new HubUnit(root, friendlyName, identity));

        var valves = new List<string>();
        var sensors = new List<string>();

        foreach (var entry in HubSubdevices.List(digest))
        {
            var id = entry.Text(MerossKeys.Id)!;
            var sourceId = $"{root}:{id.ToLowerInvariant()}";
            if (KindOf(entry, sourceId, knownKinds) is not { } kind)
            {
                continue;
            }

            var name = $"Meross {Models.GetValueOrDefault(kind, kind)} {id}";

            if (ValveKeys.Contains(kind))
            {
                units.Add(new HubValveUnit(sourceId, name, id, kind));
                valves.Add(id);
            }
            else
            {
                units.Add(kind switch
                {
                    ContactKey => new HubContactUnit(sourceId, name, id),
                    SmokeKey => new HubSmokeUnit(sourceId, name, id),
                    _ => new HubTemperatureHumidityUnit(sourceId, name, id),
                });
                sensors.Add(id);
            }
        }

        AddChunked(polls, "valves", MerossNamespaces.HubMts100All, valves);
        AddChunked(polls, "sensors", MerossNamespaces.HubSensorAll, sensors);

        if (valves.Count + sensors.Count > 0 && identity.Has(MerossNamespaces.HubBattery))
        {
            polls.Add(new MerossPoll("battery", MerossNamespaces.HubBattery, new JsonObject { ["battery"] = new JsonArray() }, Slow: true));
        }
    }

    private static string? KindOf(JsonObject entry, string sourceId, IDictionary<string, string> knownKinds)
    {
        var reported = entry.Select(member => member.Key).Where(key => entry[key] is JsonObject).ToList();
        if (reported.Count == 0)
        {
            return knownKinds.TryGetValue(sourceId, out var known) ? known : null;
        }

        var kind = reported.Find(IsKnown);
        if (kind is not null)
        {
            knownKinds[sourceId] = kind;
        }

        return kind;
    }

    private static bool IsKnown(string key) =>
        ValveKeys.Contains(key) || TemperatureHumidityKeys.Contains(key) || key is ContactKey or SmokeKey;

    private static void AddChunked(List<MerossPoll> polls, string id, string @namespace, List<string> subdeviceIds)
    {
        foreach (var chunk in subdeviceIds.Chunk(SubdevicesPerRequest))
        {
            var ids = new JsonArray();
            foreach (var subdeviceId in chunk)
            {
                ids.Add((JsonNode)new JsonObject { [MerossKeys.Id] = subdeviceId });
            }

            polls.Add(new MerossPoll($"{id}:{string.Join(',', chunk)}", @namespace, new JsonObject { [MerossKeys.All] = ids }));
        }
    }
}
