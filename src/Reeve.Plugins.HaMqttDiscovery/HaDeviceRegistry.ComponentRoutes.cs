using System.Collections.Immutable;
using System.Runtime.CompilerServices;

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
            RegisterAvailabilityTopic(c.AvailabilityTopic);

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
            RegisterCommand("system_mode", c.ModeCommandTopic, "mode_command_template");
            var setpoint = c.IsFahrenheit ? new HaFahrenheitSetpoint(c.TempStep is > 0 ? c.TempStep.Value : 1) : null;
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
            RegisterStateTopic(c.PercentageStateTopic, "fan_speed", "percentage_value_template");
            RegisterCommand(StateValueKey, c.CommandTopic, CommandTemplateKey, c.PayloadOn ?? "ON", c.PayloadOff ?? "OFF");
            RegisterCommand("preset_mode", c.PresetModeCommandTopic, "preset_mode_command_template");
            RegisterCommand("fan_speed", c.PercentageCommandTopic, "percentage_command_template");
        }

        private void RegisterGeneric()
        {
            var stateKey = HaDeviceMapper.GetStateKey(c);
            RegisterStateTopic(c.StateTopic, stateKey);
            RegisterCommand(stateKey, c.CommandTopic, CommandTemplateKey);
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
            HaColorFormat colorFormat = HaColorFormat.None, HaBinaryPayloads? binary = null)
        {
            if (string.IsNullOrWhiteSpace(topic)) return;
            if (!IsAdmitted(registry._stateTopicMap, topic)) return;

            var templateText = templateKey is null ? null
                : c.Template(templateKey) ?? (c.ComponentType == "climate" ? c.Template("value_template") : null);
            if (!TryParseTemplate(templateText, templateKey!, out var template)) return;

            var entry = new StateSubscriptionEntry(deviceSourceId, stateKey, read, compKey, template, colorFormat, c.ColorTempKelvin, binary);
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

        private void RegisterAvailabilityTopic(string? topic)
        {
            if (string.IsNullOrWhiteSpace(topic)) return;
            if (!IsAdmitted(registry._availabilityTopicMap, topic)) return;
            if (!TryParseTemplate(c.AvailabilityTemplate, "availability value_template", out var template)) return;

            var payloadAvailable = c.PayloadAvailable ?? "online";
            var payloadNotAvailable = c.PayloadNotAvailable ?? "offline";
            var isNew = !registry._availabilityTopicMap.ContainsKey(topic);
            var deviceAdded = new StrongBox<bool>();
            registry._availabilityTopicMap.AddOrUpdate(
                topic,
                _ =>
                {
                    deviceAdded.Value = true;
                    return new AvailabilityEntry([deviceSourceId], template, payloadAvailable, payloadNotAvailable);
                },
                (_, existing) =>
                {
                    var ids = existing.DeviceSourceIds.ToList();
                    if (AddDeviceId(ids))
                        deviceAdded.Value = true;
                    return new AvailabilityEntry(ids.AsReadOnly(), template, payloadAvailable, payloadNotAvailable);
                });
            if (isNew) newTopics.Add(topic);

            if (deviceAdded.Value)
                TrackTopic(topic);
        }

        private bool AddDeviceId(List<string> ids)
        {
            if (ids.Contains(deviceSourceId, StringComparer.OrdinalIgnoreCase))
                return false;
            ids.Add(deviceSourceId);
            return true;
        }

        private void RegisterCommand(string commandKey, string? commandTopic, string? templateKey, string? payloadOn = null, string? payloadOff = null, string? payloadStop = null, HaJsonLightCommand? jsonLight = null, HaColorFormat colorFormat = HaColorFormat.None, HaFahrenheitSetpoint? fahrenheit = null)
        {
            if (string.IsNullOrWhiteSpace(commandTopic)) return;
            var routes = registry._commandRoutes.GetOrAdd(deviceSourceId, _ => new Dictionary<string, HaCommandRoute>(StringComparer.OrdinalIgnoreCase));
            var template = templateKey is null ? null : c.CommandTemplates.GetValueOrDefault(templateKey);
            var route = new HaCommandRoute(commandTopic, payloadOn, payloadOff, payloadStop, jsonLight, colorFormat, fahrenheit, template);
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
