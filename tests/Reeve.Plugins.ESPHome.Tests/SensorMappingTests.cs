using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class SensorMappingTests
{
    private static readonly Guid DeviceId = Guid.Parse("33333333-3333-3333-3333-333333333333");


    [Theory]
    [InlineData("carbon_dioxide")]
    [InlineData("pm25")]
    [InlineData("pm1")]
    [InlineData("pm10")]
    [InlineData("volatile_organic_compounds")]
    [InlineData("aqi")]
    [InlineData("sound_pressure")]
    [InlineData("power")]
    [InlineData("voltage")]
    [InlineData("current")]
    public void MapSensor_NumericDeviceClass_YieldsExpectedDescriptorSlot(string deviceClass)
    {
        var entity = new ListEntitiesSensorResponse
        {
            ObjectId = "sensor1",
            Name = "Sensor 1",
            DeviceClass = deviceClass,
            UnitOfMeasurement = "unit"
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        discovered.Should().BeOfType<DiscoveredSensorDevice>(
            $"device_class '{deviceClass}' must produce a DiscoveredSensorDevice");
        var sensor = (DiscoveredSensorDevice)discovered!;

        switch (deviceClass)
        {
            case "carbon_dioxide":
                sensor.Co2.Should().NotBeNull("device_class 'carbon_dioxide' → Co2 slot must be populated");
                break;
            case "pm25":
                sensor.Pm25.Should().NotBeNull("device_class 'pm25' → Pm25 slot must be populated");
                break;
            case "pm1":
                sensor.Pm1.Should().NotBeNull("device_class 'pm1' → Pm1 slot must be populated");
                break;
            case "pm10":
                sensor.Pm10.Should().NotBeNull("device_class 'pm10' → Pm10 slot must be populated");
                break;
            case "volatile_organic_compounds":
                sensor.Voc.Should().NotBeNull("device_class 'volatile_organic_compounds' → Voc slot must be populated");
                break;
            case "aqi":
                sensor.AirQualityIndex.Should().NotBeNull("device_class 'aqi' → AirQualityIndex slot must be populated");
                break;
            case "sound_pressure":
                sensor.Noise.Should().NotBeNull("device_class 'sound_pressure' → Noise slot must be populated");
                break;
            case "power":
                sensor.Power.Should().NotBeNull("device_class 'power' → Power slot must be populated");
                break;
            case "voltage":
                sensor.Voltage.Should().NotBeNull("device_class 'voltage' → Voltage slot must be populated");
                break;
            case "current":
                sensor.Current.Should().NotBeNull("device_class 'current' → Current slot must be populated");
                break;
            default:
                throw new InvalidOperationException($"Unmapped device_class in test: '{deviceClass}'");
        }
    }

    [Fact]
    public void MapSensor_CarbonDioxide_StateKeyIsCarbonDioxide()
    {
        var entity = new ListEntitiesSensorResponse
        {
            ObjectId = "co2_1",
            Name = "CO2 Sensor",
            DeviceClass = "carbon_dioxide"
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered!;
        sensor.Co2.Should().NotBeNull();
        sensor.Co2!.StateKey.Should().Be("carbon_dioxide",
            "the state key must equal the device_class name so GetStateValue matches");
    }

    [Fact]
    public void ParseSensor_Co2_800_YieldsCo2_800()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/co2_1", "CO2 Sensor", SourceTopic: "node1",
            Co2: new DiscoveredNumericFeature("carbon_dioxide", "CO2", IsControllable: false));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/co2_1", friendlyName: "CO2 Sensor",
            rawPayload: """{"carbon_dioxide":800}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>("carbon_dioxide sensor maps to SensorDevice");
        var sensor = (SensorDevice)result!;
        sensor.Co2.Should().Be(800, "carbon_dioxide:800 → Co2=800");
    }

    [Fact]
    public void ParseSensor_Pm25_12_5_YieldsPm25_12_5()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/pm25_1", "PM2.5", SourceTopic: "node1",
            Pm25: new DiscoveredNumericFeature("pm25", "PM2.5", IsControllable: false));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/pm25_1", friendlyName: "PM2.5",
            rawPayload: """{"pm25":12.5}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        ((SensorDevice)result!).Pm25.Should().Be(12.5, "pm25:12.5 → Pm25=12.5");
    }

    [Fact]
    public void ParseSensor_Voc_40_YieldsVoc_40()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/voc_1", "VOC", SourceTopic: "node1",
            Voc: new DiscoveredNumericFeature("volatile_organic_compounds", "VOC", IsControllable: false));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/voc_1", friendlyName: "VOC",
            rawPayload: """{"volatile_organic_compounds":40}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        ((SensorDevice)result!).Voc.Should().Be(40, "voc payload → Voc=40");
    }

    [Fact]
    public void ParseSensor_Aqi_Power_Voltage_Current_Noise_AllPopulated()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/env1", "Multi Sensor", SourceTopic: "node1",
            AirQualityIndex: new DiscoveredNumericFeature("aqi", "AQI", IsControllable: false),
            Power: new DiscoveredNumericFeature("power", "Power", IsControllable: false),
            Voltage: new DiscoveredNumericFeature("voltage", "Voltage", IsControllable: false),
            Current: new DiscoveredNumericFeature("current", "Current", IsControllable: false),
            Noise: new DiscoveredNumericFeature("sound_pressure", "Noise", IsControllable: false));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/env1", friendlyName: "Multi Sensor",
            rawPayload: """{"aqi":35,"power":230.0,"voltage":220.5,"current":1.05,"sound_pressure":42}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.AirQualityIndex.Should().Be(35,   "aqi:35 → AirQualityIndex=35");
        sensor.Power.Should().Be(230.0,           "power:230.0 → Power=230.0");
        sensor.Voltage.Should().Be(220.5,         "voltage:220.5 → Voltage=220.5");
        sensor.Current.Should().Be(1.05,          "current:1.05 → Current=1.05");
        sensor.Noise.Should().Be(42,              "sound_pressure:42 → Noise=42");
    }

    [Fact]
    public void ParseSensor_Pm1_Pm10_AllPopulated()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/air1", "Air Quality", SourceTopic: "node1",
            Pm1: new DiscoveredNumericFeature("pm1", "PM1", IsControllable: false),
            Pm10: new DiscoveredNumericFeature("pm10", "PM10", IsControllable: false));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/air1", friendlyName: "Air Quality",
            rawPayload: """{"pm1":8,"pm10":35}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Pm1.Should().Be(8,   "pm1:8 → Pm1=8");
        sensor.Pm10.Should().Be(35, "pm10:35 → Pm10=35");
    }


    [Fact]
    public void MapSensor_Energy_DeviceClass_YieldsEnergyDescriptor()
    {
        var entity = new ListEntitiesSensorResponse
        {
            ObjectId = "energy1",
            Name = "Energy Meter",
            DeviceClass = "energy",
            UnitOfMeasurement = "kWh"
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered!;
        sensor.Energy.Should().NotBeNull("energy device_class must produce Energy descriptor");
        sensor.Energy!.Unit.Should().Be("kWh",
            "DiscoveredNumericFeature.Unit must carry the ESPHome UnitOfMeasurement so EnergyToWattHours can convert");
    }

    [Fact]
    public void ParseSensor_Energy_1_5_kWh_Yields_1500_WattHour()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/energy1", "Energy Meter", SourceTopic: "node1",
            Energy: new DiscoveredNumericFeature("energy", "Energy", IsControllable: false, Unit: "kWh"));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/energy1", friendlyName: "Energy Meter",
            rawPayload: """{"energy":1.5}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Energy.Should().Be(1500,
            "energy:1.5 kWh × 1000 = 1500 watt_hour (canonical unit)");
    }

    [Fact]
    public void ParseSensor_Voltage_3300_mV_Yields_3_point_3_Volt()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/batt1", "Battery", SourceTopic: "node1",
            Voltage: new DiscoveredNumericFeature("voltage", "Voltage", IsControllable: false, Unit: "mV"));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/batt1", friendlyName: "Battery",
            rawPayload: """{"voltage":3300}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Voltage.Should().BeApproximately(3.3, 1e-9,
            "voltage:3300 mV ÷ 1000 = 3.3 volt (canonical unit)");
    }

    [Fact]
    public void ParseSensor_Voltage_230_V_PassesThrough_Unchanged()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/mains1", "Mains", SourceTopic: "node1",
            Voltage: new DiscoveredNumericFeature("voltage", "Voltage", IsControllable: false, Unit: "V"));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/mains1", friendlyName: "Mains",
            rawPayload: """{"voltage":230}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Voltage.Should().Be(230, "voltage declared in V is already canonical");
    }

    [Fact]
    public void ParseSensor_Energy_500_Wh_PassesThrough_Unchanged()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/energy2", "Energy Meter Wh", SourceTopic: "node1",
            Energy: new DiscoveredNumericFeature("energy", "Energy", IsControllable: false, Unit: "Wh"));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/energy2", friendlyName: "Energy Meter Wh",
            rawPayload: """{"energy":500}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Energy.Should().Be(500,
            "energy:500 Wh must pass through unchanged — already in canonical unit");
    }

    [Fact]
    public void ParseSensor_Energy_0_1_kWh_Yields_100_WattHour()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/energy3", "Energy Sensor", SourceTopic: "node1",
            Energy: new DiscoveredNumericFeature("energy", "Energy", IsControllable: false, Unit: "kWh"));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/energy3", friendlyName: "Energy Sensor",
            rawPayload: """{"energy":0.1}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        ((SensorDevice)result!).Energy.Should().BeApproximately(100.0, 0.001,
            "energy:0.1 kWh × 1000 = 100 watt_hour");
    }


    [Fact]
    public void MapBinarySensor_Occupancy_YieldsOccupancyDetectedDescriptor_NotMotionDetected()
    {
        var entity = new ListEntitiesBinarySensorResponse
        {
            ObjectId = "occ1",
            Name = "Occupancy Sensor",
            DeviceClass = "occupancy"
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        discovered.Should().BeOfType<DiscoveredSensorDevice>(
            "occupancy binary sensor must produce a DiscoveredSensorDevice");
        var sensor = (DiscoveredSensorDevice)discovered!;
        sensor.OccupancyDetected.Should().NotBeNull(
            "occupancy device_class must populate OccupancyDetected descriptor");
        sensor.OccupancyDetected!.StateKey.Should().Be("state",
            "ESPHome binary sensors use 'state' as the state key");
        sensor.MotionDetected.Should().BeNull(
            "occupancy maps to OccupancyDetected, not MotionDetected");
    }

    [Fact]
    public void MapBinarySensor_Presence_YieldsPresenceDetectedDescriptor()
    {
        var entity = new ListEntitiesBinarySensorResponse
        {
            ObjectId = "pres1",
            Name = "Presence Sensor",
            DeviceClass = "presence"
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered!;
        sensor.PresenceDetected.Should().NotBeNull(
            "presence device_class → PresenceDetected descriptor");
        sensor.MotionDetected.Should().BeNull(
            "presence must NOT produce a MotionDetected descriptor");
    }

    [Fact]
    public void MapBinarySensor_Motion_YieldsMotionDetectedDescriptor()
    {
        var entity = new ListEntitiesBinarySensorResponse
        {
            ObjectId = "motion1",
            Name = "Motion Sensor",
            DeviceClass = "motion"
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered!;
        sensor.MotionDetected.Should().NotBeNull("motion → MotionDetected descriptor");
        sensor.OccupancyDetected.Should().BeNull("motion must NOT produce OccupancyDetected");
        sensor.PresenceDetected.Should().BeNull("motion must NOT produce PresenceDetected");
    }

    [Fact]
    public void MapBinarySensor_Moisture_YieldsLeakDetectedDescriptor()
    {
        var entity = new ListEntitiesBinarySensorResponse
        {
            ObjectId = "moisture1",
            Name = "Water Sensor",
            DeviceClass = "moisture"
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        ((DiscoveredSensorDevice)discovered!).LeakDetected.Should().NotBeNull(
            "moisture device_class → LeakDetected descriptor");
    }

    [Fact]
    public void MapBinarySensor_Gas_RoutesGasDetector_NotSensor()
    {
        var entity = new ListEntitiesBinarySensorResponse
        {
            ObjectId = "gas1",
            Name = "Gas Sensor",
            DeviceClass = "gas"
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        discovered.Should().BeOfType<DiscoveredGasDetectorDevice>(
            "gas device_class must route to the dedicated GasDetector type (parity with Z2M)");
        ((DiscoveredGasDetectorDevice)discovered!).GasDetected.Should().NotBeNull(
            "gas device_class → GasDetector.GasDetected slot");
        discovered.Should().NotBeOfType<DiscoveredSensorDevice>(
            "gas must NOT fall through to the fat Sensor once it maps to a GasDetector");
    }

    [Fact]
    public void MapBinarySensor_Smoke_StillRoutesSmokeCoDetector_NotGasDetector()
    {
        var entity = new ListEntitiesBinarySensorResponse
        {
            ObjectId = "smoke1",
            Name = "Smoke Sensor",
            DeviceClass = "smoke"
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        discovered.Should().BeOfType<DiscoveredSmokeCoDetectorDevice>(
            "smoke stays on the SmokeCoDetector type — the gas re-route does not swallow it");
    }

    [Fact]
    public void ParseGasDetector_StateTrue_YieldsGasDetectorDevice_GasDetectedTrue()
    {
        var discovered = new DiscoveredGasDetectorDevice(
            "node1/gas1", "Gas Sensor", SourceTopic: "node1",
            GasDetected: new DiscoveredToggleFeature("state", "Gas Detected", IsControllable: false));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/gas1", friendlyName: "Gas Sensor",
            rawPayload: """{"state":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<GasDetectorDevice>("a gas-detector node parses into GasDetectorDevice");
        ((GasDetectorDevice)result!).GasDetected.Should().Be(true, "state:true → GasDetected=true");
    }

    [Theory]
    [InlineData("door")]
    [InlineData("window")]
    [InlineData("opening")]
    [InlineData("garage_door")]
    public void MapBinarySensor_DoorWindowOpeningGarageDoor_YieldsContactOpenDescriptor(string deviceClass)
    {
        var entity = new ListEntitiesBinarySensorResponse
        {
            ObjectId = "contact1",
            Name = "Contact Sensor",
            DeviceClass = deviceClass
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        discovered.Should().BeOfType<DiscoveredSensorDevice>(
            $"device_class '{deviceClass}' must produce DiscoveredSensorDevice");
        ((DiscoveredSensorDevice)discovered!).ContactOpen.Should().NotBeNull(
            $"device_class '{deviceClass}' → ContactOpen descriptor");
    }

    [Fact]
    public void MapBinarySensor_Vibration_YieldsVibrationDetectedDescriptor()
    {
        var entity = new ListEntitiesBinarySensorResponse
        {
            ObjectId = "vib1",
            Name = "Vibration Sensor",
            DeviceClass = "vibration"
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        ((DiscoveredSensorDevice)discovered!).VibrationDetected.Should().NotBeNull(
            "vibration device_class → VibrationDetected descriptor");
    }

    [Fact]
    public void MapBinarySensor_Tamper_YieldsTamperDetectedDescriptor()
    {
        var entity = new ListEntitiesBinarySensorResponse
        {
            ObjectId = "tamper1",
            Name = "Tamper Sensor",
            DeviceClass = "tamper"
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        ((DiscoveredSensorDevice)discovered!).TamperDetected.Should().NotBeNull(
            "tamper device_class → TamperDetected descriptor");
    }

    [Fact]
    public void MapBinarySensor_UnknownDeviceClass_DoesNotFabricateMotionDetected()
    {
        var entity = new ListEntitiesBinarySensorResponse
        {
            ObjectId = "unknown1",
            Name = "Unknown Sensor",
            DeviceClass = "totally_unknown_class"
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        if (discovered is DiscoveredSensorDevice sensor)
        {
            sensor.MotionDetected.Should().BeNull(
                "an unknown binary device_class must NOT fabricate a MotionDetected capability");
        }
        else
        {
            discovered.Should().BeOfType<DiscoveredUnknownDevice>(
                "an unknown binary device_class should produce DiscoveredUnknownDevice, not invent MotionDetected");
        }
    }

    [Fact]
    public void MapBinarySensor_EmptyDeviceClass_DoesNotFabricateMotionDetected()
    {
        var entity = new ListEntitiesBinarySensorResponse
        {
            ObjectId = "empty1",
            Name = "No Class Sensor",
            DeviceClass = ""
        };

        var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

        if (discovered is DiscoveredSensorDevice sensor)
        {
            sensor.MotionDetected.Should().BeNull(
                "an empty device_class must NOT fabricate MotionDetected");
        }
    }

    [Fact]
    public void ParseSensor_Occupancy_True_YieldsOccupancyDetected_NotMotionDetected()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/occ1", "Occupancy Sensor", SourceTopic: "node1",
            OccupancyDetected: new DiscoveredToggleFeature("state", "Occupancy", IsControllable: false));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/occ1", friendlyName: "Occupancy Sensor",
            rawPayload: """{"state":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.OccupancyDetected.Should().Be(true,  "state:true → OccupancyDetected=true");
        sensor.MotionDetected.Should().BeNull(       "occupancy must NOT populate MotionDetected");
    }

    [Fact]
    public void ParseSensor_Presence_True_YieldsPresenceDetected_NotMotionDetected()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/pres1", "Presence Sensor", SourceTopic: "node1",
            PresenceDetected: new DiscoveredToggleFeature("state", "Presence", IsControllable: false));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/pres1", friendlyName: "Presence Sensor",
            rawPayload: """{"state":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.PresenceDetected.Should().Be(true, "state:true → PresenceDetected=true");
        sensor.MotionDetected.Should().BeNull(     "presence must NOT populate MotionDetected");
    }

    [Fact]
    public void ParseSensor_Motion_True_YieldsMotionDetected_NotOccupancyOrPresence()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/motion1", "Motion Sensor", SourceTopic: "node1",
            MotionDetected: new DiscoveredToggleFeature("state", "Motion", IsControllable: false));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/motion1", friendlyName: "Motion Sensor",
            rawPayload: """{"state":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.MotionDetected.Should().Be(true,      "state:true → MotionDetected=true");
        sensor.OccupancyDetected.Should().BeNull(    "motion must NOT populate OccupancyDetected");
        sensor.PresenceDetected.Should().BeNull(     "motion must NOT populate PresenceDetected");
    }

    [Fact]
    public void ParseSensor_Moisture_True_YieldsLeakDetected()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/moisture1", "Water Sensor", SourceTopic: "node1",
            LeakDetected: new DiscoveredToggleFeature("state", "Leak", IsControllable: false));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/moisture1", friendlyName: "Water Sensor",
            rawPayload: """{"state":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        ((SensorDevice)result!).LeakDetected.Should().Be(true, "moisture → LeakDetected=true");
    }

    [Fact]
    public void ParseSensor_Gas_True_YieldsGasDetected()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/gas1", "Gas Sensor", SourceTopic: "node1",
            GasDetected: new DiscoveredToggleFeature("state", "Gas", IsControllable: false));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/gas1", friendlyName: "Gas Sensor",
            rawPayload: """{"state":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        ((SensorDevice)result!).GasDetected.Should().Be(true, "gas → GasDetected=true");
    }

    [Fact]
    public void ParseSensor_ContactOpen_True_YieldsContactOpen()
    {
        var discovered = new DiscoveredSensorDevice(
            "node1/door1", "Door Sensor", SourceTopic: "node1",
            ContactOpen: new DiscoveredToggleFeature("state", "Contact Open", IsControllable: false));

        var result = ESPHomeStateParser.Parse(
            discovered, DeviceId,
            sourceId: "node1/door1", friendlyName: "Door Sensor",
            rawPayload: """{"state":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        ((SensorDevice)result!).ContactOpen.Should().Be(true, "door → ContactOpen=true");
    }


    [Fact]
    public void MapSensor_AllNewNumericDeviceClasses_AreNotControllable()
    {
        string[] numericClasses = [
            "carbon_dioxide", "volatile_organic_compounds",
            "pm1", "pm25", "pm10",
            "aqi", "sound_pressure",
            "power", "energy", "voltage", "current"
        ];

        foreach (var deviceClass in numericClasses)
        {
            var entity = new ListEntitiesSensorResponse
            {
                ObjectId = $"{deviceClass}_1",
                Name = $"{deviceClass} Sensor",
                DeviceClass = deviceClass,
                UnitOfMeasurement = "unit"
            };

            var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

            discovered.Should().BeOfType<DiscoveredSensorDevice>(
                $"device_class '{deviceClass}' must produce DiscoveredSensorDevice");
            var sensor = (DiscoveredSensorDevice)discovered!;

            var allFeatures = typeof(DiscoveredSensorDevice)
                .GetProperties()
                .Where(p => p.PropertyType == typeof(DiscoveredNumericFeature))
                .Select(p => (DiscoveredNumericFeature?)p.GetValue(sensor))
                .Where(f => f != null)
                .ToList();

            allFeatures.Should().NotBeEmpty($"device_class '{deviceClass}' must populate a numeric feature");
            foreach (var feature in allFeatures)
            {
                feature!.IsControllable.Should().BeFalse(
                    $"device_class '{deviceClass}' → feature '{feature.StateKey}' must be read-only (IsControllable=false)");
            }
        }
    }

    [Fact]
    public void MapBinarySensor_AllNewBinaryDeviceClasses_AreNotControllable()
    {
        string[] binaryClasses = [
            "motion", "occupancy", "presence",
            "moisture", "door", "window", "opening", "garage_door",
            "vibration", "tamper"
        ];

        foreach (var deviceClass in binaryClasses)
        {
            var entity = new ListEntitiesBinarySensorResponse
            {
                ObjectId = $"{deviceClass}_1",
                Name = $"{deviceClass} Sensor",
                DeviceClass = deviceClass
            };

            var discovered = ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1");

            discovered.Should().BeOfType<DiscoveredSensorDevice>(
                $"device_class '{deviceClass}' must produce DiscoveredSensorDevice");
            var sensor = (DiscoveredSensorDevice)discovered!;

            var allFeatures = typeof(DiscoveredSensorDevice)
                .GetProperties()
                .Where(p => p.PropertyType == typeof(DiscoveredToggleFeature))
                .Select(p => (DiscoveredToggleFeature?)p.GetValue(sensor))
                .Where(f => f != null)
                .ToList();

            allFeatures.Should().NotBeEmpty($"device_class '{deviceClass}' must populate a toggle feature");
            foreach (var feature in allFeatures)
            {
                feature!.IsControllable.Should().BeFalse(
                    $"device_class '{deviceClass}' → feature '{feature.StateKey}' must be read-only (IsControllable=false)");
            }
        }
    }


    [Fact]
    public void MapBinarySensor_Occupancy_DescriptorHasOccupancyDetectedFeature_WithIsControllableFalse()
    {
        var entity = new ListEntitiesBinarySensorResponse
        {
            ObjectId = "occ_nf1",
            Name = "Occupancy NF1 Test",
            DeviceClass = "occupancy"
        };

        var discovered = (DiscoveredSensorDevice)ESPHomeDiscoveryMapper.MapEntityToDevice(entity, "node1")!;

        discovered.OccupancyDetected.Should().NotBeNull();
        discovered.OccupancyDetected!.IsControllable.Should().BeFalse(
            "occupancy (sensor.occupancyDetected) must be read-only");
        discovered.MotionDetected.Should().BeNull(
            "descriptor must list sensor.occupancyDetected, NOT sensor.motionDetected");
    }
}
