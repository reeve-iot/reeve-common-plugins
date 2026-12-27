namespace Reeve.Plugins.DenonAvr;

internal sealed class DenonAvrOtherReceiverException(string message) : IOException(message);

internal sealed class DenonAvrIdentity
{
    private string? macAddress;
    private string? label;

    public void Adopt(DenonAvrProfile profile)
    {
        if (profile.Info?.MacAddress is not { } mac) return;
        macAddress = mac;
        label = Label(profile.Info, profile.FriendlyName);
    }

    public void Require(string host, DenonAvrDeviceInfo? info, string? friendlyName)
    {
        if (macAddress is null || string.Equals(macAddress, info?.MacAddress, StringComparison.OrdinalIgnoreCase)) return;
        var found = info is null ? "a device that does not identify itself" : Label(info, friendlyName);
        throw new DenonAvrOtherReceiverException(
            $"The address {host} answers as {found}, not as {label}, which this instance controls. " +
            "Restore the address of that receiver, or restart the instance to use the new one.");
    }

    private static string Label(DenonAvrDeviceInfo info, string? friendlyName)
    {
        var name = friendlyName is null ? "" : $" '{friendlyName}'";
        return $"{info.ModelName?.TrimStart('*') ?? "a receiver"}{name} (MAC {info.MacAddress ?? "not reported"})";
    }
}
