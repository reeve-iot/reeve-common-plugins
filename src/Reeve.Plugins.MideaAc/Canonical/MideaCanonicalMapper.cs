using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using Reeve.PluginAuthoring.Commands;
using Reeve.Plugins.MideaAc.Device;

namespace Reeve.Plugins.MideaAc.Canonical;

internal static class MideaCanonicalMapper
{
    public const double TargetTemperatureStep = 0.5;

    public static DiscoveredClimateDevice BuildDescriptor(
        string sourceId,
        string friendlyName,
        MideaAcCapabilities capabilities,
        MideaAcState? lastState = null)
    {
        ArgumentNullException.ThrowIfNull(capabilities);

        var modeTokens = new List<string> { ClimateModeTokens.SystemOff };
        foreach (var mode in capabilities.SupportedModes)
        {
            if (MideaCanonicalMaps.ModeTokenFor(mode) is { } token && !modeTokens.Contains(token))
            {
                modeTokens.Add(token);
            }
        }

        var fanTokens = new List<string>();
        foreach (var speed in capabilities.SupportedFanSpeeds)
        {
            if (MideaCanonicalMaps.FanTokenFor(speed) is { } token && !fanTokens.Contains(token))
            {
                fanTokens.Add(token);
            }
        }

        if (capabilities.SupportsTurbo)
        {
            fanTokens.Add(ClimateFanModeTokens.Turbo);
        }

        var swingTokens = new[] { ClimateSwingModeTokens.Off, ClimateSwingModeTokens.On };

        return new DiscoveredClimateDevice(
            SourceId: sourceId,
            FriendlyName: friendlyName,
            SourceTopic: null,

            CurrentTemperature: new DiscoveredNumericFeature(
                MideaCanonicalKeys.StateKeys.CurrentTemperature, "Current Temperature", IsControllable: false),

            TargetTemperature: new DiscoveredNumericFeature(
                MideaCanonicalKeys.StateKeys.TargetTemperature, "Target Temperature", IsControllable: true,
                MinValue: capabilities.MinTargetTemperature,
                MaxValue: capabilities.MaxTargetTemperature,
                Step: TargetTemperatureStep),

            Mode: new DiscoveredEnumFeature(
                MideaCanonicalKeys.StateKeys.Mode, "Mode", IsControllable: true, modeTokens),

            FanMode: fanTokens.Count > 0
                ? new DiscoveredEnumFeature(MideaCanonicalKeys.StateKeys.FanMode, "Fan Mode", IsControllable: true, fanTokens)
                : null,

            SwingMode: capabilities.SupportsVerticalSwing
                ? new DiscoveredEnumFeature(MideaCanonicalKeys.StateKeys.SwingMode, "Swing", IsControllable: true, swingTokens)
                : null,

            SwingHorizontalMode: capabilities.SupportsHorizontalSwing
                ? new DiscoveredEnumFeature(MideaCanonicalKeys.StateKeys.SwingHorizontalMode, "Swing (Horizontal)", IsControllable: true, swingTokens)
                : null,

            Preset: capabilities.SupportsEco
                ? new DiscoveredEnumFeature(
                    MideaCanonicalKeys.StateKeys.Preset, "Preset", IsControllable: true,
                    [ClimatePresetTokens.Manual, ClimatePresetTokens.Eco])
                : null,

            UnmappedProperties: BuildUnmappedDescriptors(capabilities, lastState));
    }

