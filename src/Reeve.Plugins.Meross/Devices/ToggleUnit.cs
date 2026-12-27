using System.Globalization;
using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Devices;

internal sealed record ToggleChannel(int Index, int MerossChannel);

internal sealed class ToggleUnit(
    string sourceId, string friendlyName, bool outlet, IReadOnlyList<ToggleChannel> channels,
    bool legacyToggle, bool metersPower, bool metersEnergy)
    : MerossUnit(sourceId, friendlyName)
{
    private string TypePath => outlet ? "outlet" : "switch";

    public override string Signature =>
        $"{TypePath}:{string.Join(',', channels.Select(c => c.Index))}:{metersPower}:{metersEnergy}";

    public override TypedDiscoveredDevice Describe()
    {
        var described = channels
            .Select(c => new DiscoveredSwitchChannel(c.Index, ChannelName(c), $"channel{c.Index}", IsControllable: true))
            .ToList();

        if (!outlet)
        {
            return new DiscoveredSwitchDevice(SourceId, FriendlyName, null, described);
        }

        return new DiscoveredOutletDevice(
            SourceId, FriendlyName, null, described,
            PowerWatts: metersPower ? new DiscoveredNumericFeature("power", "Power", false, Unit: "W") : null,
            VoltageVolts: metersPower ? new DiscoveredNumericFeature("voltage", "Voltage", false, Unit: "V") : null,
            CurrentAmperes: metersPower ? new DiscoveredNumericFeature("current", "Current", false, Unit: "A") : null,
            EnergyKWh: metersEnergy ? new DiscoveredNumericFeature("energy", "Energy today", false, Unit: "Wh") : null);
    }

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        var states = new List<(ToggleChannel Channel, bool IsOn)>();
        foreach (var channel in channels)
        {
            if (ReadOnOff(snapshot, channel.MerossChannel) is not { } isOn)
            {
                return null;
            }

            states.Add((channel, isOn));
        }

        if (!outlet)
        {
            return new SwitchDevice(Id, SourceId, FriendlyName, true, observedAt,
                states.Select(s => new SwitchChannel(s.Channel.Index, s.IsOn, ChannelName(s.Channel))).ToList());
        }

        return new OutletDevice(Id, SourceId, FriendlyName, true, observedAt,
            states.Select(s => new OutletChannel(s.Channel.Index, s.IsOn, Label: ChannelName(s.Channel))).ToList(),
            ReadPower(snapshot));
    }

    public override IReadOnlyList<MerossRequest> Translate(DeviceCommand command, MerossSnapshot snapshot)
    {
        var requests = new List<MerossRequest>();
        foreach (var value in command.Values)
        {
            if (!CanonicalPropertyKey.TryParse(value.Key, out var path, out var index, out _)
                || path != TypePath
                || value.BoolValue is not { } isOn
                || channels.FirstOrDefault(c => c.Index == index) is not { } channel)
            {
                throw Unsupported(value);
            }

            requests.Add(legacyToggle
                ? new MerossRequest(MerossNamespaces.Toggle, MerossMethods.Set,
                    new JsonObject { [MerossKeys.Toggle] = new JsonObject { [MerossKeys.OnOff] = isOn ? 1 : 0 } })
                : new MerossRequest(MerossNamespaces.ToggleX, MerossMethods.Set,
                    new JsonObject { [MerossKeys.ToggleX] = new JsonObject { [MerossKeys.Channel] = channel.MerossChannel, [MerossKeys.OnOff] = isOn ? 1 : 0 } }));
        }

        return requests;
    }

    private string ChannelName(ToggleChannel channel) =>
        channels.Count == 1 ? FriendlyName : $"{FriendlyName} {channel.Index}";

    private bool? ReadOnOff(MerossSnapshot snapshot, int merossChannel)
    {
        var entry = legacyToggle
            ? snapshot.Digest.Child(MerossKeys.Toggle)
            : MerossJson.ByChannel(snapshot.Digest[MerossKeys.ToggleX], merossChannel);
        return entry.Integer(MerossKeys.OnOff) is { } onoff ? onoff != 0 : null;
    }

    private PowerSpec? ReadPower(MerossSnapshot snapshot)
    {
        var electricity = metersPower ? snapshot.Reply(MerossNamespaces.Electricity).Child("electricity") : null;

        var spec = new PowerSpec(
            Power: electricity.Number("power") / 1000d,
            Energy: metersEnergy ? ReadEnergyToday(snapshot) : null,
            Voltage: electricity.Number("voltage") / 10d,
            Current: electricity.Number("current") / 1000d);

        return spec == new PowerSpec() ? null : spec;
    }

    private static double? ReadEnergyToday(MerossSnapshot snapshot)
    {
        var last = snapshot.Entries(MerossNamespaces.ConsumptionX, "consumptionx").MaxBy(entry => entry.Number("time") ?? 0);
        var isFromAnEarlierDay = snapshot.DeviceDate is { } today
            && DateOnly.TryParseExact(last.Text("date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            && day < today;

        return isFromAnEarlierDay ? 0 : last.Number("value");
    }
}
