using System.Globalization;

namespace Reeve.Plugins.TpLink.Protocol;

internal class TpLinkException(string message, Exception? inner = null) : Exception(message, inner);

internal sealed class TpLinkUnreachableException(string message, Exception? inner = null) : TpLinkException(message, inner);

internal sealed class TpLinkDamagedReplyException(string message, Exception? inner = null) : TpLinkException(message, inner);

internal sealed class TpLinkSessionException(string message) : TpLinkException(message);

internal sealed class TpLinkRefusedException(int? code)
    : TpLinkException($"The device refused the request with error code {code?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}.");

internal sealed class TpLinkOtherDeviceException()
    : TpLinkException("Another device answers at this address than before.");

internal class TpLinkUnusableException(string message) : TpLinkException(message);

internal sealed class TpLinkCredentialsException()
    : TpLinkUnusableException("The device rejected the TP-Link account. Check the account e-mail and password; both are case-sensitive.");
