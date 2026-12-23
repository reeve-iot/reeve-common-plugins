using System.Globalization;
using System.Text.Json.Nodes;
using Reeve.Plugins.Shared;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Commands;
using Reeve.PluginAuthoring.Units;

namespace Reeve.Plugins.HaMqttDiscovery;

public sealed record HaMqttCommand(string CommandTopic, string Payload);

public static partial class HaMqttCommandTranslator
{

    private const string LightIsOnKey = "light.isOn";
    private const string LightBrightnessKey = "light.brightness";
    private const string LightColorTemperatureKey = "light.colorTemperature";
    private const string LightColorKey = "light.color";
    private const string LightEffectKey = "light.effect";

    private const string LockStateKey = "lock.lockState";

    private const string CoverStateKey = "cover.state";
    private const string CoverPositionKey = "cover.position";

    private const string ClimateModeKey = "climate.mode";
    private const string ClimateTargetTemperatureKey = "climate.targetTemperature";
    private const string ClimateHeatingSetpointKey = "climate.heatingSetpoint";
    private const string ClimateCoolingSetpointKey = "climate.coolingSetpoint";

    private const string SwitchChannelsKey = "switch.channels";
    private const string OutletChannelsKey = "outlet.channels";

    private const string FanIsOnKey = "fan.isOn";
    private const string FanModeKey = "fan.fanMode";
    private const string FanPresetModeKey = "fan.presetMode";
    private const string FanPercentKey = "fan.percent";

    private const string StateCommandKey = "state";
    private const string BrightnessCommandKey = "brightness";
    private const string ColorTempCommandKey = "color_temp";
    private const string ColorCommandKey = "color";
    private const string EffectCommandKey = "effect";
    private const string SystemModeCommandKey = "system_mode";
    private const string TemperatureCommandKey = "temperature";
    private const string TemperatureLowCommandKey = "temperature_low";
    private const string TemperatureHighCommandKey = "temperature_high";
    private const string FanModeCommandKey = "fan_mode";
    private const string FanPresetModeCommandKey = "preset_mode";
    private const string FanSpeedCommandKey = "fan_speed";
    private const string LockStateCommandKey = "lock_state";
    private const string PositionCommandKey = "position";

    private const int DefaultHaBrightnessMax = 255;

    public const string JsonLightCommandKey = "json";

    public static IReadOnlyList<HaMqttCommand> Translate(
        DeviceCommand command,
        TypedDiscoveredDevice discovered,
        IReadOnlyDictionary<string, HaCommandRoute> routes)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(discovered);
        ArgumentNullException.ThrowIfNull(routes);

        var reader = new DeviceCommandReader(command);
        var result = new Outgoing();

        switch (command.DeviceType)
        {
            case DeviceType.Light when discovered is DiscoveredLightDevice light:
                TranslateLight(reader, light, routes, result);
                break;
            case DeviceType.Lock when discovered is DiscoveredLockDevice:
                TranslateLock(reader, routes, result);
                break;
            case DeviceType.Cover when discovered is DiscoveredCoverDevice cover:
                TranslateCover(reader, cover, routes, result);
                break;
            case DeviceType.Climate when discovered is DiscoveredClimateDevice climate:
                TranslateClimate(reader, climate, routes, result);
                break;
            case DeviceType.Fan when discovered is DiscoveredFanDevice fan:
                TranslateFan(reader, fan, routes, result);
                break;
            case DeviceType.Switch when discovered is DiscoveredSwitchDevice sw:
                TranslateSwitch(reader, sw, routes, result);
                break;
            case DeviceType.Outlet when discovered is DiscoveredOutletDevice outlet:
                TranslateOutlet(reader, outlet, routes, result);
                break;
            case DeviceType.Valve when discovered is DiscoveredValveDevice:
                TranslateValve(reader, routes, result);
                break;
            case DeviceType.Humidifier when discovered is DiscoveredHumidifierDevice:
                TranslateHumidifier(reader, routes, result);
                break;
            case DeviceType.WaterHeater when discovered is DiscoveredWaterHeaterDevice:
                TranslateWaterHeater(reader, routes, result);
                break;
            case DeviceType.Vacuum when discovered is DiscoveredVacuumDevice:
                TranslateVacuum(reader, routes, result);
                break;

            default:
                break;
        }

