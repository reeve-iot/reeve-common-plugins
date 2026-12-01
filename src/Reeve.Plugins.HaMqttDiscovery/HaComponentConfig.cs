using System.Text.Json;

namespace Reeve.Plugins.HaMqttDiscovery;

public sealed class HaComponentConfig
{
    public string ComponentType { get; init; } = string.Empty;
    public string NodeId { get; init; } = string.Empty;
    public string ObjectId { get; init; } = string.Empty;

    public string? Name { get; init; }
    public string? UniqueId { get; init; }
    public string? DeviceClass { get; init; }
    public string? UnitOfMeasurement { get; init; }

    public string? StateTopic { get; init; }
    public string? CommandTopic { get; init; }
    public string? AvailabilityTopic { get; init; }
    public string? AvailabilityTemplate { get; init; }
    public string? PayloadAvailable { get; init; }
    public string? PayloadNotAvailable { get; init; }

    public string? BrightnessStateTopic { get; init; }
    public string? BrightnessCommandTopic { get; init; }
    public double? BrightnessScale { get; init; }

    public string? ColorTempStateTopic { get; init; }
    public string? ColorTempCommandTopic { get; init; }
    public double? MinMireds { get; init; }
    public double? MaxMireds { get; init; }

    public string? ColorStateTopic { get; init; }
    public string? ColorCommandTopic { get; init; }
    public HaColorFormat ColorStateFormat { get; init; }
    public HaColorFormat ColorCommandFormat { get; init; }

    public string? Schema { get; init; }
    public IReadOnlyList<string>? SupportedColorModes { get; init; }
    public bool JsonBrightness { get; init; }
    public bool JsonEffect { get; init; }
    public bool ColorTempKelvin { get; init; }

    public IReadOnlyDictionary<string, string> ValueTemplates { get; init; } = EmptyTemplates;

    public IReadOnlyDictionary<string, HaCommandTemplate> CommandTemplates { get; init; } = EmptyCommandTemplates;

    public IReadOnlyList<string> RefusedCommandTemplates { get; init; } = [];

    /// <summary>Command topics the <see cref="HaCommandTopicPolicy"/> refused; each is left out, as if the config had not named it.</summary>
    public IReadOnlyList<HaRefusedCommandTopic> RefusedCommandTopics { get; init; } = [];

    public string? CurrentTemperatureTopic { get; init; }
    public string? TemperatureStateTopic { get; init; }
    public string? TemperatureCommandTopic { get; init; }
    public string? TemperatureLowStateTopic { get; init; }
    public string? TemperatureLowCommandTopic { get; init; }
    public string? TemperatureHighStateTopic { get; init; }
    public string? TemperatureHighCommandTopic { get; init; }
    public string? ModeStateTopic { get; init; }
    public string? ModeCommandTopic { get; init; }
    public IReadOnlyList<string>? Modes { get; init; }
    public double? MinTemp { get; init; }
    public double? MaxTemp { get; init; }
    public double? TempStep { get; init; }
    public string? TemperatureUnit { get; init; }

    public bool IsFahrenheit => HaTemperature.IsFahrenheit(TemperatureUnit);

    public string? PositionTopic { get; init; }
    public string? SetPositionTopic { get; init; }

    public string? PayloadLock { get; init; }
    public string? PayloadUnlock { get; init; }

    public string? PresetModeStateTopic { get; init; }
    public string? PresetModeCommandTopic { get; init; }
    public IReadOnlyList<string>? PresetModes { get; init; }
    public string? PercentageStateTopic { get; init; }
    public string? PercentageCommandTopic { get; init; }
    public double? SpeedRangeMin { get; init; }
    public double? SpeedRangeMax { get; init; }

    public string? PayloadOn { get; init; }
    public string? PayloadOff { get; init; }
    public string? StateOn { get; init; }
    public string? StateOff { get; init; }
    public string? StateOpen { get; init; }
    public string? StateClosed { get; init; }
    public string? PayloadOpen { get; init; }
    public string? PayloadClose { get; init; }
    public string? PayloadStop { get; init; }
    public double? PositionOpen { get; init; }
    public double? PositionClosed { get; init; }

    public double? MinValue { get; init; }
    public double? MaxValue { get; init; }
    public double? Step { get; init; }

