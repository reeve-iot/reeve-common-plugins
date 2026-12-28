using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.HomeConnect.Protocol;
using Reeve.Plugins.Shared;

namespace Reeve.Plugins.HomeConnect.Devices;

internal sealed record ApplianceRequest(HttpMethod Method, HomeConnectRoute Route, JsonObject? Data);

internal static class ApplianceCommands
{
    private const string NothingSent = "Nothing was sent.";
    private const string Composite = "composite";
    private const int LongestQuote = 80;
    private const string ProgramExample = """{"program":"eco_50","options":[{"key":"BSH.Common.Option.StartInRelative","value":600}]}""";
    private const string OptionExample = """{"key":"BSH.Common.Option.Duration","value":600}""";
    private const string SettingExample = """{"key":"BSH.Common.Setting.ChildLock","value":true}""";

    private sealed record RawCommand(
        string Name,
        string DisplayName,
        string Description,
        string Example,
        string? TextMember,
        bool NeedsPrograms,
        Func<ApplianceSnapshot, JsonElement, ApplianceRequest> Translate);

    private static readonly IReadOnlyList<RawCommand> RawCommands =
    [
        new("startProgram", "Start a programme with options", $"A programme, or {ProgramExample}", ProgramExample, "program", true,
            (snapshot, value) => StartProgram(snapshot, Program(snapshot, value), Options(value))),
        new("selectProgram", "Select a programme with options", $"A programme, or {ProgramExample}", ProgramExample, "program", true,
            (snapshot, value) => SelectProgram(snapshot, Program(snapshot, value), Options(value))),
        new("setOption", "Set a programme option", OptionExample, OptionExample, null, true,
            (snapshot, value) => SetOption(snapshot, Key(value, ".Option."), Value(value))),
        new("setSetting", "Change a setting", SettingExample, SettingExample, null, false,
            (snapshot, value) => SetSetting(snapshot, Key(value, ".Setting."), Value(value))),
        new("runCommand", "Run a command", "A command key, such as BSH.Common.Command.OpenDoor",
            """{"key":"BSH.Common.Command.OpenDoor"}""", "key", false,
            (snapshot, value) => RunCommand(snapshot, Key(value, ".Command."))),
    ];

    public static IReadOnlyList<ApplianceRequest> Translate(ApplianceSnapshot snapshot, string sourceId, DeviceCommand command)
    {
        RequireOnline(snapshot);
        if (command.Values.Count == 0)
        {
            throw Refuse("The command carries no value.");
        }

        if (sourceId != snapshot.Info.Id)
        {
            return ApplianceLights.Find(snapshot, sourceId) is { } light
                ? Light(snapshot, light, command)
                : throw Refuse($"{sourceId} takes no commands.");
        }

        return ApplianceClimate.Is(snapshot)
            ? command.Values.Select(value => Climate(snapshot, value)).ToList()
            : Appliance(snapshot, command);
    }

    public static IEnumerable<CanonicalUnmappedProperty> RawProperties(ApplianceSnapshot snapshot)
        => RawCommandsOf(snapshot).Select(command => new CanonicalUnmappedProperty(
            command.Name, UnmappedPropertyValueType.String, null, command.DisplayName, Writable: true,
            Description: command.Description));

    public static IReadOnlyList<ApplianceRequest> TranslateRaw(ApplianceSnapshot snapshot, string commandName, string payloadJson)
    {
        RequireOnline(snapshot);
        var offered = RawCommandsOf(snapshot).ToList();
        return commandName switch
        {
            _ when offered.Find(command => command.Name == commandName) is { } command
                => [command.Translate(snapshot, Argument(command, HomeConnectJson.TryParse(payloadJson)))],
            Composite => throw Refuse(
                $"Home Connect takes one raw property at a time: send each of {string.Join(", ", offered.Select(command => command.Name))} on its own."),
            _ => throw Refuse($"'{Quoted(commandName)}' is not a command of {Named(snapshot)}."),
        };
    }

    private static IEnumerable<RawCommand> RawCommandsOf(ApplianceSnapshot snapshot)
    {
        var hasPrograms = ApplianceKeys.TypesWithPrograms.Contains(snapshot.Info.Type);
        return RawCommands.Where(command => hasPrograms || !command.NeedsPrograms);
    }

