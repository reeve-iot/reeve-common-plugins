using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Reeve.PluginAuthoring.Values;

namespace Reeve.Plugins.HaMqttDiscovery;

public sealed partial class HaDeviceRegistry
{
    private sealed class ComponentRouteBuilder(
        HaDeviceRegistry registry,
        HaComponentConfig c,
        string deviceSourceId,
        string compKey,
        List<string> refusedTemplates,
        IReadOnlyDictionary<HaComponentConfig, string> readingKeys,
        List<string>? refusedTopics,
        List<string> newTopics)
    {
        public void Build()
        {
            RegisterAvailability();

            switch (c.ComponentType)
            {
                case "light" when c.IsJsonSchemaLight:
                    RegisterJsonLight();
                    break;

                case "light":
                    RegisterLight();
                    break;

                case "switch":
                    RegisterSwitch();
                    break;

                case "sensor":
                    RegisterStateTopic(c.StateTopic, ReadingKey());
                    break;

                case "binary_sensor":
                    RegisterStateTopic(c.StateTopic, ReadingKey(), binary: new HaBinaryPayloads(c.PayloadOn ?? "ON", c.PayloadOff ?? "OFF"));
                    break;

                case "climate":
                    RegisterClimate();
                    break;

                case "cover":
                    RegisterCover();
                    break;

                case "lock":
                    RegisterStateTopic(c.StateTopic, "lock_state");
                    RegisterCommand("lock_state", c.CommandTopic, CommandTemplateKey, c.PayloadLock ?? "LOCK", c.PayloadUnlock ?? "UNLOCK");
                    break;

                case "fan":
                    RegisterFan();
                    break;

                case "valve":
                    RegisterValve();
                    break;

                case "humidifier":
                    RegisterHumidifier();
                    break;

                case "water_heater":
                    RegisterWaterHeater();
                    break;

                case "vacuum":
                    RegisterVacuum();
                    break;

                case "alarm_control_panel":
                    RegisterStateTopic(c.StateTopic, StateValueKey, tokens: HaMqttCanonicalMaps.AlarmState);
                    break;

                default:
                    RegisterGeneric();
                    break;
            }
        }

        private void RegisterJsonLight()
        {
            RegisterStateTopic(c.StateTopic, null, templateKey: null, read: HaStateRead.JsonLight);
            RegisterCommand(HaMqttCommandTranslator.JsonLightCommandKey, c.CommandTopic, null,
                jsonLight: new HaJsonLightCommand(HaDeviceMapper.JsonLightColorFormat(c), c.ColorTempKelvin));
        }

        private void RegisterLight()
        {
            if (c.Template("state_value_template") is null)
                RegisterStateTopic(c.StateTopic, null, templateKey: null, read: HaStateRead.MergeJson);
            else
                RegisterStateTopic(c.StateTopic, StateValueKey, "state_value_template");
            RegisterStateTopic(c.BrightnessStateTopic, "brightness", "brightness_value_template");
            RegisterStateTopic(c.ColorTempStateTopic, "color_temp", "color_temp_value_template");
            RegisterStateTopic(c.ColorStateTopic, null, ColorTemplateKey(c.ColorStateFormat), HaStateRead.Color, c.ColorStateFormat);
            RegisterStateTopic(c.EffectStateTopic, "effect", "effect_value_template");
            RegisterCommand(StateValueKey, c.CommandTopic, null, c.PayloadOn ?? "ON", c.PayloadOff ?? "OFF");
            RegisterCommand("brightness", c.BrightnessCommandTopic, "brightness_command_template");
            RegisterCommand("color_temp", c.ColorTempCommandTopic, "color_temp_command_template");
            RegisterCommand("color", c.ColorCommandTopic, ColorCommandTemplateKey(c.ColorCommandFormat), colorFormat: c.ColorCommandFormat);
            RegisterCommand("effect", c.EffectCommandTopic, "effect_command_template");
        }

        private void RegisterSwitch()
        {
            if (!registry._channelNumbers.TryGet(deviceSourceId, ChannelIdentity(c), out var number)) return;
            var stateKey = number == 1 ? StateValueKey : $"state_l{number}";
            RegisterStateTopic(c.StateTopic, stateKey);
            RegisterCommand(stateKey, c.CommandTopic, CommandTemplateKey, c.PayloadOn ?? "ON", c.PayloadOff ?? "OFF");
        }

        private void RegisterClimate()
        {
            RegisterStateTopic(c.StateTopic, "system_mode");
            RegisterStateTopic(c.CurrentTemperatureTopic, "current_temperature", "current_temperature_template");
            RegisterStateTopic(c.TemperatureStateTopic, "temperature", "temperature_state_template");
            RegisterStateTopic(c.TemperatureLowStateTopic, "temperature_low", "temperature_low_state_template");
            RegisterStateTopic(c.TemperatureHighStateTopic, "temperature_high", "temperature_high_state_template");
            RegisterStateTopic(c.ModeStateTopic, "system_mode", "mode_state_template");
            RegisterStateTopic(c.FanModeStateTopic, "fan_mode", "fan_mode_state_template");
            RegisterCommand("system_mode", c.ModeCommandTopic, "mode_command_template", payloads: HaMqttCanonicalMaps.AutoModePayload(c.Modes));
            var setpoint = Setpoint();
            RegisterCommand("temperature", c.TemperatureCommandTopic, "temperature_command_template", fahrenheit: setpoint);
            RegisterCommand("temperature_low", c.TemperatureLowCommandTopic, "temperature_low_command_template", fahrenheit: setpoint);
            RegisterCommand("temperature_high", c.TemperatureHighCommandTopic, "temperature_high_command_template", fahrenheit: setpoint);
            RegisterCommand("fan_mode", c.FanModeCommandTopic, "fan_mode_command_template");
        }

        private void RegisterCover()
        {
            RegisterStateTopic(c.StateTopic, StateValueKey);
            RegisterStateTopic(c.PositionTopic, "position", "position_template");
            RegisterCommand(StateValueKey, c.CommandTopic, null, c.PayloadOpen ?? "OPEN", c.PayloadClose ?? "CLOSE", c.PayloadStop ?? "STOP");
            RegisterCommand("position", c.SetPositionTopic, "set_position_template");
        }

        private void RegisterFan()
        {
            RegisterStateTopic(c.StateTopic, StateValueKey, "state_value_template");
            RegisterStateTopic(c.PresetModeStateTopic, "preset_mode", "preset_mode_value_template");
            var speed = HaPercentScale.OfSpeedRange(c.SpeedRangeMin, c.SpeedRangeMax);
            RegisterStateTopic(c.PercentageStateTopic, "fan_speed", "percentage_value_template", HaStateRead.Percent, scale: speed);
            RegisterCommand(StateValueKey, c.CommandTopic, CommandTemplateKey, c.PayloadOn ?? "ON", c.PayloadOff ?? "OFF");
            RegisterCommand("preset_mode", c.PresetModeCommandTopic, "preset_mode_command_template");
            RegisterCommand("fan_speed", c.PercentageCommandTopic, "percentage_command_template", scale: speed);
        }

        private void RegisterValve()
        {
            var scale = c.ReportsPosition ? HaPercentScale.Of(c.PositionClosed ?? 0, c.PositionOpen ?? 100) : null;
            RegisterStateTopic(c.StateTopic, "is_open", read: HaStateRead.Valve,
                binary: new HaBinaryPayloads(c.StateOpen ?? "open", c.StateClosed ?? "closed"), scale: scale);
            if (scale is null)
            {
                RegisterCommand("is_open", c.CommandTopic, CommandTemplateKey, c.PayloadOpen ?? "OPEN", c.PayloadClose ?? "CLOSE");
                return;
            }

            RegisterCommand("is_open", c.CommandTopic, CommandTemplateKey,
                scale.Full.ToString(CultureInfo.InvariantCulture), scale.Zero.ToString(CultureInfo.InvariantCulture));
            RegisterCommand("position", c.CommandTopic, CommandTemplateKey, scale: scale);
        }

        private void RegisterHumidifier()
        {
            var payloadOn = c.PayloadOn ?? "ON";
            var payloadOff = c.PayloadOff ?? "OFF";
            RegisterStateTopic(c.StateTopic, StateValueKey, "state_value_template", binary: new HaBinaryPayloads(payloadOn, payloadOff));
            RegisterStateTopic(c.CurrentHumidityTopic, "current_humidity", "current_humidity_template");
            RegisterStateTopic(c.TargetHumidityStateTopic, "target_humidity", "target_humidity_state_template");
            RegisterStateTopic(c.ModeStateTopic, "mode", "mode_state_template");
            RegisterCommand(StateValueKey, c.CommandTopic, CommandTemplateKey, payloadOn, payloadOff);
            RegisterCommand("target_humidity", c.TargetHumidityCommandTopic, "target_humidity_command_template");
            RegisterCommand("mode", c.ModeCommandTopic, "mode_command_template");
        }

        private void RegisterWaterHeater()
        {
            RegisterStateTopic(c.CurrentTemperatureTopic, "current_temperature", "current_temperature_template");
            RegisterStateTopic(c.TemperatureStateTopic, "temperature", "temperature_state_template");
            RegisterStateTopic(c.ModeStateTopic, "mode", "mode_state_template");
            RegisterCommand("power", c.PowerCommandTopic, "power_command_template", c.PayloadOn ?? "ON", c.PayloadOff ?? "OFF");
            RegisterCommand("temperature", c.TemperatureCommandTopic, "temperature_command_template", fahrenheit: Setpoint());
            RegisterCommand("mode", c.ModeCommandTopic, "mode_command_template");
        }

        private void RegisterVacuum()
        {
            RegisterStateTopic(c.StateTopic, null, templateKey: null, read: HaStateRead.MergeJson);
            RegisterCommand("command", c.CommandTopic, null, payloads: HaDeviceMapper.VacuumCommands(c));
            RegisterCommand("fan_speed", c.SetFanSpeedTopic, null);
        }

        private HaFahrenheitSetpoint? Setpoint() =>
            c.IsFahrenheit ? new HaFahrenheitSetpoint(c.TempStep is > 0 ? c.TempStep.Value : 1) : null;

        private void RegisterGeneric()
        {
            var stateKey = HaDeviceMapper.GetStateKey(c);
            RegisterStateTopic(c.StateTopic, stateKey);
            var isSiren = c.ComponentType == "siren";
            RegisterCommand(stateKey, c.CommandTopic, CommandTemplateKey,
                isSiren ? c.PayloadOn ?? "ON" : null, isSiren ? c.PayloadOff ?? "OFF" : null);
        }

        private void TrackTopic(string topic) =>
            registry._componentTopics.AddOrUpdate(compKey, ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, topic), (_, set) => set.Add(topic));