        if (result.Commands.Count == 0)
            throw new NotSupportedException(
                $"The {command.DeviceType} command resolves to nothing HA device '{discovered.SourceId}' can do, so nothing was published.");
        var unsent = reader.Values.Select(value => value.Key).Where(key => !result.Sent.Contains(key)).Distinct(StringComparer.Ordinal).ToList();
        if (unsent.Count > 0)
            throw new NotSupportedException(
                $"HA device '{discovered.SourceId}' cannot apply {string.Join(", ", unsent)}, so none of the {command.DeviceType} command was published.");
        return result.Commands;
    }

    private static void TranslateLight(
        DeviceCommandReader reader, DiscoveredLightDevice d, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result)
    {
        if (routes.TryGetValue(JsonLightCommandKey, out var jsonRoute) && jsonRoute.JsonLight is { } jsonLight)
        {
            TranslateJsonLight(reader, d, jsonRoute.CommandTopic, jsonLight, result);
            return;
        }

        if (reader.GetToggle(LightIsOnKey) is { } isOn && routes.TryGetValue(StateCommandKey, out var stateRoute))
        {
            result.Add(LightIsOnKey, stateRoute, isOn ? stateRoute.PayloadOnOrDefault : stateRoute.PayloadOffOrDefault);
        }

        if (routes.TryGetValue(BrightnessCommandKey, out var brightnessRoute) && BrightnessWire(reader, d) is { } value)
        {
            result.Add(LightBrightnessKey, brightnessRoute, value.ToString(CultureInfo.InvariantCulture));
        }

        if (d.ColorTemperature is { } &&
            routes.TryGetValue(ColorTempCommandKey, out var colorTempRoute) &&
            reader.GetNumberWire(LightColorTemperatureKey, UnitConverters.KelvinToMireds) is { } mireds)
        {
            result.Add(LightColorTemperatureKey, colorTempRoute, mireds.ToString(CultureInfo.InvariantCulture));
        }

        if (d.Color is { } && routes.TryGetValue(ColorCommandKey, out var colorRoute) && reader.GetColor(LightColorKey) is { } rgb)
        {
            result.Add(LightColorKey, colorRoute, ColorPayload(colorRoute.ColorFormat, rgb));
        }

        if (d.Effect is { } && routes.TryGetValue(EffectCommandKey, out var effectRoute) && reader.GetOpenEnumText(LightEffectKey) is { } effect)
        {
            result.Add(LightEffectKey, effectRoute, effect);
        }
    }

    private static int? BrightnessWire(DeviceCommandReader reader, DiscoveredLightDevice d)
    {
        if (d.Brightness is not { } brightness)
        {
            return null;
        }

        var vendorMax = (int)(brightness.MaxValue ?? DefaultHaBrightnessMax);
        if (vendorMax <= 0)
        {
            vendorMax = DefaultHaBrightnessMax;
        }

        return reader.GetNumberWire(LightBrightnessKey, p => UnitConverters.PercentToVendorBrightness(p, vendorMax));
    }

    private static string ColorPayload(HaColorFormat format, ColorValue rgb)
    {
        switch (format)
        {
            case HaColorFormat.HueSaturation:
            {
                var (hue, saturation) = ColorSpace.ToHueSaturation(rgb.Red, rgb.Green, rgb.Blue);
                return string.Create(CultureInfo.InvariantCulture, $"{hue},{saturation}");
            }
            case HaColorFormat.Xy:
            {
                var (x, y) = ColorSpace.ToXy(rgb.Red, rgb.Green, rgb.Blue);
                return string.Create(CultureInfo.InvariantCulture, $"{x},{y}");
            }
            default:
                return string.Create(CultureInfo.InvariantCulture, $"{(int)rgb.Red},{(int)rgb.Green},{(int)rgb.Blue}");
        }
    }

    private static void TranslateJsonLight(
        DeviceCommandReader reader, DiscoveredLightDevice d, string commandTopic, HaJsonLightCommand jsonLight, Outgoing result)
    {
        var payload = new JsonObject();
        var sentKeys = new List<string>();

        if (reader.GetToggle(LightIsOnKey) is { } isOn)
        {
            AddJsonField(payload, sentKeys, "state", LightIsOnKey, isOn ? "ON" : "OFF");
        }

        if (BrightnessWire(reader, d) is { } brightnessWire)
        {
            AddJsonField(payload, sentKeys, "brightness", LightBrightnessKey, brightnessWire);
        }

        if (d.ColorTemperature is { } && JsonColorTemperature(reader, jsonLight) is { } colorTempWire)
        {
            AddJsonField(payload, sentKeys, "color_temp", LightColorTemperatureKey, colorTempWire);
        }

        if (d.Color is { } && reader.GetColor(LightColorKey) is { } rgb && JsonColor(jsonLight.ColorFormat, rgb) is { } color)
        {
            AddJsonField(payload, sentKeys, "color", LightColorKey, color);
        }

        if (d.Effect is { } && reader.GetOpenEnumText(LightEffectKey) is { } effect)
        {
            AddJsonField(payload, sentKeys, "effect", LightEffectKey, effect);
        }

        if (payload.Count == 0)
            return;
        payload.TryAdd("state", "ON");
        result.Add(sentKeys, commandTopic, payload.ToJsonString());
    }

    private static int? JsonColorTemperature(DeviceCommandReader reader, HaJsonLightCommand jsonLight) =>
        jsonLight.ColorTempKelvin
            ? reader.GetNumberWire(LightColorTemperatureKey, kelvin => (int)Math.Round(kelvin, MidpointRounding.AwayFromZero))
            : reader.GetNumberWire(LightColorTemperatureKey, UnitConverters.KelvinToMireds);

    private static void AddJsonField(JsonObject payload, List<string> sentKeys, string field, string commandKey, JsonNode value)
    {
        payload[field] = value;
        sentKeys.Add(commandKey);
    }

    private static JsonObject? JsonColor(HaColorFormat format, ColorValue rgb)
    {
        switch (format)
        {
            case HaColorFormat.HueSaturation:
            {
                var (hue, saturation) = ColorSpace.ToHueSaturation(rgb.Red, rgb.Green, rgb.Blue);
                return new JsonObject { ["h"] = hue, ["s"] = saturation };
            }
            case HaColorFormat.Xy:
            {
                var (x, y) = ColorSpace.ToXy(rgb.Red, rgb.Green, rgb.Blue);
                return new JsonObject { ["x"] = x, ["y"] = y };
            }
            case HaColorFormat.Rgb:
                return new JsonObject { ["r"] = (int)rgb.Red, ["g"] = (int)rgb.Green, ["b"] = (int)rgb.Blue };
            default:
                return null;
        }
    }

    private static void TranslateSwitch(
        DeviceCommandReader reader, DiscoveredSwitchDevice d, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result)
    {
        foreach (var channel in d.Channels)
        {
            if (reader.GetToggle($"{SwitchChannelsKey}[{channel.Index}].isOn") is { } isOn &&
                routes.TryGetValue(channel.StateKey, out var route))
            {
                result.Add($"{SwitchChannelsKey}[{channel.Index}].isOn", route, isOn ? route.PayloadOnOrDefault : route.PayloadOffOrDefault);
            }
        }
    }

    private static void TranslateOutlet(
        DeviceCommandReader reader, DiscoveredOutletDevice d, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result)
    {
        foreach (var channel in d.Channels)
        {
            if (reader.GetToggle($"{OutletChannelsKey}[{channel.Index}].isOn") is { } isOn &&
                routes.TryGetValue(channel.StateKey, out var route))
            {
                result.Add($"{OutletChannelsKey}[{channel.Index}].isOn", route, isOn ? route.PayloadOnOrDefault : route.PayloadOffOrDefault);
            }
        }
    }

    private static void TranslateLock(
        DeviceCommandReader reader, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result)
    {
        if (routes.TryGetValue(LockStateCommandKey, out var route))
        {
            var wireMap = BuildLockWireMap(route);
            if (reader.GetTokenWire(LockStateKey, wireMap) is { } payload)
            {
                result.Add(LockStateKey, route, payload);
            }
        }
    }

    private static void TranslateCover(
        DeviceCommandReader reader, DiscoveredCoverDevice d, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result)
    {
        if (d.StateControl is { } stateControl && routes.TryGetValue(StateCommandKey, out var stateRoute))
        {
            var wireMap = BuildCoverWireMap(stateRoute, stateControl.AllowedValues);
            if (reader.GetTokenWire(CoverStateKey, wireMap) is { } payload)
            {
                result.Add(CoverStateKey, stateRoute, payload);
            }
        }

        if (routes.TryGetValue(PositionCommandKey, out var positionRoute) && reader.GetNumber(CoverPositionKey) is { } position)
        {
            var clamped = UnitConverters.ClampInt((int)Math.Round(position, MidpointRounding.AwayFromZero), 0, 100);
            result.Add(CoverPositionKey, positionRoute, clamped.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void TranslateClimate(
        DeviceCommandReader reader, DiscoveredClimateDevice d, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result)
    {
        if (d.Mode is { } mode && routes.TryGetValue(SystemModeCommandKey, out var modeRoute))
        {
            var wireMap = BuildClimateModeWireMap(mode.AllowedValues);
            if ((VendorPayloadOf(modeRoute, reader.GetToken(ClimateModeKey)) ?? reader.GetTokenWire(ClimateModeKey, wireMap)) is { } payload)
            {
                result.Add(ClimateModeKey, modeRoute, payload);
            }
        }

        if (routes.TryGetValue(TemperatureCommandKey, out var tempRoute) && reader.GetNumber(ClimateTargetTemperatureKey) is { } target)
        {
            result.Add(ClimateTargetTemperatureKey, tempRoute, Setpoint(tempRoute, target));
        }

        if (routes.TryGetValue(TemperatureLowCommandKey, out var lowRoute) && reader.GetNumber(ClimateHeatingSetpointKey) is { } heating)
        {
            result.Add(ClimateHeatingSetpointKey, lowRoute, Setpoint(lowRoute, heating));
        }

        if (routes.TryGetValue(TemperatureHighCommandKey, out var highRoute) && reader.GetNumber(ClimateCoolingSetpointKey) is { } cooling)
        {
            result.Add(ClimateCoolingSetpointKey, highRoute, Setpoint(highRoute, cooling));
        }
    }

    private static void TranslateFan(
        DeviceCommandReader reader, DiscoveredFanDevice d, IReadOnlyDictionary<string, HaCommandRoute> routes, Outgoing result)
    {
        if (reader.GetToggle(FanIsOnKey) is { } isOn && routes.TryGetValue(StateCommandKey, out var stateRoute))
        {
            result.Add(FanIsOnKey, stateRoute, isOn ? stateRoute.PayloadOnOrDefault : stateRoute.PayloadOffOrDefault);
        }

        if (d.FanMode is { } fanModeFeature && routes.TryGetValue(FanModeCommandKey, out var fanModeRoute))
        {
            var wireMap = BuildFanModeWireMap(fanModeFeature.AllowedValues);
            if (reader.GetTokenWire(FanModeKey, wireMap) is { } payload)
            {
                result.Add(FanModeKey, fanModeRoute, payload);
            }
        }

        if (d.PresetMode is { } && routes.TryGetValue(FanPresetModeCommandKey, out var presetModeRoute)
            && reader.GetOpenEnumText(FanPresetModeKey) is { } preset)
        {
            result.Add(FanPresetModeKey, presetModeRoute, preset);
        }

        if (d.SpeedPercent is { } && routes.TryGetValue(FanSpeedCommandKey, out var speedRoute) && speedRoute.Scale is { } speed &&
            reader.GetNumber(FanPercentKey) is { } percent)
        {
            result.Add(FanPercentKey, speedRoute, speed.FromPercent(percent).ToString(CultureInfo.InvariantCulture));
        }
    }

    private static string? VendorPayloadOf(HaCommandRoute route, string? token) =>
        token is null ? null : route.Payloads?.GetValueOrDefault(token);

    private static string Setpoint(HaCommandRoute route, double celsius)
    {
        if (route.Fahrenheit is not { } fahrenheit)
            return celsius.ToString(CultureInfo.InvariantCulture);
        var degrees = UnitConverters.CelsiusToFahrenheit(celsius);
        var stepped = Math.Round(Math.Round(degrees / fahrenheit.Step, MidpointRounding.AwayFromZero) * fahrenheit.Step, 6);
        return stepped.ToString(CultureInfo.InvariantCulture);
    }

    private sealed class Outgoing
    {
        public List<HaMqttCommand> Commands { get; } = [];

        public HashSet<string> Sent { get; } = new(StringComparer.Ordinal);

        public void Add(string key, HaCommandRoute route, string payload)
        {
            Commands.Add(new HaMqttCommand(route.CommandTopic, route.Render(payload)));
            Sent.Add(key);
        }

        public void Add(IEnumerable<string> keys, string topic, string payload)
        {
            Commands.Add(new HaMqttCommand(topic, payload));
            Sent.UnionWith(keys);
        }
    }

    private static WireMap<string> BuildLockWireMap(HaCommandRoute route) =>
        WireMap.Tokens(LockStateTokens.All)
            .Map(LockStateTokens.Locked, route.PayloadOnOrDefault)
            .Map(LockStateTokens.Unlocked, route.PayloadOffOrDefault)
            .Build();

    private static WireMap<string> BuildCoverWireMap(HaCommandRoute route, IReadOnlyCollection<string> allowedValues) =>
        WireMap.Tokens(CoverStateTokens.All)
            .Map(CoverStateTokens.Open, route.PayloadOnOrDefault)
            .Map(CoverStateTokens.Close, route.PayloadOffOrDefault)
            .Map(CoverStateTokens.Stop, ResolveCoverStopPayload(route, allowedValues))
            .Build();

    private static string ResolveCoverStopPayload(HaCommandRoute route, IReadOnlyCollection<string> allowedValues)
    {
        if (!string.IsNullOrWhiteSpace(route.PayloadStop))
        {
            return route.PayloadStop;
        }

        if (allowedValues is IReadOnlyList<string> list && list.Count > 2)
        {
            var slot2 = list[2];
            if (!string.IsNullOrWhiteSpace(slot2) &&
                !string.Equals(slot2.Trim(), CoverStateTokens.Stop, StringComparison.OrdinalIgnoreCase))
            {
                return slot2.Trim();
            }
        }

        return "STOP";
    }

    private static WireMap<string> BuildClimateModeWireMap(IReadOnlyCollection<string> allowedValues) =>
        BuildSemanticWireMap(allowedValues, ClimateModeTokens.All, ClimateModeVendorForms);

    private static WireMap<string> BuildFanModeWireMap(IReadOnlyCollection<string> allowedValues) =>
        BuildSemanticWireMap(allowedValues, FanModeTokens.All, FanModeVendorForms);

    private static WireMap<string> BuildSemanticWireMap(
        IReadOnlyCollection<string> allowedValues,
        IReadOnlyCollection<string> canonicalTokens,
        IReadOnlyDictionary<string, string> vendorForms)
    {
        var declared = new HashSet<string>(
            allowedValues.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var builder = WireMap.Tokens(canonicalTokens);

        foreach (var canonicalToken in canonicalTokens)
        {
            if (!vendorForms.TryGetValue(canonicalToken, out var wire))
            {
                continue;
            }

            if (declared.Contains(canonicalToken) || declared.Contains(wire))
            {
                builder.Map(canonicalToken, wire);
            }
        }

        return builder.Build();
    }

    private static readonly IReadOnlyDictionary<string, string> ClimateModeVendorForms =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ClimateModeTokens.SystemOff] = "off",
            [ClimateModeTokens.Heat] = "heat",
            [ClimateModeTokens.Cool] = "cool",
            [ClimateModeTokens.Auto] = "auto",
            [ClimateModeTokens.Dry] = "dry",
            [ClimateModeTokens.FanOnly] = "fan_only",
        };

    private static readonly IReadOnlyDictionary<string, string> FanModeVendorForms =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [FanModeTokens.Stopped] = "off",
            [FanModeTokens.Low] = "low",
            [FanModeTokens.Medium] = "medium",
            [FanModeTokens.High] = "high",
            [FanModeTokens.Auto] = "auto",
        };
}

public sealed record HaJsonLightCommand(HaColorFormat ColorFormat, bool ColorTempKelvin);

public sealed record HaFahrenheitSetpoint(double Step);

public sealed record HaCommandRoute(
    string CommandTopic,
    string? PayloadOn,
    string? PayloadOff,
    string? PayloadStop = null,
    HaJsonLightCommand? JsonLight = null,
    HaColorFormat ColorFormat = HaColorFormat.None,
    HaFahrenheitSetpoint? Fahrenheit = null,
    HaCommandTemplate? Template = null,
    HaPercentScale? Scale = null,
    IReadOnlyDictionary<string, string>? Payloads = null)
{
    public string Render(string payload) =>
        Template is null ? payload
        : Template.TryRender(payload, out var rendered) ? rendered
        : throw new NotSupportedException(
            $"The command template of {CommandTopic} cannot render '{payload}', so nothing was published.");

    public string PayloadOnOrDefault => PayloadOn ?? "ON";

    public string PayloadOffOrDefault => PayloadOff ?? "OFF";
}
