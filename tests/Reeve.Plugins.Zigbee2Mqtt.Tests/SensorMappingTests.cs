using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Zigbee2Mqtt;
using Xunit;

namespace Reeve.Plugins.Zigbee2Mqtt.Tests;

public sealed class SensorMappingTests
{
    private static readonly Guid DeviceId = Guid.Parse("22222222-2222-2222-2222-222222222222");


    [Fact]
    public void ParseSensor_AirQualityNumerics_AllFieldsPopulated()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xaq01", "air_quality_sensor", SourceTopic: "zigbee2mqtt/air_quality_sensor",
            Co2: new DiscoveredNumericFeature("co2", "CO₂", IsControllable: false),
            Voc: new DiscoveredNumericFeature("voc", "VOC", IsControllable: false),
            Pm25: new DiscoveredNumericFeature("pm25", "PM2.5", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xaq01", friendlyName: "air_quality_sensor",
            rawPayload: """{"co2":800,"pm25":12.5,"voc":40}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>("air quality sensor maps to SensorDevice");
        var sensor = (SensorDevice)result!;
        sensor.Co2.Should().Be(800, "co2:800 in payload → Co2=800");
        sensor.Pm25.Should().Be(12.5, "pm25:12.5 in payload → Pm25=12.5");
        sensor.Voc.Should().Be(40, "voc:40 in payload → Voc=40");
    }

    [Fact]
    public void ParseSensor_MoreNumerics_Pm10_Pm1_Formaldehyd_SoilMoisture_Noise()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xenv01", "env_sensor", SourceTopic: "zigbee2mqtt/env_sensor",
            Pm10: new DiscoveredNumericFeature("pm10", "PM10", IsControllable: false),
            Pm1: new DiscoveredNumericFeature("pm1", "PM1", IsControllable: false),
            Formaldehyde: new DiscoveredNumericFeature("formaldehyd", "Formaldehyde", IsControllable: false),
            SoilMoisture: new DiscoveredNumericFeature("soil_moisture", "Soil Moisture", IsControllable: false),
            Noise: new DiscoveredNumericFeature("noise", "Noise", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xenv01", friendlyName: "env_sensor",
            rawPayload: """{"pm10":35,"pm1":8,"formaldehyd":0.06,"soil_moisture":55,"noise":42}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Pm10.Should().Be(35, "pm10:35 in payload → Pm10=35");
        sensor.Pm1.Should().Be(8, "pm1:8 in payload → Pm1=8");
        sensor.Formaldehyde.Should().Be(0.06, "formaldehyd:0.06 in payload → Formaldehyde=0.06");
        sensor.SoilMoisture.Should().Be(55, "soil_moisture:55 in payload → SoilMoisture=55");
        sensor.Noise.Should().Be(42, "noise:42 in payload → Noise=42");
    }

    [Fact]
    public void ParseSensor_PowerVoltageCurrentNumerics()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xmeter01", "energy_meter", SourceTopic: "zigbee2mqtt/energy_meter",
            Power: new DiscoveredNumericFeature("power", "Power", IsControllable: false),
            Voltage: new DiscoveredNumericFeature("voltage", "Voltage", IsControllable: false),
            Current: new DiscoveredNumericFeature("current", "Current", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xmeter01", friendlyName: "energy_meter",
            rawPayload: """{"power":230.0,"voltage":220.5,"current":1.045}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Power.Should().Be(230.0, "power:230.0 in payload → Power=230.0 (watts, no conversion)");
        sensor.Voltage.Should().Be(220.5, "voltage:220.5 → Voltage=220.5 (volts, no conversion)");
        sensor.Current.Should().Be(1.045, "current:1.045 → Current=1.045 (amperes, no conversion)");
    }


    [Fact]
    public void ClassifyAndMap_Co2Expose_YieldsCo2DescriptorFeature()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "co2", Property = "co2", Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xco2", "co2_sensor", "zigbee2mqtt/co2_sensor", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.Co2.Should().NotBeNull("co2 expose must produce a Co2 descriptor feature");
        sensor.Co2!.StateKey.Should().Be("co2", "StateKey must match the z2m property name");
    }

    [Fact]
    public void ClassifyAndMap_Pm25VocExposes_YieldsPm25VocDescriptors()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "pm25", Property = "pm25", Access = 1 },
            new() { Type = "numeric", Name = "voc", Property = "voc", Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xpm01", "pm_sensor", "zigbee2mqtt/pm_sensor", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.Pm25.Should().NotBeNull("pm25 expose must produce Pm25 descriptor");
        sensor.Voc.Should().NotBeNull("voc expose must produce Voc descriptor");
    }


    [Fact]
    public void ParseSensor_Energy_1_5_kWh_Yields_1500_WattHour()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xenergy01", "energy_sensor", SourceTopic: "zigbee2mqtt/energy_sensor",
            Energy: new DiscoveredNumericFeature("energy", "Energy", IsControllable: false, Unit: "kWh"));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xenergy01", friendlyName: "energy_sensor",
            rawPayload: """{"energy":1.5}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Energy.Should().Be(1500,
            "energy:1.5 kWh × 1000 = 1500 watt_hour (canonical unit)");
    }