    private static List<DiscoveredUnmappedProperty> BuildUnmappedDescriptors(
        MideaAcCapabilities capabilities, MideaAcState? state)
    {
        var properties = new List<DiscoveredUnmappedProperty>
        {
            new(MideaCanonicalKeys.Vendor.OutdoorTemperature, "Outdoor Temperature", IsControllable: false,
                ValueType: "number",
                CurrentValue: state?.OutdoorTemperature?.ToString(CultureInfo.InvariantCulture),
                Unit: "°C",
                Description: "Outdoor coil sensor. The canonical model's currentTemperature is the indoor reading."),

            new(MideaCanonicalKeys.Vendor.ErrorCode, "Error Code", IsControllable: false,
                ValueType: "number",
                CurrentValue: state?.ErrorCode.ToString(CultureInfo.InvariantCulture),
                Description: "0 means no fault. Vendor-specific otherwise."),

            new(MideaCanonicalKeys.Vendor.DisplayOn, "Display", IsControllable: false,
                ValueType: "boolean",
                CurrentValue: state?.DisplayOn.ToString(),
                Description: "LED display on the indoor unit. The protocol offers only a toggle, never a set."),
        };

        if (capabilities.SupportsFreezeProtection)
        {
            properties.Add(new DiscoveredUnmappedProperty(
                MideaCanonicalKeys.Vendor.FreezeProtection, "Freeze Protection", IsControllable: false,
                ValueType: "boolean",
                CurrentValue: state?.FreezeProtection?.ToString(),
                Description: "Keeps the room above roughly 8 °C. No canonical equivalent."));
        }

        if (capabilities.SupportsTurbo)
        {
            properties.Add(new DiscoveredUnmappedProperty(
                MideaCanonicalKeys.Vendor.Turbo, "Turbo", IsControllable: false,
                ValueType: "boolean",
                CurrentValue: state?.Turbo.ToString(),
                Description: "Readable here; set it through climate.fanMode = \"turbo\"."));
        }

        return properties;
    }

    public static CanonicalDevice BuildState(
        Guid deviceId,
        string sourceId,
        string friendlyName,
        MideaAcState state,
        MideaAcCapabilities capabilities,
        bool online,
        DateTimeOffset observedAt)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(capabilities);

        var builder = CanonicalDeviceBuilder.Climate(deviceId, sourceId, friendlyName)
            .Online(online)
            .LastUpdated(observedAt);

        builder.WithMode(state.PowerOn
            ? (state.OperationMode is { } mode ? MideaCanonicalMaps.ModeTokenFor(mode) : null)
            : ClimateModeTokens.SystemOff);

        builder.WithTargetTemperatureCelsius(state.TargetTemperature);
        builder.WithCurrentTemperatureCelsius(state.IndoorTemperature);

        if (capabilities.SupportsTurbo && state.Turbo)
        {
            builder.WithFanMode(ClimateFanModeTokens.Turbo);
        }
        else if (state.FanSpeed is { } speed)
        {
            builder.WithFanMode(MideaCanonicalMaps.FanTokenFor(speed));
        }

        if (capabilities.SupportsVerticalSwing)
        {
            builder.WithSwingMode(SwingToken(state.RawSwingMode & 0x0C));
        }

        if (capabilities.SupportsHorizontalSwing)
        {
            builder.WithSwingHorizontalMode(SwingToken(state.RawSwingMode & 0x03));
        }

        if (capabilities.SupportsEco)
        {
            builder.WithPreset(state.Eco ? ClimatePresetTokens.Eco : ClimatePresetTokens.Manual);
        }

