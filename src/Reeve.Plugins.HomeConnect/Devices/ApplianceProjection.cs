using System.Globalization;
using System.Text;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Devices;

internal sealed record ProjectedDevice(TypedDiscoveredDevice Declared, CanonicalDevice State)
{
    public string SourceId => Declared.SourceId;

    public bool IsKnown { get; init; } = true;
}

internal static class ApplianceProjection
{
    public const string CommandKey = "appliance.command";
    public const string ModeKey = "appliance.mode";
    public const string PowerKey = "appliance.isOn";

    public const string Present = "BSH.Common.EnumType.EventPresentState.Present";

    private static readonly string[] OperationalStates =
    [
        ApplianceOperationalStateTokens.Stopped, ApplianceOperationalStateTokens.Running,
        ApplianceOperationalStateTokens.Paused, ApplianceOperationalStateTokens.Error,
    ];

    private static readonly (string Event, string Text)[] Faults =
    [
        ("Dishcare.Dishwasher.Event.ProgramBlockedSaltLack", "The programme is blocked: refill the salt"),
        ("ConsumerProducts.CoffeeMaker.Event.BeanContainerEmpty", "The bean container is empty"),
        ("ConsumerProducts.CoffeeMaker.Event.WaterTankEmpty", "The water tank is empty"),
        ("ConsumerProducts.CoffeeMaker.Event.DripTrayFull", "The drip tray is full"),
        ("ConsumerProducts.CoffeeMaker.Event.DeviceDescalingBlockage", "Blocked until it is descaled"),
        ("ConsumerProducts.CoffeeMaker.Event.DeviceCalcNCleanBlockage", "Blocked until calc'nClean has run"),
        ("ConsumerProducts.CleaningRobot.Event.RobotIsStuck", "The robot is stuck"),
        ("ConsumerProducts.CleaningRobot.Event.DockingStationNotFound", "The robot cannot find its docking station"),
        ("ConsumerProducts.CleaningRobot.Event.EmptyDustBoxAndCleanFilter", "Empty the dust box and clean the filter"),
        ("Refrigeration.FridgeFreezer.Event.DoorAlarmFreezer", "The freezer door is open"),
        ("Refrigeration.FridgeFreezer.Event.DoorAlarmRefrigerator", "The refrigerator door is open"),
        ("Refrigeration.FridgeFreezer.Event.TemperatureAlarmFreezer", "The freezer is too warm"),
    ];

    public static IReadOnlyList<ProjectedDevice> Project(ApplianceSnapshot snapshot, DateTimeOffset now)
    {
        var devices = new List<ProjectedDevice>
        {
            ApplianceClimate.Is(snapshot)
                ? new ProjectedDevice(ApplianceClimate.Declare(snapshot), ApplianceClimate.State(snapshot, now))
                : new ProjectedDevice(DeclareAppliance(snapshot), StateOfAppliance(snapshot, now)),
        };
        devices.AddRange(ApplianceDoors.Of(snapshot).Select(door => Door(snapshot, door, now)));
        devices.AddRange(ApplianceLights.Of(snapshot).Select(light => Light(snapshot, light, now)));
        return devices;
    }

    public static IReadOnlyDictionary<string, string> ModeTokens(ApplianceSnapshot snapshot)
    {
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var program in snapshot.Programs.Where(program => program.Available))
        {
            if (ApplianceKeys.ProgramToken(program.Key) is { } token && !tokens.TryAdd(token, program.Key))
            {
                tokens.TryAdd(string.Join('_', program.Key.Split('.').Select(ApplianceKeys.Token)), program.Key);
            }
        }