    [Fact]
    public void ParseSensor_Power_230_Yields_Power_230_NoConversion()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xpwr01", "power_sensor", SourceTopic: "zigbee2mqtt/power_sensor",
            Power: new DiscoveredNumericFeature("power", "Power", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xpwr01", friendlyName: "power_sensor",
            rawPayload: """{"power":230}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Power.Should().Be(230,
            "power:230 W is already canonical watts — no conversion");
    }

    [Fact]
    public void ParseSensor_Energy_SmallValue_ConvertsCorrectly()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xenergy02", "energy_sensor2", SourceTopic: "zigbee2mqtt/energy_sensor2",
            Energy: new DiscoveredNumericFeature("energy", "Energy", IsControllable: false, Unit: "kWh"));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xenergy02", friendlyName: "energy_sensor2",
            rawPayload: """{"energy":0.1}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Energy.Should().BeApproximately(100.0, 0.001,
            "energy:0.1 kWh × 1000 = 100 watt_hour");
    }

    [Fact]
    public void ParseSensor_Voltage_2500_mV_Yields_2_point_5_Volt()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xbatt01", "termometr_salon", SourceTopic: "zigbee2mqtt/termometr_salon",
            Voltage: new DiscoveredNumericFeature("voltage", "Voltage", IsControllable: false, Unit: "mV"));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xbatt01", friendlyName: "termometr_salon",
            rawPayload: """{"voltage":2500}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Voltage.Should().BeApproximately(2.5, 1e-9,
            "voltage:2500 mV ÷ 1000 = 2.5 volt (canonical unit)");
    }

    [Fact]
    public void ParseSensor_Voltage_230_V_Is_Unchanged()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xmains01", "meter", SourceTopic: "zigbee2mqtt/meter",
            Voltage: new DiscoveredNumericFeature("voltage", "Voltage", IsControllable: false, Unit: "V"));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xmains01", friendlyName: "meter",
            rawPayload: """{"voltage":230}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Voltage.Should().Be(230, "voltage:230 V is already canonical — no conversion");
    }

    [Fact]
    public void ParseSensor_Current_430_mA_Yields_0_point_43_Ampere()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xcur01", "meter", SourceTopic: "zigbee2mqtt/meter",
            Current: new DiscoveredNumericFeature("current", "Current", IsControllable: false, Unit: "mA"));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xcur01", friendlyName: "meter",
            rawPayload: """{"current":430}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.Current.Should().BeApproximately(0.43, 1e-9,
            "current:430 mA ÷ 1000 = 0.43 ampere (canonical unit)");
    }

    [Fact]
    public void ParseOutlet_Voltage_mV_And_Current_mA_Are_Scaled()
    {
        var discovered = new DiscoveredOutletDevice(
            "0xplug01", "plug", SourceTopic: "zigbee2mqtt/plug",
            Channels: new[] { new DiscoveredSwitchChannel(1, "State", "state", IsControllable: true) },
            VoltageVolts: new DiscoveredNumericFeature("voltage", "Voltage", IsControllable: false, Unit: "mV"),
            CurrentAmperes: new DiscoveredNumericFeature("current", "Current", IsControllable: false, Unit: "mA"));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xplug01", friendlyName: "plug",
            rawPayload: """{"state":"ON","voltage":3000,"current":250}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<OutletDevice>();
        var outlet = (OutletDevice)result!;
        outlet.Power!.Voltage.Should().BeApproximately(3.0, 1e-9, "voltage:3000 mV ÷ 1000 = 3 volt");
        outlet.Power!.Current.Should().BeApproximately(0.25, 1e-9, "current:250 mA ÷ 1000 = 0.25 ampere");
    }


    [Fact]
    public void ParseSensor_Occupancy_True_YieldsOccupancyDetected_NotMotionDetected()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xocc01", "occupancy_sensor", SourceTopic: "zigbee2mqtt/occupancy_sensor",
            OccupancyDetected: new DiscoveredToggleFeature("occupancy", "Occupancy Detected", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xocc01", friendlyName: "occupancy_sensor",
            rawPayload: """{"occupancy":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.OccupancyDetected.Should().Be(true, "occupancy:true → OccupancyDetected=true");
        sensor.MotionDetected.Should().BeNull("occupancy expose must NOT populate MotionDetected");
    }

    [Fact]
    public void ParseSensor_Occupancy_False_YieldsOccupancyDetectedFalse()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xocc02", "occupancy_sensor", SourceTopic: "zigbee2mqtt/occupancy_sensor",
            OccupancyDetected: new DiscoveredToggleFeature("occupancy", "Occupancy Detected", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xocc02", friendlyName: "occupancy_sensor",
            rawPayload: """{"occupancy":false}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.OccupancyDetected.Should().Be(false, "occupancy:false → OccupancyDetected=false");
    }

    [Fact]
    public void ClassifyAndMap_OccupancyExpose_YieldsOccupancyDetectedDescriptor_NotMotionDetected()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "binary", Name = "occupancy", Property = "occupancy", Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xocc03", "occupancy_sensor", "zigbee2mqtt/occupancy_sensor", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.OccupancyDetected.Should().NotBeNull(
            "occupancy expose must produce OccupancyDetected descriptor feature");
        sensor.OccupancyDetected!.StateKey.Should().Be("occupancy",
            "StateKey must match z2m property name");
        sensor.MotionDetected.Should().BeNull(
            "an occupancy expose maps to OccupancyDetected, not MotionDetected");
    }

    [Fact]
    public void ParseSensor_Presence_True_YieldsPresenceDetected()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xpres01", "presence_sensor", SourceTopic: "zigbee2mqtt/presence_sensor",
            PresenceDetected: new DiscoveredToggleFeature("presence", "Presence Detected", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xpres01", friendlyName: "presence_sensor",
            rawPayload: """{"presence":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.PresenceDetected.Should().Be(true, "presence:true → PresenceDetected=true");
        sensor.MotionDetected.Should().BeNull("presence expose must NOT populate MotionDetected");
    }

    [Fact]
    public void ClassifyAndMap_PresenceExpose_YieldsPresenceDetectedDescriptor()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "binary", Name = "presence", Property = "presence", Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xpres02", "presence_sensor", "zigbee2mqtt/presence_sensor", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.PresenceDetected.Should().NotBeNull("presence expose → PresenceDetected descriptor");
        sensor.PresenceDetected!.StateKey.Should().Be("presence");
        sensor.MotionDetected.Should().BeNull("presence expose must NOT produce MotionDetected descriptor");
    }

    [Fact]
    public void ParseSensor_WaterLeak_True_YieldsLeakDetected()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xleak01", "leak_sensor", SourceTopic: "zigbee2mqtt/leak_sensor",
            LeakDetected: new DiscoveredToggleFeature("water_leak", "Leak Detected", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xleak01", friendlyName: "leak_sensor",
            rawPayload: """{"water_leak":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.LeakDetected.Should().Be(true, "water_leak:true → LeakDetected=true");
    }

    [Fact]
    public void ClassifyAndMap_WaterLeakExpose_YieldsLeakDetectedDescriptor()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "binary", Name = "water_leak", Property = "water_leak", Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xleak02", "leak_sensor", "zigbee2mqtt/leak_sensor", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.LeakDetected.Should().NotBeNull("water_leak expose → LeakDetected descriptor");
        sensor.LeakDetected!.StateKey.Should().Be("water_leak");
    }

    [Fact]
    public void ParseSensor_Vibration_True_YieldsVibrationDetected()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xvib01", "vibration_sensor", SourceTopic: "zigbee2mqtt/vibration_sensor",
            VibrationDetected: new DiscoveredToggleFeature("vibration", "Vibration Detected", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xvib01", friendlyName: "vibration_sensor",
            rawPayload: """{"vibration":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.VibrationDetected.Should().Be(true, "vibration:true → VibrationDetected=true");
    }

    [Fact]
    public void ParseSensor_Tamper_True_YieldsTamperDetected()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xtamp01", "tamper_sensor", SourceTopic: "zigbee2mqtt/tamper_sensor",
            TamperDetected: new DiscoveredToggleFeature("tamper", "Tamper Detected", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xtamp01", friendlyName: "tamper_sensor",
            rawPayload: """{"tamper":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.TamperDetected.Should().Be(true, "tamper:true → TamperDetected=true");
    }

    [Fact]
    public void ParseSensor_Gas_True_YieldsGasDetected()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xgas01", "gas_sensor", SourceTopic: "zigbee2mqtt/gas_sensor",
            GasDetected: new DiscoveredToggleFeature("gas", "Gas Detected", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xgas01", friendlyName: "gas_sensor",
            rawPayload: """{"gas":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.GasDetected.Should().Be(true, "gas:true → GasDetected=true");
    }

    [Fact]
    public void ParseSensor_Motion_True_YieldsMotionDetected()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xmotion01", "motion_sensor", SourceTopic: "zigbee2mqtt/motion_sensor",
            MotionDetected: new DiscoveredToggleFeature("motion", "Motion Detected", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xmotion01", friendlyName: "motion_sensor",
            rawPayload: """{"motion":true}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.MotionDetected.Should().Be(true, "motion:true → MotionDetected=true");
        sensor.OccupancyDetected.Should().BeNull("motion expose must NOT populate OccupancyDetected");
        sensor.PresenceDetected.Should().BeNull("motion expose must NOT populate PresenceDetected");
    }

    [Fact]
    public void ClassifyAndMap_MotionExpose_YieldsMotionDetectedDescriptor()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "binary", Name = "motion", Property = "motion", Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xmotion02", "motion_sensor", "zigbee2mqtt/motion_sensor", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.MotionDetected.Should().NotBeNull("motion expose → MotionDetected descriptor");
        sensor.MotionDetected!.StateKey.Should().Be("motion");
        sensor.OccupancyDetected.Should().BeNull("motion expose must NOT produce OccupancyDetected descriptor");
    }

    [Fact]
    public void ClassifyAndMap_GasExpose_YieldsGasDetectorDevice()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "binary", Name = "gas", Property = "gas", Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xgas02", "gas_sensor", "zigbee2mqtt/gas_sensor", exposes);

        discovered.Should().BeOfType<DiscoveredGasDetectorDevice>(
            "a gas boolean routes to the dedicated GasDetector type, not the fat Sensor");
        var gasDetector = (DiscoveredGasDetectorDevice)discovered;
        gasDetector.GasDetected.Should().NotBeNull("gas expose → GasDetected descriptor");
        gasDetector.GasDetected!.StateKey.Should().Be("gas");
    }


    [Fact]
    public void ClassifyAndMap_AirQualityEnumExpose_DoesNotYieldAirQualityIndexDescriptor()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new()
            {
                Type = "enum",
                Name = "air_quality",
                Property = "air_quality",
                Access = 1,
                Values = new[] { "excellent", "good", "moderate", "poor", "unhealthy", "hazardous" }
            },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xairq01", "air_quality_enum_sensor", "zigbee2mqtt/air_quality_enum_sensor", exposes);

        if (discovered is DiscoveredSensorDevice sensor)
        {
            sensor.AirQualityIndex.Should().BeNull(
                "z2m `air_quality` is an enum string — it must NOT populate AirQualityIndex");
        }
    }

    [Fact]
    public void ParseSensor_AirQualityEnumPayload_AirQualityIndexRemainsNull()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xairq02", "air_quality_enum_sensor", SourceTopic: "zigbee2mqtt/air_quality_enum_sensor"
        );

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xairq02", friendlyName: "air_quality_enum_sensor",
            rawPayload: """{"air_quality":"good"}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.AirQualityIndex.Should().BeNull(
            "air_quality enum value ('good') must NOT populate AirQualityIndex — it has no numeric slot");
    }


    [Fact]
    public void ClassifyAndMap_AllNewNumericExposes_AreNotControllable()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "co2",          Property = "co2",          Access = 1 },
            new() { Type = "numeric", Name = "voc",          Property = "voc",          Access = 1 },
            new() { Type = "numeric", Name = "pm25",         Property = "pm25",         Access = 1 },
            new() { Type = "numeric", Name = "pm10",         Property = "pm10",         Access = 1 },
            new() { Type = "numeric", Name = "pm1",          Property = "pm1",          Access = 1 },
            new() { Type = "numeric", Name = "formaldehyd",  Property = "formaldehyd",  Access = 1 },
            new() { Type = "numeric", Name = "soil_moisture",Property = "soil_moisture",Access = 1 },
            new() { Type = "numeric", Name = "noise",        Property = "noise",        Access = 1 },
            new() { Type = "numeric", Name = "power",        Property = "power",        Access = 1 },
            new() { Type = "numeric", Name = "energy",       Property = "energy",       Access = 1 },
            new() { Type = "numeric", Name = "voltage",      Property = "voltage",      Access = 1 },
            new() { Type = "numeric", Name = "current",      Property = "current",      Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xall01", "all_numerics", "zigbee2mqtt/all_numerics", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered;

        sensor.Co2!.IsControllable.Should().BeFalse("co2 is read-only (Access=1)");
        sensor.Voc!.IsControllable.Should().BeFalse("voc is read-only");
        sensor.Pm25!.IsControllable.Should().BeFalse("pm25 is read-only");
        sensor.Pm10!.IsControllable.Should().BeFalse("pm10 is read-only");
        sensor.Pm1!.IsControllable.Should().BeFalse("pm1 is read-only");
        sensor.Formaldehyde!.IsControllable.Should().BeFalse("formaldehyd is read-only");
        sensor.SoilMoisture!.IsControllable.Should().BeFalse("soil_moisture is read-only");
        sensor.Noise!.IsControllable.Should().BeFalse("noise is read-only");
        sensor.Power!.IsControllable.Should().BeFalse("power is read-only");
        sensor.Energy!.IsControllable.Should().BeFalse("energy is read-only");
        sensor.Voltage!.IsControllable.Should().BeFalse("voltage is read-only");
        sensor.Current!.IsControllable.Should().BeFalse("current is read-only");
    }

    [Fact]
    public void ClassifyAndMap_AllNewBinaryExposes_AreNotControllable()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "binary", Name = "occupancy",  Property = "occupancy",  Access = 1 },
            new() { Type = "binary", Name = "presence",   Property = "presence",   Access = 1 },
            new() { Type = "binary", Name = "motion",     Property = "motion",     Access = 1 },
            new() { Type = "binary", Name = "water_leak", Property = "water_leak", Access = 1 },
            new() { Type = "binary", Name = "vibration",  Property = "vibration",  Access = 1 },
            new() { Type = "binary", Name = "tamper",     Property = "tamper",     Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xall02", "all_binaries", "zigbee2mqtt/all_binaries", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered;

        sensor.OccupancyDetected!.IsControllable.Should().BeFalse("occupancy is read-only");
        sensor.PresenceDetected!.IsControllable.Should().BeFalse("presence is read-only");
        sensor.MotionDetected!.IsControllable.Should().BeFalse("motion is read-only");
        sensor.LeakDetected!.IsControllable.Should().BeFalse("water_leak is read-only");
        sensor.VibrationDetected!.IsControllable.Should().BeFalse("vibration is read-only");
        sensor.TamperDetected!.IsControllable.Should().BeFalse("tamper is read-only");
    }


    [Fact]
    public void ClassifyAndMap_FormaldehydeAlternateSpelling_YieldsFormaldehydeDescriptor()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "formaldehyde", Property = "formaldehyde", Access = 1 },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xfm01", "formaldehyde_sensor", "zigbee2mqtt/formaldehyde_sensor", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.Formaldehyde.Should().NotBeNull(
            "formaldehyde (full spelling) expose must also produce Formaldehyde descriptor");
    }

    [Fact]
    public void ClassifyAndMap_BatteryStateEnum_YieldsBatteryLevelDescriptor()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "humidity", Property = "humidity", Access = 1 },
            new()
            {
                Type = "enum", Name = "battery_state", Property = "battery_state", Label = "Battery state",
                Access = 1, Values = new[] { "low", "middle", "high" },
            },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xsoil01", "czujnik_wilgotnosci", "zigbee2mqtt/czujnik_wilgotnosci", exposes);

        discovered.Should().BeOfType<DiscoveredSensorDevice>();
        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.BatteryLevel.Should().NotBeNull(
            "a battery_state enum is the device's only battery signal — it must fill the BatteryLevel slot");
        sensor.BatteryLevel!.StateKey.Should().Be("battery_state", "StateKey must be the vendor property");
        sensor.BatteryLevel.MinValue.Should().Be(0);
        sensor.BatteryLevel.MaxValue.Should().Be(100);
        sensor.BatteryLevel.IsControllable.Should().BeFalse("a battery reading is never commandable");
        sensor.UnmappedProperties.Should().NotContain(u => u.Key == "battery_state",
            "the expose is consumed by the battery capability, so it must leave the unmapped escape hatch");
    }

    [Fact]
    public void ClassifyAndMap_NumericBatteryWins_OverBatteryStateEnum()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "humidity", Property = "humidity", Access = 1 },
            new() { Type = "numeric", Name = "battery", Property = "battery", Access = 1, Unit = "%" },
            new()
            {
                Type = "enum", Name = "battery_state", Property = "battery_state", Access = 1,
                Values = new[] { "low", "middle", "high" },
            },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xboth01", "both", "zigbee2mqtt/both", exposes);

        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.BatteryLevel!.StateKey.Should().Be("battery",
            "the measured percentage wins over the bucketed enum");
        sensor.UnmappedProperties.Should().Contain(u => u.Key == "battery_state",
            "the unused enum stays visible in the escape hatch");
    }

    [Fact]
    public void ClassifyAndMap_UnrecognisedBatteryStateValues_StayUnmapped()
    {
        var exposes = new List<Zigbee2MqttPlugin.FlatExpose>
        {
            new() { Type = "numeric", Name = "humidity", Property = "humidity", Access = 1 },
            new()
            {
                Type = "enum", Name = "battery_state", Property = "battery_state", Access = 1,
                Values = new[] { "charging", "discharging" },
            },
        };

        var discovered = Zigbee2MqttPlugin.ClassifyAndMapDevice(
            "0xodd01", "odd", "zigbee2mqtt/odd", exposes);

        var sensor = (DiscoveredSensorDevice)discovered;
        sensor.BatteryLevel.Should().BeNull("none of the advertised tokens maps to a percentage");
        sensor.UnmappedProperties.Should().Contain(u => u.Key == "battery_state");
    }

    [Theory]
    [InlineData("low", 10.0)]
    [InlineData("middle", 50.0)]
    [InlineData("medium", 50.0)]
    [InlineData("high", 100.0)]
    public void ParseSensor_BatteryStateToken_YieldsBucketedPercentage(string token, double expected)
    {
        var discovered = new DiscoveredSensorDevice(
            "0xsoil01", "czujnik_wilgotnosci", SourceTopic: "zigbee2mqtt/czujnik_wilgotnosci",
            Humidity: new DiscoveredNumericFeature("humidity", "Humidity", IsControllable: false),
            BatteryLevel: new DiscoveredNumericFeature(
                "battery_state", "Battery Level", IsControllable: false, MinValue: 0, MaxValue: 100, Unit: "%"));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xsoil01", friendlyName: "czujnik_wilgotnosci",
            rawPayload: $$"""{"humidity":42,"battery_state":"{{token}}"}""",
            online: true, lastUpdateUtc: null);

        result.Should().BeOfType<SensorDevice>();
        var sensor = (SensorDevice)result!;
        sensor.BatteryLevel.Should().Be(expected,
            $"battery_state:\"{token}\" buckets to {expected} % on the canonical 0–100 scale");
    }

    [Fact]
    public void ParseSensor_UnknownBatteryStateToken_YieldsNull()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xsoil02", "soil2", SourceTopic: "zigbee2mqtt/soil2",
            BatteryLevel: new DiscoveredNumericFeature(
                "battery_state", "Battery Level", IsControllable: false, MinValue: 0, MaxValue: 100, Unit: "%"));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xsoil02", friendlyName: "soil2",
            rawPayload: """{"battery_state":"unknown_token"}""",
            online: true, lastUpdateUtc: null);

        ((SensorDevice)result!).BatteryLevel.Should().BeNull(
            "an untranslatable token must read as absent, never as a fabricated percentage");
    }

    [Fact]
    public void ParseSensor_NumericBattery_StillReadsAsPercentage()
    {
        var discovered = new DiscoveredSensorDevice(
            "0xnum01", "num", SourceTopic: "zigbee2mqtt/num",
            BatteryLevel: new DiscoveredNumericFeature("battery", "Battery Level", IsControllable: false));

        var result = Zigbee2MqttStateParser.Parse(
            discovered, DeviceId,
            sourceId: "0xnum01", friendlyName: "num",
            rawPayload: """{"battery":87}""",
            online: true, lastUpdateUtc: null);

        ((SensorDevice)result!).BatteryLevel.Should().Be(87);
    }
}
