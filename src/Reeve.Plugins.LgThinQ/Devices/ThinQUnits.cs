using System.Text.Json.Nodes;
using Reeve.Plugins.LgThinQ.Api;

namespace Reeve.Plugins.LgThinQ.Devices;

internal static class ThinQUnits
{
    private const string MainLocation = "MAIN";
    private const string MiniLocation = "MINI";

    private static readonly HashSet<string> SupportedTypes = new(StringComparer.Ordinal)
    {
        "DEVICE_AIR_CONDITIONER", "DEVICE_AIR_PURIFIER", "DEVICE_DEHUMIDIFIER", "DEVICE_HOOD", "DEVICE_REFRIGERATOR",
        "DEVICE_KIMCHI_REFRIGERATOR",
        "DEVICE_WASHER", "DEVICE_WASHTOWER_WASHER", "DEVICE_DRYER", "DEVICE_WASHTOWER_DRYER",
    };

    public static bool Supports(string deviceType) => SupportedTypes.Contains(deviceType);

    public static IReadOnlyList<ThinQUnit> Build(ThinQListedDevice device, JsonObject profile, bool reportsEnergy)
    {
        var properties = profile["property"];
        var name = Name(device);
        return device.Type switch
        {
            "DEVICE_AIR_CONDITIONER" => AirConditioner(device, properties, reportsEnergy),
            "DEVICE_AIR_PURIFIER" => [new AirPurifierUnit(name, properties) { ReportsEnergy = reportsEnergy }],
            "DEVICE_DEHUMIDIFIER" => [new DehumidifierUnit(name, properties) { ReportsEnergy = reportsEnergy }],
            "DEVICE_HOOD" => Hood(device, properties, reportsEnergy),
            "DEVICE_REFRIGERATOR" => Refrigerator(device, properties, reportsEnergy),
            "DEVICE_KIMCHI_REFRIGERATOR" => KimchiRefrigerator(name, properties, reportsEnergy),
            "DEVICE_WASHER" or "DEVICE_WASHTOWER_WASHER" => Washer(device, profile, reportsEnergy),
            "DEVICE_DRYER" or "DEVICE_WASHTOWER_DRYER" =>
                [new LaundryUnit(name, LaundryKind.Dryer, properties, null, ReportsErrors(profile)) { ReportsEnergy = reportsEnergy }],
            _ => [],
        };
    }

    private static List<ThinQUnit> AirConditioner(ThinQListedDevice device, JsonNode? properties, bool reportsEnergy)
    {
        var units = new List<ThinQUnit> { new AirConditionerUnit(Name(device), properties) { ReportsEnergy = reportsEnergy } };
        if (AirQualityUnit.IsOffered(properties))
        {
            units.Add(new AirQualityUnit(Name(device, "air", "air quality"), properties));
        }

        return units;
    }

    private static List<ThinQUnit> Hood(ThinQListedDevice device, JsonNode? properties, bool reportsEnergy)
    {
        var controls = new HoodControls(properties);
        var units = new List<ThinQUnit>();
        if (controls.Fan is not null)
        {
            units.Add(new HoodFanUnit(Name(device), controls) { ReportsEnergy = reportsEnergy });
        }

        if (controls.Lamp is not null)
        {
            units.Add(new HoodLampUnit(Name(device, "lamp", "lamp"), controls));
        }

        return units;
    }

    private static List<ThinQUnit> Refrigerator(ThinQListedDevice device, JsonNode? properties, bool reportsEnergy)
    {
        var units = new List<ThinQUnit> { new RefrigeratorUnit(Name(device), properties) { ReportsEnergy = reportsEnergy } };
        if (RefrigeratorDoorUnit.IsOffered(properties))
        {
            units.Add(new RefrigeratorDoorUnit(Name(device, "door", "door")));
        }

        var express = new RefrigeratorExpressUnit(Name(device, "express", "express functions"), properties);
        if (express.HasFunctions)
        {
            units.Add(express);
        }

        return units;
    }

    private static IReadOnlyList<ThinQUnit> KimchiRefrigerator(ThinQUnitName name, JsonNode? properties, bool reportsEnergy)
    {
        var unit = new KimchiRefrigeratorUnit(name, properties) { ReportsEnergy = reportsEnergy };
        return unit.HasCompartments ? [unit] : [];
    }

    private static List<ThinQUnit> Washer(ThinQListedDevice device, JsonObject profile, bool reportsEnergy)
    {
        var units = new List<ThinQUnit>();
        foreach (var (location, name) in new[] { (MainLocation, Name(device)), (MiniLocation, Name(device, "mini", "mini")) })
        {
            if ((profile["property"] as JsonArray).AtLocation(location) is { } part)
            {
                units.Add(new LaundryUnit(name, LaundryKind.Washer, part, location, ReportsErrors(profile))
                {
                    ReportsEnergy = reportsEnergy && location == MainLocation,
                });
            }
        }

        return units;
    }

    private static bool ReportsErrors(JsonObject profile) => profile["error"] is JsonArray { Count: > 0 };

    private static ThinQUnitName Name(ThinQListedDevice device) => new($"lg-thinq:{device.Id}", device.Name);

    private static ThinQUnitName Name(ThinQListedDevice device, string suffix, string label) =>
        new($"lg-thinq:{device.Id}:{suffix}", $"{device.Name} {label}");
}
