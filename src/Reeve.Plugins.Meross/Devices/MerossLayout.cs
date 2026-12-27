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
    private static readonly HashSet<string> TemperatureHumidityKeys = ["ms100", "ms100f"];
    private const string ContactKey = "doorWindow";
    private const string SmokeKey = "smokeAlarm";

    public static MerossLayout Build(MerossIdentity identity, JsonObject allPayload, string friendlyName)
    {
        var digest = new MerossSnapshot(allPayload, new Dictionary<string, IReadOnlyList<JsonObject>>()).Digest;
        var root = $"meross:{identity.Uuid}";
        var units = new List<MerossUnit>();
        var polls = new List<MerossPoll>();

        if (digest.Child("hub") is { } hub)
        {
            AddHub(identity, hub, root, friendlyName, units, polls);
        }
        else if (digest.Child("thermostat")?["mode"] is { } modes)
        {
            AddThermostats(modes, root, friendlyName, units);
        }
        else if (digest["garageDoor"] is { } doors)
        {
            AddGarageDoors(doors, root, friendlyName, units);
        }
        else if (identity.Has(MerossNamespaces.RollerShutterState) && identity.Has(MerossNamespaces.RollerShutterPosition))
        {
            units.Add(new RollerShutterUnit(root, friendlyName, 0));
            polls.Add(new MerossPoll("shutter-state", MerossNamespaces.RollerShutterState, new JsonObject { ["state"] = new JsonArray() }));
            polls.Add(new MerossPoll("shutter-position", MerossNamespaces.RollerShutterPosition, new JsonObject { ["position"] = new JsonArray() }));
        }
        else if (identity.Has(MerossNamespaces.Light) && MerossJson.Items(digest["light"]).FirstOrDefault() is { } light)
        {
            units.Add(new LightUnit(root, friendlyName, light.Integer("channel") ?? 0,
                identity.Ability(MerossNamespaces.Light).Integer("capacity") ?? light.Integer("capacity") ?? 0,
                identity.Has(MerossNamespaces.ToggleX)));
        }
        else
        {
            AddToggles(identity, digest, root, friendlyName, units, polls);
        }

        return new MerossLayout(units, polls);
    }

    private static void AddToggles(
        MerossIdentity identity, JsonObject digest, string root, string friendlyName, List<MerossUnit> units, List<MerossPoll> polls)
    {
        var merossChannels = MerossJson.Items(digest["togglex"])
            .Select(entry => entry.Integer("channel") ?? 0)
            .Distinct()
            .Order()
            .ToList();
        var legacy = merossChannels.Count == 0 && digest.Child("toggle") is not null && identity.Has(MerossNamespaces.Toggle);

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

    private static void AddThermostats(JsonNode modes, string root, string friendlyName, List<MerossUnit> units)
    {
        var entries = MerossJson.Items(modes).ToList();
        foreach (var entry in entries)
        {
            var channel = entry.Integer("channel") ?? 0;
            units.Add(new ThermostatUnit(
                entries.Count == 1 ? root : $"{root}:thermostat{channel}",
                entries.Count == 1 ? friendlyName : $"{friendlyName} {channel}",
                channel,
                MerossCanonicalMaps.Temperature(entry.Number("min")),
                MerossCanonicalMaps.Temperature(entry.Number("max"))));
        }
    }

    private static void AddGarageDoors(JsonNode doors, string root, string friendlyName, List<MerossUnit> units)
    {
        var entries = MerossJson.Items(doors).ToList();
        foreach (var entry in entries.Where(entry => entry.Integer("doorEnable") != 0))
        {
            var channel = entry.Integer("channel") ?? 0;
            units.Add(new GarageDoorUnit(
                entries.Count == 1 ? root : $"{root}:door{channel}",
                entries.Count == 1 ? friendlyName : $"{friendlyName} {channel}",
                channel));
        }
    }

    private static void AddHub(
        MerossIdentity identity, JsonObject hub, string root, string friendlyName, List<MerossUnit> units, List<MerossPoll> polls)
    {
        units.Add(new HubUnit(root, friendlyName, identity));

        var valves = new List<string>();
        var sensors = new List<string>();

        foreach (var entry in MerossJson.Items(hub["subdevice"]))
        {
            if (entry.Text("id") is not { } id)
            {
                continue;
            }

            var kind = entry.Select(member => member.Key).FirstOrDefault(key => entry[key] is JsonObject && IsKnown(key));
            var sourceId = $"{root}:{id.ToLowerInvariant()}";
            var name = $"{kind} {id}";

            if (kind is not null && ValveKeys.Contains(kind))
            {
                units.Add(new HubValveUnit(sourceId, name, id));
                valves.Add(id);
            }
            else if (kind is not null)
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

    private static bool IsKnown(string key) =>
        ValveKeys.Contains(key) || TemperatureHumidityKeys.Contains(key) || key is ContactKey or SmokeKey;

    private static void AddChunked(List<MerossPoll> polls, string id, string @namespace, List<string> subdeviceIds)
    {
        foreach (var chunk in subdeviceIds.Chunk(SubdevicesPerRequest))
        {
            var ids = new JsonArray();
            foreach (var subdeviceId in chunk)
            {
                ids.Add((JsonNode)new JsonObject { ["id"] = subdeviceId });
            }

            polls.Add(new MerossPoll($"{id}:{string.Join(',', chunk)}", @namespace, new JsonObject { ["all"] = ids }));
        }
    }
}
