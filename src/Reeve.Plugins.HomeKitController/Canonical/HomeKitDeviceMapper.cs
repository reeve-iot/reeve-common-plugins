using System.Globalization;
using Reeve.Plugins.HomeKitController.Model;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal static class HomeKitDeviceMapper
{
    public static string SourcePrefixOf(string accessoryPairingId) =>
        "homekit:" + new string(accessoryPairingId.Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();

    public static IReadOnlyList<HomeKitDevice> Map(string accessoryPairingId, IReadOnlyList<HapAccessory> accessories)
    {
        var initial = new Dictionary<HapCharacteristicId, HapValue>();
        foreach (var characteristic in accessories.SelectMany(accessory => accessory.Services).SelectMany(service => service.Characteristics))
        {
            initial[characteristic.Id] = characteristic.InitialValue;
        }

        var names = new HapValues(initial);
        var prefix = SourcePrefixOf(accessoryPairingId);
        var devices = new List<HomeKitDevice>();
        foreach (var accessory in accessories)
        {
            MapAccessory(prefix, accessory, names, devices);
        }

        return devices;
    }

    private static void MapAccessory(string prefix, HapAccessory accessory, HapValues names, List<HomeKitDevice> devices)
    {
        var information = accessory.Find(HapServiceType.AccessoryInformation);
        var accessoryName = names.Text(information?.Find(HapCharacteristicType.Name))
            ?? string.Create(CultureInfo.InvariantCulture, $"HomeKit accessory {accessory.Aid}");
        var context = new HomeKitAccessoryContext(prefix, accessory.Aid, accessoryName, information, accessory.Find(HapServiceType.Battery));

        foreach (var service in accessory.Services)
        {
            var name = names.Text(service.Find(HapCharacteristicType.Name)) ?? accessoryName;
            HomeKitDevice? device = service.Type switch
            {
                HapServiceType.Lightbulb => new HomeKitLight(context, service, name),
                HapServiceType.Thermostat => new HomeKitThermostat(context, service, name),
                HapServiceType.LockMechanism => new HomeKitLock(context, service, name),
                HapServiceType.WindowCovering or HapServiceType.Window => new HomeKitWindowCovering(context, service, name),
                HapServiceType.GarageDoorOpener => new HomeKitGarageDoor(context, service, name),
                HapServiceType.Fan or HapServiceType.FanV2 => new HomeKitFan(context, service, name),
                HapServiceType.Valve => new HomeKitValve(context, service, name),
                HapServiceType.SecuritySystem => new HomeKitSecuritySystem(context, service, name),
                _ => null,
            };

            if (device is not null)
            {
                devices.Add(device);
            }
        }

        AddChannels(context, accessory, HapServiceType.Outlet, outlet: true, names, devices);
        AddChannels(context, accessory, HapServiceType.Switch, outlet: false, names, devices);

        if (accessory.Services.Any(service => HomeKitSensor.ServiceTypes.Contains(service.Type)))
        {
            devices.Add(new HomeKitSensor(context, accessory));
        }

        if (accessory.Services.Any(service => service.Type is HapServiceType.SmokeSensor or HapServiceType.CarbonMonoxideSensor))
        {
            devices.Add(new HomeKitSmokeCoDetector(context, accessory));
        }
    }

    private static void AddChannels(
        HomeKitAccessoryContext context, HapAccessory accessory, string serviceType, bool outlet, HapValues names, List<HomeKitDevice> devices)
    {
        var services = accessory.Services.Where(service => service.Type == serviceType).ToList();
        if (services.Count == 0)
        {
            return;
        }

        var channels = new HomeKitChannels(context, services, outlet, names);
        if (channels.HasChannels)
        {
            devices.Add(channels);
        }
    }
}
