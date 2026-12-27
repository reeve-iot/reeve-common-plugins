using Reeve.Plugins.HomeKitController.Canonical;
using Reeve.Plugins.HomeKitController.Model;

namespace Reeve.Plugins.HomeKitController.Tests;

internal static class Hap
{
    public const string PairingId = "AA:BB:CC:DD:EE:FF";

    public static HapCharacteristic Char(
        long aid, long iid, string type, object? value = null, string format = "uint8", string perms = "pr,pw,ev",
        double? min = null, double? max = null, double? step = null, int[]? valid = null)
    {
        var list = perms.Split(',');
        var initial = value switch
        {
            null => HapValue.Null,
            bool flag => HapValue.Of(flag),
            string text => HapValue.Of(text),
            _ => HapValue.Of(Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture)),
        };
        return new HapCharacteristic(aid, iid, type, format, list.Contains("pr"), list.Contains("pw"), list.Contains("ev"),
            min, max, step, null, valid, initial);
    }

    public static HapService Service(long aid, long iid, string type, params HapCharacteristic[] characteristics) =>
        new(aid, iid, type, Primary: false, characteristics);

    public static HapService Information(long aid, string name) =>
        Service(aid, 1, HapServiceType.AccessoryInformation,
            Char(aid, 2, HapCharacteristicType.Name, name, "string", "pr"),
            Char(aid, 3, HapCharacteristicType.Manufacturer, "Acme", "string", "pr"));

    public static HapAccessory Accessory(long aid, string name, params HapService[] services) =>
        new(aid, [Information(aid, name), .. services]);

    public static IReadOnlyList<HomeKitDevice> Map(params HapAccessory[] accessories) =>
        HomeKitDeviceMapper.Map(PairingId, accessories);

    public static HapValues Values(params HapAccessory[] accessories) =>
        new(accessories.SelectMany(accessory => accessory.Services).SelectMany(service => service.Characteristics)
            .Where(characteristic => characteristic.InitialValue.Kind != HapValueKind.Null)
            .ToDictionary(characteristic => characteristic.Id, characteristic => characteristic.InitialValue));
}
