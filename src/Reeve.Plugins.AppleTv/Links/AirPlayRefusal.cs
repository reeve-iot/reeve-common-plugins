using AppleTvControlLibrary.Auth;

namespace Reeve.Plugins.AppleTv.Links;

internal static class AirPlayRefusal
{
    private const string ConnectionAuthorizationRequired = "failed with code 470";

    public static bool Is(Exception ex) =>
        ex is AuthenticationException or UnauthorizedAccessException
        || (ex is InvalidOperationException && ex.Message.Contains(ConnectionAuthorizationRequired, StringComparison.Ordinal));
}