        private bool IsAdmitted<T>(System.Collections.Concurrent.ConcurrentDictionary<string, T> topicMap, string topic)
        {
            if (!IsSubscribableTopic(topic, registry._discoveryTopicPrefix)
                || (!topicMap.ContainsKey(topic) && registry.TopicsSubscribed >= MaxTopics))
            {
                refusedTopics?.Add(topic);
                return false;
            }

            return true;
        }

        private bool TryParseTemplate(string? templateText, string description, out HaValueTemplate? template)
        {
            template = null;
            if (templateText is { } text && !HaValueTemplate.TryParse(text, out template))
            {
                refusedTemplates.Add($"{description} \"{text}\"");
                return false;
            }

            return true;
        }

        private void RegisterStateTopic(
            string? topic, string? stateKey, string? templateKey = "value_template", HaStateRead read = HaStateRead.Value,
            HaColorFormat colorFormat = HaColorFormat.None, HaBinaryPayloads? binary = null, HaPercentScale? scale = null, ValueMap<string>? tokens = null)
        {
            if (string.IsNullOrWhiteSpace(topic)) return;
            if (!IsAdmitted(registry._stateTopicMap, topic)) return;

            var templateText = templateKey is null ? null
                : c.Template(templateKey) ?? (c.ComponentType is "climate" or "water_heater" ? c.Template("value_template") : null);
            if (!TryParseTemplate(templateText, templateKey!, out var template)) return;

            var entry = new StateSubscriptionEntry(deviceSourceId, stateKey, read, compKey, template, colorFormat, c.ColorTempKelvin, binary, scale, tokens);
            var isNew = new StrongBox<bool>();
            registry._stateTopicMap.AddOrUpdate(
                topic,
                _ =>
                {
                    isNew.Value = true;
                    return [entry];
                },
                (_, existing) =>
                {
                    isNew.Value = false;
                    return existing.Add(entry);
                });
            if (isNew.Value) newTopics.Add(topic);
            TrackTopic(topic);
        }

