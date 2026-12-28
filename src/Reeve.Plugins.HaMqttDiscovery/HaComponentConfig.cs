using System.Text.Json;

namespace Reeve.Plugins.HaMqttDiscovery;

public sealed class HaComponentConfig
{
    public string ComponentType { get; init; } = string.Empty;
    public string NodeId { get; init; } = string.Empty;
    public string ObjectId { get; init; } = string.Empty;

    internal bool IsTopicGivenUp { get; set; }

    internal string DiscoveryTopic
    {
        get => field ?? HaDiscoveryTopic.OfComponent(ComponentType, NodeId, ObjectId);
        set;
    }

    public string? Name { get; init; }
    public string? UniqueId { get; init; }
    public string? DeviceClass { get; init; }
    public string? UnitOfMeasurement { get; init; }

    public string? StateTopic { get; init; }
    public string? CommandTopic { get; init; }
    public IReadOnlyList<HaAvailabilityTopic> Availability { get; init; } = [];
    public HaAvailabilityMode AvailabilityMode { get; init; }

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
    public bool ReportsPosition { get; init; }

    public string? CurrentHumidityTopic { get; init; }
    public string? TargetHumidityStateTopic { get; init; }
    public string? TargetHumidityCommandTopic { get; init; }
    public double? MinHumidity { get; init; }
    public double? MaxHumidity { get; init; }

    public string? PowerCommandTopic { get; init; }

