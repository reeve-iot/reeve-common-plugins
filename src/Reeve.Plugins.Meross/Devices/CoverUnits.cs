using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Devices;

internal static class CoverKeys
{
    public const string State = "cover.state";
    public const string Position = "cover.position";
}

internal sealed class GarageDoorUnit(string sourceId, string friendlyName, int channel)
    : MerossUnit(sourceId, friendlyName)
{
    public override string Signature => $"garage:{channel}";

    public override TypedDiscoveredDevice Describe() =>
        new DiscoveredCoverDevice(
            SourceId, FriendlyName, null,
            new DiscoveredNumericFeature("position", "Position", IsControllable: false, 0, 100, 100, "%"),
            new DiscoveredEnumFeature("state", "State", IsControllable: true, [CoverStateTokens.Open, CoverStateTokens.Close]),
            DeviceClass: new DiscoveredEnumFeature("deviceClass", "Device Class", false, [CoverDeviceClassTokens.Garage]));

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        if (MerossJson.ByChannel(snapshot.Digest["garageDoor"], channel).Integer(MerossKeys.Open) is not { } open)
        {
            return null;
        }

        return new CoverDevice(Id, SourceId, FriendlyName, true, observedAt,
            Position: open != 0 ? 100 : 0,
            State: open != 0 ? CoverStateTokens.Open : CoverStateTokens.Close,
            DeviceClass: CoverDeviceClassTokens.Garage);
    }

    public override IReadOnlyList<MerossRequest> Translate(DeviceCommand command, MerossSnapshot snapshot)
    {
        bool? open = null;
        foreach (var value in command.Values)
        {
            open = value switch
            {
                { Key: CoverKeys.State, TokenValue: CoverStateTokens.Open } => true,
                { Key: CoverKeys.State, TokenValue: CoverStateTokens.Close } => false,
                { Key: CoverKeys.Position, NumberValue: 100 } => true,
                { Key: CoverKeys.Position, NumberValue: 0 } => false,
                _ => throw Unsupported(value),
            };
        }

        return open is { } requested
            ?
            [
                new MerossRequest(MerossNamespaces.GarageDoorState, MerossMethods.Set, new JsonObject
                {
                    [MerossKeys.State] = new JsonObject { [MerossKeys.Channel] = channel, [MerossKeys.Open] = requested ? 1 : 0 },
                }),
            ]
            : [];
    }
}

internal sealed class RollerShutterUnit(string sourceId, string friendlyName, int channel, bool movesToPosition)
    : MerossUnit(sourceId, friendlyName)
{
    public override string Signature => $"shutter:{channel}:{movesToPosition}";

    public override TypedDiscoveredDevice Describe() =>
        new DiscoveredCoverDevice(
            SourceId, FriendlyName, null,
            new DiscoveredNumericFeature("position", "Position", IsControllable: movesToPosition, 0, 100, movesToPosition ? 1 : 100, "%"),
            new DiscoveredEnumFeature("state", "State", IsControllable: true,
                [CoverStateTokens.Open, CoverStateTokens.Close, CoverStateTokens.Stop]),
            Moving: new DiscoveredToggleFeature("moving", "Moving", IsControllable: false));

    public override CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt)
    {
        var state = MerossJson.ByChannel(
            snapshot.Reply(MerossNamespaces.RollerShutterState)?[MerossKeys.State], channel).Integer(MerossKeys.State);
        var reported = MerossJson.ByChannel(
            snapshot.Reply(MerossNamespaces.RollerShutterPosition)?[MerossKeys.Position], channel).Integer(MerossKeys.Position);

        if (state is null && reported is null)
        {
            return null;
        }

        int? position = reported is >= 0 and <= 100 ? reported : null;

        return new CoverDevice(Id, SourceId, FriendlyName, true, observedAt,
            Position: position,
            State: state switch
            {
                MerossCanonicalMaps.RollerShutterOpening => CoverStateTokens.Opening,
                MerossCanonicalMaps.RollerShutterClosing => CoverStateTokens.Closing,
                MerossCanonicalMaps.RollerShutterIdle when position is not null =>
                    position == 0 ? CoverStateTokens.Close : CoverStateTokens.Open,
                _ => null,
            },
            Moving: state is null ? null : state != MerossCanonicalMaps.RollerShutterIdle);
    }

    public override IReadOnlyList<MerossRequest> Translate(DeviceCommand command, MerossSnapshot snapshot)
    {
        int? position = null;
        foreach (var value in command.Values)
        {
            position = value switch
            {
                { Key: CoverKeys.State, TokenValue: CoverStateTokens.Open } => 100,
                { Key: CoverKeys.State, TokenValue: CoverStateTokens.Close } => 0,
                { Key: CoverKeys.State, TokenValue: CoverStateTokens.Stop } => MerossCanonicalMaps.RollerShutterStop,
                { Key: CoverKeys.Position, NumberValue: { } percent } when movesToPosition || percent is 0 or 100 => (int)Math.Clamp(Math.Round(percent), 0, 100),
                _ => throw Unsupported(value),
            };
        }

        return position is { } target
            ?
            [
                new MerossRequest(MerossNamespaces.RollerShutterPosition, MerossMethods.Set, new JsonObject
                {
                    [MerossKeys.Position] = new JsonObject { [MerossKeys.Channel] = channel, [MerossKeys.Position] = target },
                }),
            ]
            : [];
    }
}