        return tokens;
    }

    public static string? OffValue(ApplianceSnapshot snapshot)
    {
        var limits = snapshot.Settings.GetValueOrDefault(ApplianceKeys.PowerState)?.Limits;
        if (limits is not { Writable: true } || !limits.Allowed.Contains(ApplianceKeys.PowerOn))
        {
            return null;
        }

        return limits.Allowed.Contains(ApplianceKeys.PowerOff)
            ? ApplianceKeys.PowerOff
            : limits.Allowed.Contains(ApplianceKeys.PowerStandby) ? ApplianceKeys.PowerStandby : null;
    }

    public static IReadOnlyList<string> Verbs(ApplianceSnapshot snapshot)
    {
        var verbs = new List<string>();
        var hasPrograms = ApplianceKeys.TypesWithPrograms.Contains(snapshot.Info.Type);
        if (hasPrograms && snapshot.Programs.Any(program => program.CanStart))
        {
            verbs.Add(ApplianceCommandTokens.Start);
        }

        if (snapshot.Commands.Contains(ApplianceKeys.PauseCommand))
        {
            verbs.Add(ApplianceCommandTokens.Pause);
        }

        if (snapshot.Commands.Contains(ApplianceKeys.ResumeCommand))
        {
            verbs.Add(ApplianceCommandTokens.Resume);
        }

        if (hasPrograms)
        {
            verbs.Add(ApplianceCommandTokens.Stop);
        }

        return verbs;
    }

    private static string? DeviceClass(string type) => type switch
    {
        "Dishwasher" => ApplianceDeviceClassTokens.Dishwasher,
        "Washer" or "WasherDryer" => ApplianceDeviceClassTokens.LaundryWasher,
        "Dryer" => ApplianceDeviceClassTokens.LaundryDryer,
        "Oven" => ApplianceDeviceClassTokens.Oven,
        "Microwave" => ApplianceDeviceClassTokens.MicrowaveOven,
        "Hob" or "Cooktop" => ApplianceDeviceClassTokens.Cooktop,
        "FridgeFreezer" or "Refrigerator" or "Freezer" or "WineCooler" => ApplianceDeviceClassTokens.Refrigerator,
        _ => null,
    };

    private static DiscoveredApplianceDevice DeclareAppliance(ApplianceSnapshot snapshot)
    {
        var modes = ModeTokens(snapshot).Keys.ToArray();
        var verbs = Verbs(snapshot);
        var channels = DeclareChannels(snapshot);
        return new DiscoveredApplianceDevice(
            snapshot.Info.Id, snapshot.Info.Name, SourceTopic: null,
            DeviceClass: DeviceClass(snapshot.Info.Type) is { } deviceClass
                ? new DiscoveredEnumFeature("appliance.deviceClass", "Kind", IsControllable: false, [deviceClass])
                : null,
            OperationalState: snapshot.Status.ContainsKey(ApplianceKeys.OperationState)
                ? new DiscoveredEnumFeature("appliance.operationalState", "State", IsControllable: false, OperationalStates)
                : null,
            Command: verbs.Count > 0 ? new DiscoveredEnumFeature(CommandKey, "Command", IsControllable: true, verbs) : null,
            Mode: modes.Length > 0
                ? new DiscoveredEnumFeature(ModeKey, "Programme", snapshot.Programs.Any(program => program.CanSelect || program.CanStart), modes)
                : null,
            Phase: !snapshot.Properties.Keys.Any(ApplianceKeys.IsPhase) ? null : new DiscoveredTextFeature("appliance.phase", "Phase", IsControllable: false),
            RemainingTime: ApplianceKeys.TypesWithRemainingTime.Contains(snapshot.Info.Type)
                ? new DiscoveredNumericFeature("appliance.remainingTime", "Remaining time", IsControllable: false, Unit: "s")
                : null,
            Error: new DiscoveredTextFeature("appliance.error", "Error", IsControllable: false),
            IsOn: snapshot.Settings.ContainsKey(ApplianceKeys.PowerState)
                ? new DiscoveredToggleFeature(PowerKey, "Power", OffValue(snapshot) is not null)
                : null,
            UnmappedProperties: ApplianceProperties.Declare(snapshot))
        {
            Channels = channels.Count > 0 ? channels : null,
        };
    }

    private static List<DiscoveredApplianceChannel> DeclareChannels(ApplianceSnapshot snapshot)
    {
        var channels = ApplianceTemperatures.Zones
            .Where(zone => snapshot.Settings.ContainsKey(zone.SettingKey))
            .Select(zone => new DiscoveredApplianceChannel(zone.Channel, zone.Label)
            {
                Members = [ApplianceTemperatures.Target(zone.Channel, snapshot.Settings[zone.SettingKey])],
            })
            .ToList();
        if (snapshot.Status.ContainsKey(ApplianceKeys.CavityTemperature))
        {
            channels.Add(new DiscoveredApplianceChannel(ApplianceTemperatures.CavityChannel, "Cavity")
            {
                Members = new[] { ApplianceTemperatures.CurrentMember, ApplianceTemperatures.TargetMember }
                    .Select(member => new DiscoveredChannelMember(
                        member, ApplianceTemperatures.StateKey(ApplianceTemperatures.CavityChannel, member),
                        member == ApplianceTemperatures.CurrentMember ? "Temperature" : "Target temperature", IsControllable: false))
                    .ToArray(),
            });
        }

        return channels;
    }

    private static ApplianceDevice StateOfAppliance(ApplianceSnapshot snapshot, DateTimeOffset now)
    {
        var channels = StateOfChannels(snapshot);
        return new ApplianceDevice(
            Guid.Empty, snapshot.Info.Id, snapshot.Info.Name, snapshot.Online, now,
            DeviceClass: DeviceClass(snapshot.Info.Type),
            OperationalState: snapshot.OperationState switch
            {
                "Inactive" or "Ready" or "Finished" => ApplianceOperationalStateTokens.Stopped,
                "Run" => ApplianceOperationalStateTokens.Running,
                "Pause" => ApplianceOperationalStateTokens.Paused,
                "Error" => ApplianceOperationalStateTokens.Error,
                _ => null,
            },
            Mode: snapshot.CurrentProgram is { } program
                ? ModeTokens(snapshot).FirstOrDefault(mode => mode.Value == program).Key ?? ApplianceKeys.ProgramToken(program)
                : null,
            Phase: Phase(snapshot),
            RemainingTime: ApplianceKeys.TypesWithRemainingTime.Contains(snapshot.Info.Type)
                ? (int?)snapshot.RemainingSeconds(now)
                : null,
            Error: Error(snapshot),
            IsOn: snapshot.Settings.GetValueOrDefault(ApplianceKeys.PowerState)?.Text switch
            {
                ApplianceKeys.PowerOn => true,
                ApplianceKeys.PowerOff or ApplianceKeys.PowerStandby => false,
                _ => null,
            },
            UnmappedProperties: ApplianceProperties.Read(snapshot))
        {
            Channels = channels.Count > 0 ? channels : null,
        };
    }

    private static List<ApplianceChannel> StateOfChannels(ApplianceSnapshot snapshot)
    {
        var channels = ApplianceTemperatures.Zones
            .Where(zone => snapshot.Settings.ContainsKey(zone.SettingKey))
            .Select(zone => new ApplianceChannel(zone.Channel, zone.Label)
            {
                TargetTemperature = Celsius(snapshot.Settings[zone.SettingKey]),
            })
            .ToList();
        if (snapshot.Status.GetValueOrDefault(ApplianceKeys.CavityTemperature) is { } cavity)
        {
            channels.Add(new ApplianceChannel(ApplianceTemperatures.CavityChannel, "Cavity")
            {
                CurrentTemperature = Celsius(cavity),
                TargetTemperature = Celsius(snapshot.Events.GetValueOrDefault(ApplianceKeys.OvenSetpoint)),
            });
        }

        return channels;
    }

    private static double? Celsius(ApplianceItem? item) => ApplianceTemperatures.ToCelsius(item?.Number, item?.Unit);

    private static string? Phase(ApplianceSnapshot snapshot)
        => snapshot.Events.Values
            .Where(item => ApplianceKeys.IsPhase(item.Key))
            .Select(item => item.Text).OfType<string>().Select(ApplianceKeys.Token).FirstOrDefault();

    private static string? Error(ApplianceSnapshot snapshot)
    {
        var faults = Faults.Select(fault => (fault.Text, Event: snapshot.Events.GetValueOrDefault(fault.Event)))
            .Where(fault => fault.Event?.Text == Present)
            .Select(fault => fault.Event!.InDoubtSince is { } reported
                ? string.Create(CultureInfo.InvariantCulture, $"{fault.Text} (reported {reported:yyyy-MM-dd HH:mm} UTC, may have ended)")
                : fault.Text)
            .ToList();
        if (faults.Count == 0 && snapshot.OperationState == "Error")
        {
            faults.Add("The appliance reports an error");
        }

        return faults.Count > 0 ? string.Join("; ", faults) : null;
    }

    private static ProjectedDevice Door(ApplianceSnapshot snapshot, ApplianceItem door, DateTimeOffset now)
    {
        var (id, name) = (ApplianceDoors.SourceId(snapshot, door), ApplianceDoors.Name(snapshot, door));
        return new ProjectedDevice(
            new DiscoveredSensorDevice(id, name, SourceTopic: null,
                ContactOpen: new DiscoveredToggleFeature("sensor.contactOpen", "Door", IsControllable: false)),
            new SensorDevice(Guid.Empty, id, name, snapshot.Online, now, ContactOpen: ApplianceDoors.IsOpen(door)));
    }

    private static ProjectedDevice Light(ApplianceSnapshot snapshot, LightKind light, DateTimeOffset now)
    {
        var (id, name) = (ApplianceLights.SourceId(snapshot, light), $"{snapshot.Info.Name} {light.Name}");
        var brightness = snapshot.Settings.GetValueOrDefault(light.BrightnessKey);
        return new ProjectedDevice(
            new DiscoveredLightDevice(id, name, SourceTopic: null,
                new DiscoveredToggleFeature("light.isOn", "Light", snapshot.Settings[light.PowerKey].Limits?.Writable is not false),
                Brightness: brightness is null
                    ? null
                    : new DiscoveredNumericFeature("light.brightness", "Brightness", brightness.Limits?.Writable is not false,
                        Math.Max(light.MinBrightness, brightness.Limits?.Min ?? 0), brightness.Limits?.Max ?? 100, 1, "%"),
                Color: ApplianceLights.HasColor(snapshot, light)
                    ? new DiscoveredColorFeature("red", "green", "blue", "Colour", IsControllable: true)
                    : null),
            new LightDevice(Guid.Empty, id, name, snapshot.Online, now,
                IsOn: snapshot.Settings[light.PowerKey].Flag is true,
                Brightness: ApplianceLights.Brightness(snapshot, light),
                Color: ApplianceLights.Color(snapshot, light)))
        {
            IsKnown = snapshot.Settings[light.PowerKey].Flag is not null,
        };
    }

    public static string Fingerprint(TypedDiscoveredDevice device)
    {
        var text = new StringBuilder(device.FriendlyName);
        foreach (var property in device.UnmappedProperties ?? [])
        {
            text.Append('|').Append(property.Key).Append(property.ValueType).Append(property.Unit);
        }

        switch (device)
        {
            case DiscoveredApplianceDevice appliance:
                Add(text, appliance.OperationalState, appliance.Command, appliance.Mode);
                text.Append(appliance.Phase).Append(appliance.IsOn);
                foreach (var member in (appliance.Channels ?? []).SelectMany(channel => channel.Members ?? []))
                {
                    text.Append('|').Append(member.StateKey).Append(member.IsControllable)
                        .Append(CultureInfo.InvariantCulture, $"{member.MinValue}:{member.MaxValue}:{member.Step}");
                }

                break;
            case DiscoveredClimateDevice climate:
                Add(text, climate.Mode, climate.FanMode);
                text.Append(climate.TargetTemperature);
                break;
            case DiscoveredLightDevice light:
                text.Append(light.State).Append(light.Brightness).Append(light.Color);
                break;
        }

        return text.ToString();
    }

    private static void Add(StringBuilder text, params ReadOnlySpan<DiscoveredEnumFeature?> features)
    {
        foreach (var feature in features)
        {
            text.Append('|').Append(feature?.IsControllable).AppendJoin(',', feature?.AllowedValues ?? []);
        }
    }
}