    public IReadOnlyList<string>? SupportedFeatures { get; init; }
    public IReadOnlyList<string>? FanSpeedList { get; init; }
    public string? SetFanSpeedTopic { get; init; }
    public string? PayloadStart { get; init; }
    public string? PayloadPause { get; init; }
    public string? PayloadReturnToBase { get; init; }
    public string? PayloadLocate { get; init; }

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
            return doc is null ? null : Read(componentType, nodeId, objectId, doc.RootElement, commandTopics);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static HaComponentConfig Read(string componentType, string nodeId, string objectId, JsonElement root, HaCommandTopicPolicy? commandTopics)
    {
        var device = ReadDevice(root);
        var uniqueId = ReadString(root, "unique_id");
        var (colorStateTopic, colorStateFormat) = ReadColorTopic(root, "state");
        var commands = new CommandTopicReader(root, componentType, commandTopics);
        var (colorCommandTopic, colorCommandFormat) = commands.ReadColor();
        var schema = ReadString(root, "schema");
        var (minMireds, maxMireds) = ReadMireds(root, componentType, schema);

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
            CommandTopic = commands.ReadTopic("command_topic"),
            Availability = ReadAvailability(root),
            AvailabilityMode = ReadAvailabilityMode(root),
            BrightnessStateTopic = ReadString(root, "brightness_state_topic"),
            BrightnessCommandTopic = commands.ReadTopic("brightness_command_topic"),
            BrightnessScale = ReadDouble(root, "brightness_scale"),
            ColorTempStateTopic = ReadString(root, "color_temp_state_topic"),
            ColorTempCommandTopic = commands.ReadTopic("color_temp_command_topic"),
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
            ColorTempKelvin = ReadBool(root, "color_temp_kelvin"),
            ValueTemplates = ReadTemplates(root),
            CommandTemplates = commands.Templates,
            RefusedCommandTemplates = commands.RefusedTemplates,
            RefusedCommandTopics = commands.RefusedTopics,
            CurrentTemperatureTopic = ReadString(root, "current_temperature_topic"),
            TemperatureStateTopic = ReadString(root, "temperature_state_topic"),
            TemperatureCommandTopic = commands.ReadTopic("temperature_command_topic"),
            TemperatureLowStateTopic = ReadString(root, "temperature_low_state_topic"),
            TemperatureLowCommandTopic = commands.ReadTopic("temperature_low_command_topic"),
            TemperatureHighStateTopic = ReadString(root, "temperature_high_state_topic"),
            TemperatureHighCommandTopic = commands.ReadTopic("temperature_high_command_topic"),
            ModeStateTopic = ReadString(root, "mode_state_topic"),
            ModeCommandTopic = commands.ReadTopic("mode_command_topic"),
            Modes = ReadOptionList(root, "modes"),
            MinTemp = ReadDouble(root, "min_temp"),
            MaxTemp = ReadDouble(root, "max_temp"),
            TempStep = ReadDouble(root, "temp_step"),
            TemperatureUnit = ReadString(root, "temperature_unit"),
            PositionTopic = ReadString(root, "position_topic"),
            SetPositionTopic = commands.ReadTopic("set_position_topic"),
            PayloadLock = ReadString(root, "payload_lock"),
            PayloadUnlock = ReadString(root, "payload_unlock"),
            PresetModeStateTopic = ReadString(root, "preset_mode_state_topic"),
            PresetModeCommandTopic = commands.ReadTopic("preset_mode_command_topic"),
            PresetModes = ReadOptionList(root, "preset_modes"),
            PercentageStateTopic = ReadString(root, "percentage_state_topic"),
            PercentageCommandTopic = commands.ReadTopic("percentage_command_topic"),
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
            ReportsPosition = ReadBool(root, "reports_position"),
            CurrentHumidityTopic = ReadString(root, "current_humidity_topic"),
            TargetHumidityStateTopic = ReadString(root, "target_humidity_state_topic"),
            TargetHumidityCommandTopic = commands.ReadTopic("target_humidity_command_topic"),
            MinHumidity = ReadDouble(root, "min_humidity"),
            MaxHumidity = ReadDouble(root, "max_humidity"),
            PowerCommandTopic = commands.ReadTopic("power_command_topic"),
            SupportedFeatures = ReadStringList(root, "supported_features"),
            FanSpeedList = ReadStringList(root, "fan_speed_list"),
            SetFanSpeedTopic = commands.ReadTopic("set_fan_speed_topic"),
            PayloadStart = ReadString(root, "payload_start"),
            PayloadPause = ReadString(root, "payload_pause"),
            PayloadReturnToBase = ReadString(root, "payload_return_to_base"),
            PayloadLocate = ReadString(root, "payload_locate"),
            MinValue = ReadDouble(root, "min"),
            MaxValue = ReadDouble(root, "max"),
            Step = ReadDouble(root, "step"),
            Options = ReadOptionList(root, "options"),
            EffectStateTopic = ReadString(root, "effect_state_topic"),
            EffectCommandTopic = commands.ReadTopic("effect_command_topic"),
            EffectList = ReadOptionList(root, "effect_list"),
            FanModeStateTopic = ReadString(root, "fan_mode_state_topic"),
            FanModeCommandTopic = commands.ReadTopic("fan_mode_command_topic"),
            FanModes = ReadOptionList(root, "fan_modes"),
            StateClass = ReadString(root, "state_class"),
            DeviceSourceId = device.SourceId ?? uniqueId ?? $"{componentType}_{(string.IsNullOrWhiteSpace(nodeId) ? objectId : $"{nodeId}_{objectId}")}",
            DeviceName = device.Name,
            DeviceModel = device.Model,
            DeviceManufacturer = device.Manufacturer,
        };
    }

    private sealed record DeviceIdentity(string? SourceId, string? Name, string? Model, string? Manufacturer);

    private static DeviceIdentity ReadDevice(JsonElement root)
    {
        if (!root.TryGetProperty("device", out var device) || device.ValueKind != JsonValueKind.Object)
            return new DeviceIdentity(null, null, null, null);
        return new DeviceIdentity(ReadIdentifiers(device) ?? ReadConnections(device),
            ReadString(device, "name"), ReadString(device, "model"), ReadString(device, "manufacturer"));
    }

    private static string? ReadIdentifiers(JsonElement device)
    {
        if (!device.TryGetProperty("identifiers", out var identifiers))
            return null;
        if (identifiers.ValueKind == JsonValueKind.String)
            return identifiers.GetString();
        if (identifiers.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var id in identifiers.EnumerateArray())
        {
            if (id.ValueKind == JsonValueKind.Array)
            {
                var parts = IdentityParts(id);
                return parts.Length >= 2 ? $"{parts[0]}_{parts[1]}" : parts.FirstOrDefault();
            }
            if (id.ValueKind == JsonValueKind.String)
                return id.GetString();
        }
        return null;
    }

    private static string? ReadConnections(JsonElement device)
    {
        if (!device.TryGetProperty("connections", out var connections) || connections.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var connection in connections.EnumerateArray())
        {
            if (connection.ValueKind != JsonValueKind.Array)
                continue;
            var parts = IdentityParts(connection);
            if (parts.Length >= 2)
                return $"{parts[0]}_{parts[1]}";
        }
        return null;
    }

    private static string[] IdentityParts(JsonElement pair) =>
        pair.EnumerateArray()
            .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.ToString())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray();

    private static (double? Min, double? Max) ReadMireds(JsonElement root, string componentType, string? schema)
    {
        var minMireds = ReadDouble(root, "min_mireds");
        var maxMireds = ReadDouble(root, "max_mireds");
        if (minMireds == null && (ReadDouble(root, "max_color_temp_kelvin") ?? ReadDouble(root, "max_kelvin")) is { } maxK)
            minMireds = Math.Round(1_000_000.0 / maxK);
        if (maxMireds == null && (ReadDouble(root, "min_color_temp_kelvin") ?? ReadDouble(root, "min_kelvin")) is { } minK)
            maxMireds = Math.Round(1_000_000.0 / minK);
        if (componentType == "light" && string.Equals(schema, "json", StringComparison.OrdinalIgnoreCase))
        {
            minMireds ??= Math.Round(1_000_000.0 / DefaultJsonLightMaxKelvin);
            maxMireds ??= Math.Round(1_000_000.0 / DefaultJsonLightMinKelvin);
        }
        return (minMireds, maxMireds);
    }

    private sealed class CommandTopicReader(JsonElement root, string componentType, HaCommandTopicPolicy? policy)
    {
        public Dictionary<string, HaCommandTemplate> Templates { get; } = new(StringComparer.Ordinal);

        public List<string> RefusedTemplates { get; } = [];

        public List<HaRefusedCommandTopic> RefusedTopics { get; } = [];

        public string? ReadTopic(string topicKey)
        {
            var topic = ReadString(root, topicKey);
            if (topic is not null && policy is not null && !policy.IsAllowed(topic, out var reason))
            {
                RefusedTopics.Add(new HaRefusedCommandTopic(topicKey, topic, reason));
                return null;
            }
            if (topic is null || CommandTemplateKey(componentType, topicKey) is not { } templateKey
                || ReadString(root, templateKey) is not { } text)
                return topic;
            if (HaCommandTemplate.TryParse(text, TemplateVariables(componentType, templateKey), out var template))
            {
                Templates[templateKey] = template!;
                return topic;
            }
            RefusedTemplates.Add($"{templateKey} \"{text}\"");
            return null;
        }

        public (string? Topic, HaColorFormat Format) ReadColor()
        {
            var (topic, format) = ReadColorTopic(root, "command");
            if (topic is null)
                return (topic, format);
            topic = null;
            foreach (var (prefix, candidate) in ColorTopicFormats)
            {
                var key = $"{prefix}_command_topic";
                if (ReadString(root, key) is null)
                    continue;
                var refusedBefore = RefusedTopics.Count;
                topic = ReadTopic(key);
                if (topic is not null)
                    format = candidate;
                if (topic is not null || RefusedTopics.Count == refusedBefore)
                    break;
            }
            return (topic, format);
        }

        private static string? CommandTemplateKey(string componentType, string topicKey) => topicKey switch
        {
            "command_topic" when componentType is "light" or "cover" or "vacuum" or "alarm_control_panel" => null,
            "command_topic" => "command_template",
            "set_position_topic" => "set_position_template",
            _ when topicKey.EndsWith("_command_topic", StringComparison.Ordinal) => $"{topicKey[..^"_topic".Length]}_template",
            _ => null,
        };

        private static IReadOnlyCollection<string> TemplateVariables(string componentType, string templateKey) =>
            templateKey == "set_position_template" ? PositionTemplateVariables
            : componentType == "lock" ? LockTemplateVariables
            : ValueTemplateVariables;

        private static readonly string[] ValueTemplateVariables = ["value"];

        private static readonly string[] PositionTemplateVariables = ["value", "position"];

        private static readonly string[] LockTemplateVariables = ["value", HaCommandTemplate.CodeVariable];
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyTemplates = new Dictionary<string, string>();

    private static readonly IReadOnlyDictionary<string, HaCommandTemplate> EmptyCommandTemplates = new Dictionary<string, HaCommandTemplate>();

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
        el.TryGetProperty(property, out var val)
        && (val.ValueKind == JsonValueKind.True || (val.ValueKind == JsonValueKind.Number && val.GetDouble() != 0));

    private static IReadOnlyList<HaAvailabilityTopic> ReadAvailability(JsonElement root)
    {
        if (ReadString(root, "availability_topic") is { } topic)
            return [AvailabilityOf(root, topic, "availability_template")];

        if (!root.TryGetProperty("availability", out var availability))
            return [];

        JsonElement[] entries = availability.ValueKind switch
        {
            JsonValueKind.Array => [.. availability.EnumerateArray().Take(MaxListEntries)],
            JsonValueKind.Object => [availability],
            _ => [],
        };
        return entries
            .Where(entry => entry.ValueKind == JsonValueKind.Object && !string.IsNullOrWhiteSpace(ReadString(entry, "topic")))
            .Select(entry => AvailabilityOf(entry, ReadString(entry, "topic")!, "value_template"))
            .ToList();
    }

    private static HaAvailabilityTopic AvailabilityOf(JsonElement source, string topic, string templateKey) =>
        new(topic, ReadString(source, templateKey), ReadScalar(source, "payload_available") ?? "online",
            ReadScalar(source, "payload_not_available") ?? "offline");

    private static HaAvailabilityMode ReadAvailabilityMode(JsonElement root) => ReadString(root, "availability_mode") switch
    {
        "all" => HaAvailabilityMode.All,
        "any" => HaAvailabilityMode.Any,
        _ => HaAvailabilityMode.Latest,
    };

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