        return builder.AddUnmapped(BuildUnmappedState(capabilities, state)).Build();
    }

    private static string SwingToken(int bits) =>
        bits != 0 ? ClimateSwingModeTokens.On : ClimateSwingModeTokens.Off;

    private static List<CanonicalUnmappedProperty> BuildUnmappedState(MideaAcCapabilities capabilities, MideaAcState state)
    {
        var properties = new List<CanonicalUnmappedProperty>
        {
            new(MideaCanonicalKeys.Vendor.OutdoorTemperature, UnmappedPropertyValueType.Number,
                state.OutdoorTemperature?.ToString(CultureInfo.InvariantCulture),
                "Outdoor Temperature", Writable: false, Unit: "°C"),

            new(MideaCanonicalKeys.Vendor.ErrorCode, UnmappedPropertyValueType.Number,
                state.ErrorCode.ToString(CultureInfo.InvariantCulture),
                "Error Code", Writable: false),

            new(MideaCanonicalKeys.Vendor.DisplayOn, UnmappedPropertyValueType.Boolean,
                state.DisplayOn.ToString(), "Display", Writable: false),
        };

        if (capabilities.SupportsFreezeProtection)
        {
            properties.Add(new CanonicalUnmappedProperty(
                MideaCanonicalKeys.Vendor.FreezeProtection, UnmappedPropertyValueType.Boolean,
                state.FreezeProtection?.ToString(), "Freeze Protection", Writable: false));
        }

        if (capabilities.SupportsTurbo)
        {
            properties.Add(new CanonicalUnmappedProperty(
                MideaCanonicalKeys.Vendor.Turbo, UnmappedPropertyValueType.Boolean,
                state.Turbo.ToString(), "Turbo", Writable: false));
        }

        return properties;
    }

    public static (MideaAcSetpoint Setpoint, IReadOnlyList<string> UnhandledKeys) ApplyCommand(
        MideaAcSetpoint current,
        DeviceCommand command,
        MideaAcCapabilities capabilities,
        double? indoorTemperature = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(capabilities);

        var reader = new DeviceCommandReader(command);
        var result = current;
        var unhandled = new List<string>();

        foreach (var value in command.Values)
        {
            switch (value.Key)
            {
                case MideaCanonicalKeys.Mode when reader.GetTokenWire(MideaCanonicalKeys.Mode, MideaCanonicalMaps.ModeWire) is { } wire:
                    result = wire == "off"
                        ? result with { PowerOn = false }
                        : result with
                        {
                            PowerOn = true,
                            Mode = MideaCanonicalMaps.DeviceModeFor(value.TokenValue!) ?? result.Mode,
                        };
                    break;

                case MideaCanonicalKeys.TargetTemperature when reader.GetNumber(MideaCanonicalKeys.TargetTemperature) is { } target:
                    result = result with { TargetTemperature = target };
                    break;

                case MideaCanonicalKeys.FanMode when reader.GetToken(MideaCanonicalKeys.FanMode) is { } token:
                    result = token == ClimateFanModeTokens.Turbo
                        ? result with { Turbo = true }
                        : result with
                        {
                            FanSpeed = MideaCanonicalMaps.DeviceFanSpeedFor(token) ?? result.FanSpeed,

                            Turbo = false,
                        };
                    break;

                case MideaCanonicalKeys.SwingMode when reader.GetToken(MideaCanonicalKeys.SwingMode) is { } token:
                    result = result with { SwingMode = SetSwingBits(result.SwingMode, 0x0C, token != ClimateSwingModeTokens.Off) };
                    break;

                case MideaCanonicalKeys.SwingHorizontalMode when reader.GetToken(MideaCanonicalKeys.SwingHorizontalMode) is { } token:
                    result = result with { SwingMode = SetSwingBits(result.SwingMode, 0x03, token != ClimateSwingModeTokens.Off) };
                    break;

                case MideaCanonicalKeys.Preset when reader.GetToken(MideaCanonicalKeys.Preset) is { } token:
                    result = result with { Eco = token == ClimatePresetTokens.Eco };
                    break;

                default:
                    unhandled.Add(value.Key);
                    break;
            }
        }

        if (!result.PowerOn && !command.Values.Any(v => v.Key == MideaCanonicalKeys.Mode))
        {
            var adjustments = command.Values
                .Select(v => v.Key)
                .Where(k => k is MideaCanonicalKeys.TargetTemperature or MideaCanonicalKeys.FanMode)
                .ToList();

            if (adjustments.Count > 0)
            {
                result = PowerOnForAdjustment(result, capabilities, indoorTemperature);
            }
        }

        return (result, unhandled);
    }

    private static MideaAcSetpoint PowerOnForAdjustment(
        MideaAcSetpoint setpoint,
        MideaAcCapabilities capabilities,
        double? indoorTemperature)
    {
        const double deadband = 0.5;

        var wanted = setpoint.Mode;

        if (indoorTemperature is { } room)
        {
            if (setpoint.TargetTemperature > room + deadband)
            {
                wanted = MideaOperationMode.Heat;
            }
            else if (setpoint.TargetTemperature < room - deadband)
            {
                wanted = MideaOperationMode.Cool;
            }
        }

        if (!capabilities.SupportedModes.Contains(wanted))
        {
            wanted = setpoint.Mode;
        }

        if (!capabilities.SupportedModes.Contains(wanted))
        {
            return setpoint;
        }

        return setpoint with { PowerOn = true, Mode = wanted };
    }

    private static byte SetSwingBits(byte current, byte mask, bool on) =>
        (byte)(on ? current | mask : current & ~mask);
}
