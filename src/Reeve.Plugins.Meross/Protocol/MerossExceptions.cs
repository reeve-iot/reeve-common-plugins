namespace Reeve.Plugins.Meross.Protocol;

internal class MerossException(string message, Exception? inner = null) : Exception(message, inner);

internal sealed class MerossTransportException(string message, Exception? inner = null) : MerossException(message, inner);

internal sealed class MerossProtocolException(string message, Exception? inner = null) : MerossException(message, inner);

internal sealed class MerossKeyException()
    : MerossRefusedDeviceException("The device rejected the device key. Check the Key field: it is the key of the Meross account the device was paired with.");

internal sealed class MerossDeviceErrorException(string @namespace, int? code)
    : MerossException($"The device answered {@namespace} with error code {code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}.")
{
    public int? Code { get; } = code;
}

internal class MerossRefusedDeviceException(string message) : MerossException(message);

internal sealed class MerossUnsupportedDeviceException(string message) : MerossRefusedDeviceException(message);

internal sealed class MerossOtherDeviceException()
    : MerossRefusedDeviceException("Another Meross device answers at this address than before. Check the address reservation in the router; if the device was replaced, restart the instance.");
