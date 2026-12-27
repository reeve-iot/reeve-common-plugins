using System.Text.Json.Nodes;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Devices;

internal sealed record MerossIdentity(
    string Uuid, string Type, string? FirmwareVersion, string? HardwareVersion, string? InnerIp, JsonObject Abilities)
{
    public bool Has(string @namespace) => Abilities.ContainsKey(@namespace);

    public JsonObject? Ability(string @namespace) => Abilities.Child(@namespace);

    public static MerossIdentity Read(JsonObject allPayload, JsonObject abilities)
    {
        var system = allPayload.Child(MerossKeys.All).Child("system");
        var hardware = system.Child("hardware");
        var firmware = system.Child("firmware");

        var uuid = hardware.Text("uuid")
            ?? throw new MerossProtocolException("The device's system description carries no uuid.");

        return new MerossIdentity(
            uuid.ToLowerInvariant(),
            hardware.Text("type") ?? "meross",
            firmware.Text("version"),
            hardware.Text("version"),
            firmware.Text("innerIp"),
            abilities);
    }
}
