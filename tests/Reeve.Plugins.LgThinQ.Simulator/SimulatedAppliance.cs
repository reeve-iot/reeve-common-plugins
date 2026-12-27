using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.LgThinQ.Simulator;

public sealed class SimulatedAppliance
{
    private const string Info = "deviceInfo";
    private const string Temperatures = "temperatureInUnits";
    private const string Operation = "operation";
    private const string Off = "POWER_OFF";
    private const string RunState = "runState";
    private const string CompartmentName = "locationName";

    private readonly JsonObject listing;

    public SimulatedAppliance(string folder)
    {
        listing = Load(folder, "device.json").AsObject();
        Profile = Load(folder, "profile.json");
        State = Load(folder, "status.json");
        EnergyProfile = Load(folder, "energy_profile.json");
        foreach (var file in Directory.GetFiles(folder, "energy_*.json").Where(file => !file.EndsWith("energy_profile.json", StringComparison.Ordinal)))
        {
            var usage = JsonNode.Parse(File.ReadAllText(file))!;
            foreach (var reading in usage["result"]!["dataList"]!.AsArray())
            {
                Usage[(string)reading!["usedDate"]!] = reading["energyUsage"]!.GetValue<double>();
            }
        }
    }

    public string Id => (string)listing["deviceId"]!;

    public string Type
    {
        get => (string)listing[Info]!["deviceType"]!;
        set => listing[Info]!["deviceType"] = value;
    }

    public string Alias
    {
        get => (string)listing[Info]!["alias"]!;
        set => listing[Info]!["alias"] = value;
    }

    public JsonNode Profile { get; set; }

    public JsonNode State { get; set; }

    public JsonNode EnergyProfile { get; }

    public Dictionary<string, double> Usage { get; } = [];

    public bool Connected { get; set; } = true;

    public bool IgnoresCommands { get; set; }

    public bool RemoteStartOff { get; set; }

    internal JsonNode Listing => listing.DeepClone();

    internal (string? Error, JsonObject? Report) Control(JsonObject payload)
    {
        if (!Connected)
        {
            return ("1222", null);
        }

        if (RemoteStartOff)
        {
            return ("2301", null);
        }

        var location = (string?)payload["location"]?["locationName"];
        var profile = Profile["property"] is JsonArray parts
            ? parts.FirstOrDefault(part => (string?)part!["location"]?["locationName"] == location)
            : Profile["property"];
        if (profile is null)
        {
            return ("1102", null);
        }

        foreach (var (resource, settings) in payload.Where(entry => entry.Key != "location"))
        {
            if (Refusal(profile, resource, settings!.AsObject()) is { } refusal)
            {
                return (refusal, null);
            }
        }

        return (null, IgnoresCommands ? [] : Apply(payload, location));
    }

    private static JsonNode Load(string folder, string file) => JsonNode.Parse(File.ReadAllText(Path.Combine(folder, file)))!;

    private string? Refusal(JsonNode profile, string resource, JsonObject settings)
    {
        var described = profile[resource] is JsonArray entries ? entries.FirstOrDefault(entry => IsFor(entry!, settings)) : profile[resource];
        foreach (var (name, value) in settings.Where(entry => entry.Key is not ("unit" or CompartmentName)))
        {
            var rule = described?[name];
            if (rule?["mode"] is not JsonArray modes || !modes.Any(mode => (string?)mode == "w") || !Accepts(rule["value"]?["w"], value!))
            {
                return "1102";
            }
        }

        return resource == Operation ? PowerRefusal(settings) : IsSwitchedOff() ? "2304" : null;
    }

    private string? PowerRefusal(JsonObject settings)
    {
        var (name, value) = settings.Single();
        var now = (string?)State[Operation]?[name];
        return (now, (string?)value) switch
        {
            ("POWER_ON", "POWER_ON") => "2302",
            (Off, Off) => "2304",
            _ => null,
        };
    }

    private bool IsSwitchedOff() =>
        State is JsonObject whole && whole[Operation] is JsonObject operation && operation.Any(entry => (string?)entry.Value == Off);

    private static bool IsFor(JsonNode entry, JsonObject settings) =>
        settings[CompartmentName] is { } compartment
            ? (string?)entry[CompartmentName] == (string?)compartment
            : (string?)entry["unit"] == (string?)settings["unit"];

    private static bool Accepts(JsonNode? allowed, JsonNode value) => allowed switch
    {
        null => true,
        JsonArray options => options.Any(option => JsonNode.DeepEquals(option, value)),
        JsonObject range when value.GetValueKind() == JsonValueKind.Number => IsInRange(range, value.ToJsonString()),
        _ => false,
    };

    private static bool IsInRange(JsonObject range, string text)
    {
        var number = decimal.Parse(text, CultureInfo.InvariantCulture);
        decimal Bound(string name) => decimal.Parse(range[name]!.ToJsonString(), CultureInfo.InvariantCulture);
        return number >= Bound("min") && number <= Bound("max") && (number - Bound("min")) % Bound("step") == 0;
    }

    private JsonObject? Apply(JsonObject payload, string? location)
    {
        var report = new JsonObject();
        if (location is not null)
        {
            report["location"] = new JsonObject { ["locationName"] = location };
        }

        foreach (var (resource, settings) in payload.Where(entry => entry.Key != "location"))
        {
            report[resource] = resource switch
            {
                Temperatures when settings![CompartmentName] is not null => SetCompartment(settings.AsObject()),
                Temperatures => HeatTo(settings!.AsObject()),
                _ when State[resource] is JsonArray => SetEntry(resource, settings!.AsObject()),
                Operation when State[RunState] is not null => null,
                _ => Store(resource, settings!.AsObject()),
            };
            if (report[resource] is null)
            {
                report.Remove(resource);
                report[RunState] = Run((string)settings!.AsObject().Single().Value!);
            }
        }

        return report;
    }

    private JsonObject Store(string resource, JsonObject settings)
    {
        foreach (var (name, value) in settings)
        {
            State[resource]![name] = value!.DeepClone();
        }

        return settings.DeepClone().AsObject();
    }

    private JsonObject Run(string operation)
    {
        State[RunState]!["currentState"] = operation switch
        {
            "START" => "RUNNING",
            "STOP" => "PAUSE",
            "POWER_ON" => "INITIAL",
            _ => Off,
        };
        return State[RunState]!.DeepClone().AsObject();
    }

    private JsonArray SetEntry(string resource, JsonObject settings)
    {
        var entry = State[resource]!.AsArray().Single(entry => IsFor(entry!, settings))!;
        foreach (var (name, value) in settings)
        {
            entry[name] = value!.DeepClone();
        }

        return [entry.DeepClone()];
    }

    private JsonArray SetCompartment(JsonObject settings)
    {
        var celsius = settings["targetTemperatureC"]!.GetValue<double>();
        var compartment = State[Temperatures]!.AsArray().Single(entry => IsFor(entry!, settings))!;
        compartment["targetTemperatureC"] = settings["targetTemperatureC"]!.DeepClone();
        compartment["targetTemperatureF"] = (int)Math.Round((celsius * 9 / 5) + 32);
        return [compartment.DeepClone()];
    }

    private JsonArray HeatTo(JsonObject settings)
    {
        var celsius = settings.Single(entry => entry.Key != "unit").Value!.GetValue<double>();
        foreach (var entry in State[Temperatures]!.AsArray())
        {
            entry!["targetTemperature"] = (string)entry["unit"]! == "C" ? celsius : Math.Round((celsius * 9 / 5) + 32);
        }

        return State[Temperatures]!.DeepClone().AsArray();
    }
}