    public IReadOnlyList<string>? Options { get; init; }

    public string? EffectStateTopic { get; init; }
    public string? EffectCommandTopic { get; init; }
    public IReadOnlyList<string>? EffectList { get; init; }

    public string? FanModeStateTopic { get; init; }
    public string? FanModeCommandTopic { get; init; }
    public IReadOnlyList<string>? FanModes { get; init; }

    public string? StateClass { get; init; }

    public string? DeviceSourceId { get; init; }
    public string? DeviceName { get; init; }
    public string? DeviceModel { get; init; }
    public string? DeviceManufacturer { get; init; }

    public bool IsJsonSchemaLight =>
        ComponentType == "light" && string.Equals(Schema, "json", StringComparison.OrdinalIgnoreCase);

    public string? Template(string templateKey) => ValueTemplates.GetValueOrDefault(templateKey);

    /// <summary>
    /// Reads one component config. With a <paramref name="commandTopics"/> policy, a command topic the policy refuses
    /// is dropped and listed in <see cref="RefusedCommandTopics"/>, so the feature it serves is not offered as
    /// controllable and no route is built for it.
    /// </summary>
    public static HaComponentConfig? Parse(string componentType, string nodeId, string objectId, string json, HaCommandTopicPolicy? commandTopics = null)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "null")
            return null;

        try
        {
            using var doc = HaDiscoveryPayload.Expand(json);
            if (doc is null)
                return null;
            var root = doc.RootElement;

            string? deviceSourceId = null;
            string? deviceName = null;
            string? deviceModel = null;
            string? deviceManufacturer = null;

            if (root.TryGetProperty("device", out var deviceEl) && deviceEl.ValueKind == JsonValueKind.Object)
            {
                deviceName = ReadString(deviceEl, "name");
                deviceModel = ReadString(deviceEl, "model");
                deviceManufacturer = ReadString(deviceEl, "manufacturer");

                if (deviceEl.TryGetProperty("identifiers", out var identifiers) && identifiers.ValueKind == JsonValueKind.String)
                {
                    deviceSourceId = identifiers.GetString();
                }
                else if (identifiers.ValueKind == JsonValueKind.Array)
                {
                    foreach (var id in identifiers.EnumerateArray())
                    {
                        if (id.ValueKind == JsonValueKind.Array)
                        {
                            var parts = id.EnumerateArray()
                                .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.ToString())
                                .Where(s => !string.IsNullOrWhiteSpace(s))
                                .ToArray();
                            deviceSourceId = parts.Length >= 2 ? $"{parts[0]}_{parts[1]}" : parts.FirstOrDefault();
                            break;
                        }
                        else if (id.ValueKind == JsonValueKind.String)
                        {
                            deviceSourceId = id.GetString();
                            break;
                        }
                    }
                }

                if (deviceSourceId == null && deviceEl.TryGetProperty("connections", out var connections) && connections.ValueKind == JsonValueKind.Array)
                {
                    foreach (var conn in connections.EnumerateArray())
                    {
                        if (conn.ValueKind == JsonValueKind.Array)
                        {
                            var parts = conn.EnumerateArray()
                                .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.ToString())
                                .Where(s => !string.IsNullOrWhiteSpace(s))
                                .ToArray();
                            if (parts.Length >= 2)
                            {
                                deviceSourceId = $"{parts[0]}_{parts[1]}";
                                break;
                            }
                        }
                    }
                }
            }

            var uniqueId = ReadString(root, "unique_id");
            deviceSourceId ??= uniqueId ?? $"{componentType}_{(string.IsNullOrWhiteSpace(nodeId) ? objectId : $"{nodeId}_{objectId}")}";

            var modes = ReadOptionList(root, "modes");

            var presetModes = ReadOptionList(root, "preset_modes");

            var effectList = ReadOptionList(root, "effect_list");

            var fanModes = ReadOptionList(root, "fan_modes");

            var options = ReadOptionList(root, "options");

            var availability = ReadAvailability(root);

            var (colorStateTopic, colorStateFormat) = ReadColorTopic(root, "state");
            var commandTemplates = new Dictionary<string, HaCommandTemplate>(StringComparer.Ordinal);
            var refusedCommandTemplates = new List<string>();
            var refusedCommandTopics = new List<HaRefusedCommandTopic>();
            string? Command(string topicKey)
            {
                var topic = ReadString(root, topicKey);
                if (topic is not null && commandTopics is not null && !commandTopics.IsAllowed(topic, out var reason))
                {
                    refusedCommandTopics.Add(new HaRefusedCommandTopic(topicKey, topic, reason));
                    return null;
                }
                if (topic is null || CommandTemplateKey(componentType, topicKey) is not { } templateKey
                    || ReadString(root, templateKey) is not { } text)
                    return topic;
                if (HaCommandTemplate.TryParse(text, TemplateVariables(templateKey), out var template))
                {
                    commandTemplates[templateKey] = template!;
                    return topic;
                }
                refusedCommandTemplates.Add($"{templateKey} \"{text}\"");
                return null;
            }

            var (colorCommandTopic, colorCommandFormat) = ReadColorTopic(root, "command");
            if (colorCommandTopic is not null)
            {
                // The first colour format the config names is used. One whose topic the policy refuses gives way to
                // the next named one, so an allowed xy topic still serves when the hs topic is refused.
                colorCommandTopic = null;
                foreach (var (prefix, format) in ColorTopicFormats)
                {
                    var key = $"{prefix}_command_topic";
                    if (ReadString(root, key) is null)
                        continue;
                    var refusedBefore = refusedCommandTopics.Count;
                    colorCommandTopic = Command(key);
                    if (colorCommandTopic is not null)
                        colorCommandFormat = format;
                    if (colorCommandTopic is not null || refusedCommandTopics.Count == refusedBefore)
                        break;
                }
            }
            var schema = ReadString(root, "schema");
            var colorTempKelvin = ReadBool(root, "color_temp_kelvin");

            double? minMireds = ReadDouble(root, "min_mireds");
            double? maxMireds = ReadDouble(root, "max_mireds");
            if (minMireds == null && (ReadDouble(root, "max_color_temp_kelvin") ?? ReadDouble(root, "max_kelvin")) is { } maxK)
                minMireds = Math.Round(1_000_000.0 / maxK);
            if (maxMireds == null && (ReadDouble(root, "min_color_temp_kelvin") ?? ReadDouble(root, "min_kelvin")) is { } minK)
                maxMireds = Math.Round(1_000_000.0 / minK);
            if (componentType == "light" && string.Equals(schema, "json", StringComparison.OrdinalIgnoreCase))
            {
                minMireds ??= Math.Round(1_000_000.0 / DefaultJsonLightMaxKelvin);
                maxMireds ??= Math.Round(1_000_000.0 / DefaultJsonLightMinKelvin);
            }

            var minValue = ReadDouble(root, "min");
            var maxValue = ReadDouble(root, "max");
            var step = ReadDouble(root, "step");

            return new HaComponentConfig
            {
                ComponentType = componentType,
                NodeId = nodeId,
                ObjectId = objectId,
                Name = ReadString(root, "name"),
                UniqueId = uniqueId,
                DeviceClass = ReadString(root, "device_class"),
                UnitOfMeasurement = ReadString(root, "unit_of_measurement"),
                StateTopic = ReadString(root, "state_topic"),
                CommandTopic = Command("command_topic"),
                AvailabilityTopic = availability?.Topic,
                AvailabilityTemplate = availability?.Template,
                PayloadAvailable = availability?.PayloadAvailable,
                PayloadNotAvailable = availability?.PayloadNotAvailable,
                BrightnessStateTopic = ReadString(root, "brightness_state_topic"),
                BrightnessCommandTopic = Command("brightness_command_topic"),
                BrightnessScale = ReadDouble(root, "brightness_scale"),
                ColorTempStateTopic = ReadString(root, "color_temp_state_topic"),
                ColorTempCommandTopic = Command("color_temp_command_topic"),
                MinMireds = minMireds,
                MaxMireds = maxMireds,
                ColorStateTopic = colorStateTopic,
                ColorCommandTopic = colorCommandTopic,
                ColorStateFormat = colorStateFormat,
                ColorCommandFormat = colorCommandFormat,
                Schema = schema,
                SupportedColorModes = ReadStringList(root, "supported_color_modes"),
                JsonBrightness = ReadBool(root, "brightness"),
                JsonEffect = ReadBool(root, "effect"),
                ColorTempKelvin = colorTempKelvin,
                ValueTemplates = ReadTemplates(root),
                CommandTemplates = commandTemplates,
                RefusedCommandTemplates = refusedCommandTemplates,
                RefusedCommandTopics = refusedCommandTopics,
                CurrentTemperatureTopic = ReadString(root, "current_temperature_topic"),
                TemperatureStateTopic = ReadString(root, "temperature_state_topic"),
                TemperatureCommandTopic = Command("temperature_command_topic"),
                TemperatureLowStateTopic = ReadString(root, "temperature_low_state_topic"),
                TemperatureLowCommandTopic = Command("temperature_low_command_topic"),
                TemperatureHighStateTopic = ReadString(root, "temperature_high_state_topic"),
                TemperatureHighCommandTopic = Command("temperature_high_command_topic"),
                ModeStateTopic = ReadString(root, "mode_state_topic"),
                ModeCommandTopic = Command("mode_command_topic"),
                Modes = modes,
                MinTemp = ReadDouble(root, "min_temp"),
                MaxTemp = ReadDouble(root, "max_temp"),
                TempStep = ReadDouble(root, "temp_step"),
                TemperatureUnit = ReadString(root, "temperature_unit"),
                PositionTopic = ReadString(root, "position_topic"),
                SetPositionTopic = Command("set_position_topic"),
                PayloadLock = ReadString(root, "payload_lock"),
                PayloadUnlock = ReadString(root, "payload_unlock"),
                PresetModeStateTopic = ReadString(root, "preset_mode_state_topic"),
                PresetModeCommandTopic = Command("preset_mode_command_topic"),
                PresetModes = presetModes,
                PercentageStateTopic = ReadString(root, "percentage_state_topic"),
                PercentageCommandTopic = Command("percentage_command_topic"),
                SpeedRangeMin = ReadDouble(root, "speed_range_min"),
                SpeedRangeMax = ReadDouble(root, "speed_range_max"),
                PayloadOn = ReadScalar(root, "payload_on"),
                PayloadOff = ReadScalar(root, "payload_off"),
                StateOn = ReadString(root, "state_on"),
                StateOff = ReadString(root, "state_off"),
                StateOpen = ReadString(root, "state_open"),
                StateClosed = ReadString(root, "state_closed"),
                PayloadOpen = ReadString(root, "payload_open"),
                PayloadClose = ReadString(root, "payload_close"),
                PayloadStop = ReadString(root, "payload_stop"),
                PositionOpen = ReadDouble(root, "position_open"),
                PositionClosed = ReadDouble(root, "position_closed"),
                MinValue = minValue,
                MaxValue = maxValue,
                Step = step,
                Options = options,
                EffectStateTopic = ReadString(root, "effect_state_topic"),
                EffectCommandTopic = Command("effect_command_topic"),
                EffectList = effectList,
                FanModeStateTopic = ReadString(root, "fan_mode_state_topic"),
                FanModeCommandTopic = Command("fan_mode_command_topic"),
                FanModes = fanModes,
                StateClass = ReadString(root, "state_class"),
                DeviceSourceId = deviceSourceId,
                DeviceName = deviceName,
                DeviceModel = deviceModel,
                DeviceManufacturer = deviceManufacturer,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyTemplates = new Dictionary<string, string>();

    private static readonly IReadOnlyDictionary<string, HaCommandTemplate> EmptyCommandTemplates = new Dictionary<string, HaCommandTemplate>();

    private static string? CommandTemplateKey(string componentType, string topicKey) => topicKey switch
    {
        "command_topic" when componentType is "light" or "cover" => null,
        "command_topic" => "command_template",
        "set_position_topic" => "set_position_template",
        _ when topicKey.EndsWith("_command_topic", StringComparison.Ordinal) => $"{topicKey[..^"_topic".Length]}_template",
        _ => null,
    };

    private static IReadOnlyCollection<string> TemplateVariables(string templateKey) =>
        templateKey == "set_position_template" ? PositionTemplateVariables : ValueTemplateVariables;

    private static readonly string[] ValueTemplateVariables = ["value"];

    private static readonly string[] PositionTemplateVariables = ["value", "position"];

    private const double DefaultJsonLightMinKelvin = 2000;
    private const double DefaultJsonLightMaxKelvin = 6535;

    private static (string? Topic, HaColorFormat Format) ReadColorTopic(JsonElement root, string direction)
    {
        foreach (var (prefix, format) in ColorTopicFormats)
        {
            if (ReadString(root, $"{prefix}_{direction}_topic") is { } topic)
                return (topic, format);
        }
        return (null, HaColorFormat.None);
    }

    private static readonly (string Prefix, HaColorFormat Format)[] ColorTopicFormats =
        [("hs", HaColorFormat.HueSaturation), ("xy", HaColorFormat.Xy), ("rgb", HaColorFormat.Rgb)];

    private static IReadOnlyDictionary<string, string> ReadTemplates(JsonElement root)
    {
        Dictionary<string, string>? templates = null;
        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && property.Name.EndsWith("_template", StringComparison.Ordinal)
                && property.Value.GetString() is { Length: <= MaxFieldChars } text)
                (templates ??= new Dictionary<string, string>(StringComparer.Ordinal))[property.Name] = text;
        }
        return templates ?? EmptyTemplates;
    }

    /// <summary>The longest string read from a config field; a longer value is treated as absent.</summary>
    public const int MaxFieldChars = HaValueTemplate.MaxTemplateLength;

    /// <summary>The most entries read from a list field such as modes or options.</summary>
    public const int MaxListEntries = 256;

    /// <summary>The longest entry read from a list field; longer entries are skipped.</summary>
    public const int MaxListEntryChars = 256;

    private static IReadOnlyList<string>? ReadStringList(JsonElement el, string property) =>
        el.TryGetProperty(property, out var val) && val.ValueKind == JsonValueKind.Array
            ? val.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)
                .Where(v => v.Length <= MaxListEntryChars).Take(MaxListEntries).ToList()
            : null;

    private static IReadOnlyList<string>? ReadOptionList(JsonElement el, string property) =>
        el.TryGetProperty(property, out var val) && val.ValueKind == JsonValueKind.Array
            ? val.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : v.ToString())
                .Where(v => v.Length <= MaxListEntryChars).Take(MaxListEntries).ToList()
            : null;

    private static bool ReadBool(JsonElement el, string property) =>
        el.TryGetProperty(property, out var val) && val.ValueKind == JsonValueKind.True;

    private sealed record Availability(string Topic, string? Template, string? PayloadAvailable, string? PayloadNotAvailable);

    private static Availability? ReadAvailability(JsonElement root)
    {
        if (ReadString(root, "availability_topic") is { } topic)
            return new Availability(topic, ReadString(root, "availability_template"),
                ReadScalar(root, "payload_available"), ReadScalar(root, "payload_not_available"));

        if (!root.TryGetProperty("availability", out var availability))
            return null;

        var entries = availability.ValueKind switch
        {
            JsonValueKind.Array => availability.EnumerateArray().ToArray(),
            JsonValueKind.Object => [availability],
            _ => [],
        };
        return entries
            .Where(entry => entry.ValueKind == JsonValueKind.Object && ReadString(entry, "topic") is not null)
            .Select(entry => new Availability(ReadString(entry, "topic")!, ReadString(entry, "value_template"),
                ReadScalar(entry, "payload_available"), ReadScalar(entry, "payload_not_available")))
            .FirstOrDefault();
    }

    private static string? ReadScalar(JsonElement el, string property) =>
        el.TryGetProperty(property, out var val)
            ? val.ValueKind switch
            {
                JsonValueKind.String => val.GetString(),
                JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number => val.GetRawText(),
                _ => null,
            }
            : null;

    private static string? ReadString(JsonElement el, string property) =>
        el.TryGetProperty(property, out var val) && val.ValueKind == JsonValueKind.String
            && val.GetString() is { Length: <= MaxFieldChars } text
            ? text
            : null;

    private static double? ReadDouble(JsonElement el, string property) =>
        el.TryGetProperty(property, out var val) && val.TryGetDouble(out var d) ? d : null;
}

public enum HaColorFormat
{
    None,
    HueSaturation,
    Xy,
    Rgb,
}

/// <summary>A command topic a config named under <paramref name="Key"/> that the plugin will not publish to, and why.</summary>
public sealed record HaRefusedCommandTopic(string Key, string Topic, string Reason);
