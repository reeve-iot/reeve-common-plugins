using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal sealed class HomeKitChannels : HomeKitDevice
{
    private const string Member = "isOn";

    private readonly bool outlet;
    private readonly string typePath;
    private readonly List<(int Number, string Label, HapCharacteristic On)> channels = [];

    public HomeKitChannels(HomeKitAccessoryContext accessory, IReadOnlyList<HapService> services, bool outlet, HapValues names)
        : base(accessory, outlet ? "outlet" : "switch", accessory.Name)
    {
        this.outlet = outlet;
        typePath = outlet ? "outlet" : "switch";
        foreach (var service in services)
        {
            if (Watch(service, HapCharacteristicType.On) is { Readable: true } on && service.Iid <= int.MaxValue)
            {
                var number = (int)service.Iid;
                var label = names.Text(service.Find(HapCharacteristicType.Name))
                    ?? string.Create(CultureInfo.InvariantCulture, $"{(outlet ? "Outlet" : "Switch")} {number}");
                channels.Add((number, label, on));
            }
        }
    }

    public bool HasChannels => channels.Count > 0;

    public override TypedDiscoveredDevice Describe(HapValues values)
    {
        var described = channels
            .Select(channel => new DiscoveredSwitchChannel(channel.Number, channel.Label, KeyOf(channel.Number), channel.On.Writable))
            .ToList();
        return outlet
            ? new DiscoveredOutletDevice(SourceId, Name, SourceTopic: null, described, UnmappedProperties: DescribeInformation(values))
            : new DiscoveredSwitchDevice(SourceId, Name, SourceTopic: null, described, UnmappedProperties: DescribeInformation(values));
    }

    public override CanonicalDevice? BuildState(HapValues values, bool online, DateTimeOffset observedAt)
    {
        var states = new List<(int Number, string Label, bool IsOn)>();
        foreach (var channel in channels)
        {
            if (values.Bool(channel.On) is { } isOn)
            {
                states.Add((channel.Number, channel.Label, isOn));
            }
        }

        if (states.Count == 0)
        {
            return null;
        }

        return outlet
            ? new OutletDevice(Id, SourceId, Name, online, observedAt,
                states.Select(state => new OutletChannel(state.Number, state.IsOn, Label: state.Label)).ToList(),
                UnmappedProperties: InformationState(values))
            : new SwitchDevice(Id, SourceId, Name, online, observedAt,
                states.Select(state => new SwitchChannel(state.Number, state.IsOn, state.Label)).ToList(),
                UnmappedProperties: InformationState(values));
    }

    public override IReadOnlyList<HapWrite> Translate(DeviceCommand command)
    {
        var translation = new CommandTranslation(command, Name);
        foreach (var channel in channels)
        {
            translation.Toggle(KeyOf(channel.Number), channel.On);
        }

        return translation.Complete();
    }

    private string KeyOf(int number) => CanonicalPropertyKey.Format(typePath, number, Member);
}
