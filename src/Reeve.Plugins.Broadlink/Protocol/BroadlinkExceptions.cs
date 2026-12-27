namespace Reeve.Plugins.Broadlink.Protocol;

internal class BroadlinkException(string message) : Exception(message);

internal sealed class BroadlinkTimeoutException(TimeSpan timeout)
    : BroadlinkException($"The device did not answer within {timeout.TotalSeconds:0.#} s.");

internal sealed class BroadlinkProtocolException(string message) : BroadlinkException(message);

internal sealed class BroadlinkReplacedException(string known, string found)
    : BroadlinkException($"A different Broadlink device answers at this address now: {found} instead of {known}.");

internal sealed class BroadlinkDeviceException(short code)
    : BroadlinkException($"The device answered with error {code}: {Describe(code)}.")
{
    public const short AuthenticationFailed = -1;
    public const short LoggedOut = -2;
    public const short StorageFull = -5;
    public const short ControlKeyExpired = -7;
    public const short ReadError = -10;
    public const short ControlIdError = -4012;

    public short Code { get; } = code;

    public bool IsNothingCaptured => Code is StorageFull or ReadError;

    public bool IsLocked => Code == AuthenticationFailed;

    private static string Describe(short code) => code switch
    {
        -1 => "authentication failed",
        -2 => "the session was logged out",
        -3 => "the device is offline",
        -4 => "command not supported",
        -5 => "the device storage is full",
        -6 => "structure is abnormal",
        -7 => "the control key is expired",
        -8 => "send error",
        -9 => "write error",
        -10 => "read error",
        -11 => "the SSID could not be found in the AP configuration",
        -4012 => "device control id error",
        _ => "unknown error",
    };
}