    private static JsonElement Argument(RawCommand command, JsonElement payload)
        => HomeConnectJson.Member(payload, command.Name) switch
        {
            { ValueKind: JsonValueKind.Object } value => value,
            { ValueKind: JsonValueKind.String } value => FromText(command, value.GetString()!.Trim()),
            _ => throw Refuse($$"""The payload of {{command.Name}} is {"{{command.Name}}": …} with a text or an object."""),
        };

    private static JsonElement FromText(RawCommand command, string text)
        => text switch
        {
            ['{', ..] => HomeConnectJson.TryParse(text) is { ValueKind: JsonValueKind.Object } parsed
                ? parsed
                : throw Refuse($"The text of {command.Name} starts with a brace but is not valid JSON."),
            _ when command.TextMember is { } member
                => HomeConnectJson.TryParse(new JsonObject { [member] = text }.ToJsonString()),
            _ => throw Refuse($"The value of {command.Name} is an object such as {command.Example}."),
        };

    private static List<ApplianceRequest> Appliance(ApplianceSnapshot snapshot, DeviceCommand command)
    {
        var mode = command.Values.FirstOrDefault(value => value.Key == ApplianceProjection.ModeKey)?.TextValue;
        var program = mode is null ? null : Program(snapshot, mode);
        var starts = command.Values.Any(value => value is { Key: ApplianceProjection.CommandKey, TokenValue: ApplianceCommandTokens.Start });
        var requests = new List<ApplianceRequest>();
        foreach (var value in command.Values)
        {
            switch (value.Key)
            {
                case ApplianceProjection.ModeKey when program is not null:
                    if (!starts)
                    {
                        requests.Add(SelectProgram(snapshot, program, null));
                    }

                    break;
                case ApplianceProjection.CommandKey:
                    requests.Add(Verb(snapshot, value.TokenValue, program));
                    break;
                case ApplianceProjection.PowerKey when value.BoolValue is { } on:
                    requests.Add(Power(snapshot, on));
                    break;
                default:
                    requests.Add(TargetTemperature(snapshot, value));
                    break;
            }
        }

        return requests;
    }

    private static ApplianceRequest Verb(ApplianceSnapshot snapshot, string? verb, string? program)
    {
        if (verb is null || !ApplianceProjection.Verbs(snapshot).Contains(verb))
        {
            throw Refuse($"{Named(snapshot)} does not offer '{verb}'.");
        }

        return verb switch
        {
            ApplianceCommandTokens.Start => StartProgram(snapshot,
                program ?? RequireKnownProgram(snapshot).SelectedProgram ?? throw Refuse(
                    $"No programme is selected on {Named(snapshot)}. Choose one first, or send the programme together with the start."),
                null),
            ApplianceCommandTokens.Pause => RunCommand(snapshot, ApplianceKeys.PauseCommand),
            ApplianceCommandTokens.Resume => RunCommand(snapshot, ApplianceKeys.ResumeCommand),
            _ => new ApplianceRequest(HttpMethod.Delete, HomeConnectRoute.Of(snapshot.Info.Id, "/programs/active"), null),
        };
    }

    private static ApplianceRequest Power(ApplianceSnapshot snapshot, bool on)
    {
        var off = ApplianceProjection.OffValue(snapshot)
            ?? throw Refuse($"{Named(snapshot)} cannot be switched on and off over Home Connect.");
        return SetSetting(snapshot, ApplianceKeys.PowerState, on ? ApplianceKeys.PowerOn : off);
    }

    private static ApplianceRequest TargetTemperature(ApplianceSnapshot snapshot, DeviceCommandValue value)
    {
        foreach (var zone in ApplianceTemperatures.Zones)
        {
            if (value.Key != ApplianceTemperatures.StateKey(zone.Channel, ApplianceTemperatures.TargetMember)
                || !snapshot.Settings.TryGetValue(zone.SettingKey, out var setting) || value.NumberValue is not { } celsius)
            {
                continue;
            }

            if (setting.Limits is { Writable: false })
            {
                break;
            }

            return SetSetting(snapshot, zone.SettingKey, Within(setting, celsius));
        }

        throw Refuse($"{Named(snapshot)} does not let Reeve set {value.Key}.");
    }

    private static double Within(ApplianceItem item, double celsius)
    {
        var degrees = ApplianceTemperatures.FromCelsius(celsius, item.Unit);
        return degrees < item.Limits?.Min || degrees > item.Limits?.Max
            ? throw Refuse($"The temperature must be from {item.Limits.Min} to {item.Limits.Max} {item.Unit}.")
            : degrees;
    }

