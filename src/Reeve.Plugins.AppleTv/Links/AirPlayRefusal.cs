using AppleTvControlLibrary.Auth;

namespace Reeve.Plugins.AppleTv.Links;

internal static class AirPlayRefusal
{
    private const string ConnectionAuthorizationRequired = "failed with code 470";

    private static readonly string[] IdentityFailures = ["incorrect device response", "signature error"];

    public static bool IsOtherDevice(Exception ex) => ex is AuthenticationException && IdentityFailures.Contains(ex.Message);

    public static bool Is(Exception ex) =>
        ex is AuthenticationException or UnauthorizedAccessException
        || (ex is InvalidOperationException && ex.Message.Contains(ConnectionAuthorizationRequired, StringComparison.Ordinal));
}