        private void RegisterAvailability()
        {
            foreach (var source in c.Availability)
            {
                if (!IsAdmitted(registry._availabilityTopicMap, source.Topic)
                    || !TryParseTemplate(source.Template, "availability value_template", out var template))
                    continue;
                if (registry.AddAvailabilitySubscriber(
                        source.Topic, new AvailabilitySubscriber(deviceSourceId, compKey, source, template, c.AvailabilityMode)))
                    newTopics.Add(source.Topic);
                TrackTopic(source.Topic);
            }
        }

        private void RegisterCommand(string commandKey, string? commandTopic, string? templateKey, string? payloadOn = null, string? payloadOff = null, string? payloadStop = null, HaJsonLightCommand? jsonLight = null, HaColorFormat colorFormat = HaColorFormat.None, HaFahrenheitSetpoint? fahrenheit = null, HaPercentScale? scale = null, IReadOnlyDictionary<string, string>? payloads = null)
        {
            if (string.IsNullOrWhiteSpace(commandTopic)) return;
            var routes = registry._commandRoutes.GetOrAdd(deviceSourceId, _ => new Dictionary<string, HaCommandRoute>(StringComparer.OrdinalIgnoreCase));
            var template = templateKey is null ? null : c.CommandTemplates.GetValueOrDefault(templateKey);
            var route = new HaCommandRoute(commandTopic, payloadOn, payloadOff, payloadStop, jsonLight, colorFormat, fahrenheit, template, scale, payloads);
            lock (routes)
                routes[commandKey] = route;
            registry._componentRoutes.AddOrUpdate(
                compKey,
                _ => new Dictionary<string, HaCommandRoute>(StringComparer.OrdinalIgnoreCase) { [commandKey] = route },
                (_, owned) =>
                {
                    owned[commandKey] = route;
                    return owned;
                });
        }

        private string ReadingKey()
        {
            var key = readingKeys.TryGetValue(c, out var assigned) ? assigned : HaDeviceMapper.GetStateKey(c);
            registry._readingStateKeys[compKey] = key;
            return key;
        }
    }
}