    private static ApplianceRequest Climate(ApplianceSnapshot snapshot, DeviceCommandValue value)
    {
        switch (value.Key)
        {
            case "climate.mode" when value.TokenValue == ClimateModeTokens.SystemOff
                                     && snapshot.Settings.ContainsKey(ApplianceKeys.PowerState):
                return SetSetting(snapshot, ApplianceKeys.PowerState,
                    ApplianceProjection.OffValue(snapshot) ?? ApplianceKeys.PowerStandby);
            case "climate.mode" when value.TokenValue is { } mode && ApplianceClimate.Modes(snapshot).Contains(mode)
                                     && ApplianceClimate.ProgramOf(mode) is { } program:
                return PutProgram(snapshot, "active", program, null);
            case "climate.targetTemperature" when value.NumberValue is { } celsius
                                                  && snapshot.Options.TryGetValue(ApplianceKeys.AirSetpoint, out var setpoint):
                return SetOption(snapshot, ApplianceKeys.AirSetpoint, Within(setpoint, celsius));
            case "climate.fanMode" when value.TokenValue == ClimateFanModeTokens.Auto:
                return SetOption(snapshot, ApplianceKeys.AirFanMode, ApplianceKeys.AirFanAutomatic);
            default:
                throw Refuse($"{Named(snapshot)} does not take {value.Key} with this value.");
        }
    }

    private static List<ApplianceRequest> Light(ApplianceSnapshot snapshot, LightKind light, DeviceCommand command)
    {
        bool? on = null;
        double? brightness = null;
        ColorValue? color = null;
        foreach (var value in command.Values)
        {
            switch (value.Key)
            {
                case "light.isOn" when value.BoolValue is { } wanted:
                    on = wanted;
                    break;
                case "light.brightness" when value.NumberValue is { } percent && snapshot.Settings.ContainsKey(light.BrightnessKey):
                    brightness = Math.Round(Math.Clamp(percent, light.MinBrightness, 100));
                    break;
                case "light.color" when value.ColorValue is { } wanted && ApplianceLights.HasColor(snapshot, light):
                    color = wanted;
                    break;
                default:
                    throw Refuse($"This light of {Named(snapshot)} does not take {value.Key} with this value.");
            }
        }

        return LightRequests(snapshot, light, on, brightness, color);
    }

    private static List<ApplianceRequest> LightRequests(
        ApplianceSnapshot snapshot, LightKind light, bool? on, double? brightness, ColorValue? color)
    {
        if (on is false)
        {
            return brightness is null && color is null
                ? [SetSetting(snapshot, light.PowerKey, false)]
                : throw Refuse("A light is switched off on its own, without a brightness or a colour.");
        }

        var requests = new List<ApplianceRequest>();
        if (on is true || snapshot.Settings[light.PowerKey].Flag is not true)
        {
            requests.Add(SetSetting(snapshot, light.PowerKey, true));
        }

        if ((color ?? (brightness is null ? null : ApplianceLights.Color(snapshot, light))) is { } shade)
        {
            requests.Add(SetSetting(snapshot, ApplianceLights.ColorKey, ApplianceLights.CustomColor));
            requests.Add(SetSetting(snapshot, ApplianceLights.CustomColorKey, ApplianceLights.Hex(shade, brightness)));
        }
        else if (brightness is { } level)
        {
            requests.Add(SetSetting(snapshot, light.BrightnessKey, level));
        }

        return requests;
    }

    private static string Program(ApplianceSnapshot snapshot, JsonElement payload)
        => HomeConnectJson.Member(payload, "program").Text() is { Length: > 0 } program
            ? Program(snapshot, program)
            : throw Refuse("""The payload needs a "program".""");

    private static string Program(ApplianceSnapshot snapshot, string program)
    {
        var tokens = ApplianceProjection.ModeTokens(snapshot);
        return tokens.TryGetValue(program, out var key)
            ? key
            : ApplianceKeys.IsKey(program) && program.Contains(".Program.", StringComparison.Ordinal)
                ? program
                : throw Refuse($"{Named(snapshot)} has no programme '{Quoted(program)}'.");
    }

    private static JsonArray? Options(JsonElement payload)
    {
        if (HomeConnectJson.Member(payload, "options") is not { } options)
        {
            return null;
        }

        if (options.ValueKind != JsonValueKind.Array)
        {
            throw Refuse("""The "options" must be a list of objects with "key" and "value".""");
        }

        var list = new JsonArray();
        foreach (var option in options.EnumerateArray())
        {
            list.Add((JsonNode)new JsonObject { ["key"] = Key(option, ".Option."), ["value"] = Value(option) });
        }

        return list;
    }

    private static string Key(JsonElement payload, string kind)
        => HomeConnectJson.Member(payload, "key").Text() is { } key && ApplianceKeys.IsKey(key) && key.Contains(kind, StringComparison.Ordinal)
            ? key
            : throw Refuse($"""The payload needs a "key" of Home Connect that contains "{kind}".""");

    private static JsonValue Value(JsonElement payload)
        => HomeConnectJson.Member(payload, "value") is
        {
            ValueKind: JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False,
        } value
            ? JsonValue.Create(value)!
            : throw Refuse("""The payload needs a "value": a text, a number, true or false.""");

    private static ApplianceRequest StartProgram(ApplianceSnapshot snapshot, string program, JsonArray? options)
    {
        if (snapshot.Status.GetValueOrDefault(ApplianceKeys.RemoteControlActive)?.Flag is false)
        {
            throw Refuse($"Remote control is off on {Named(snapshot)}. Turn it on at the appliance.");
        }

        if (snapshot.Status.GetValueOrDefault(ApplianceKeys.RemoteStartAllowed)?.Flag is false)
        {
            throw Refuse($"Remote start is not allowed on {Named(snapshot)}. Allow it at the appliance; it usually lasts 24 hours.");
        }

        if (snapshot.Programs.FirstOrDefault(entry => entry.Key == program) is { CanStart: false })
        {
            throw Refuse($"{Named(snapshot)} does not let this programme be started now.");
        }

        return PutProgram(snapshot, "active", program, options);
    }

    private static ApplianceRequest SelectProgram(ApplianceSnapshot snapshot, string program, JsonArray? options)
        => snapshot.Programs.FirstOrDefault(entry => entry.Key == program) is { CanSelect: false }
            ? throw Refuse($"{Named(snapshot)} does not let this programme be selected in advance. Send it together with the start.")
            : PutProgram(RequireKnownProgram(snapshot), "selected", program, options);

    private static ApplianceRequest PutProgram(ApplianceSnapshot snapshot, string which, string program, JsonArray? options)
    {
        var data = new JsonObject { ["key"] = program };
        if (options is not null)
        {
            data["options"] = options;
        }

        return new ApplianceRequest(HttpMethod.Put, HomeConnectRoute.Of(snapshot.Info.Id, $"/programs/{which}"), data);
    }

    private static ApplianceRequest SetOption(ApplianceSnapshot snapshot, string key, JsonNode value)
        => Put(snapshot, $"/programs/{(RequireKnownProgram(snapshot).ActiveProgram is null ? "selected" : "active")}/options/", key, value);

    private static ApplianceRequest SetSetting(ApplianceSnapshot snapshot, string key, JsonNode value)
        => Put(snapshot, "/settings/", key, value);

    private static ApplianceRequest RunCommand(ApplianceSnapshot snapshot, string key)
        => snapshot.Commands.Contains(key)
            ? Put(snapshot, "/commands/", key, true)
            : throw Refuse($"{Named(snapshot)} does not offer the command {Quoted(key)} now.");

    private static ApplianceRequest Put(ApplianceSnapshot snapshot, string path, string key, JsonNode value)
        => new(HttpMethod.Put, HomeConnectRoute.Of(snapshot.Info.Id, path + key), new JsonObject { ["key"] = key, ["value"] = value });

    private static ApplianceSnapshot RequireKnownProgram(ApplianceSnapshot snapshot)
        => snapshot.ProgramIsKnown
            ? snapshot
            : throw Refuse(
                $"{Named(snapshot)} still has to be read, so it is not known which programme is running. Try again later.");

    private static void RequireOnline(ApplianceSnapshot snapshot)
    {
        if (!snapshot.Online)
        {
            throw Refuse($"{Named(snapshot)} is not connected to Home Connect.");
        }
    }

    private static string Named(ApplianceSnapshot snapshot) => Quoted(snapshot.Info.Name);

    public static string Quoted(string text) => RefusalText.Clean(text, LongestQuote);

    private static InvalidOperationException Refuse(string reason) => new($"{reason} {NothingSent}");
}
