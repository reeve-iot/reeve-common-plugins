namespace Reeve.Plugins.HomeConnect.Protocol;

internal enum HomeConnectFailure
{
    Refused,
    RateLimited,
    Unauthorized,
    SignInRequired,
    Unreachable,
    Unclear,
}

internal sealed class HomeConnectException(
    HomeConnectFailure failure, string message, string? errorKey = null, Exception? inner = null,
    TimeSpan? retryAfter = null)
    : Exception(message, inner)
{
    public HomeConnectFailure Failure => failure;

    public string? ErrorKey => errorKey;

    public TimeSpan? RetryAfter => retryAfter;

    public bool FromSignIn { get; init; }

    public bool ForbiddenOrNotFound { get; init; }

    public bool ApplianceIsOffline
        => failure == HomeConnectFailure.Refused
           && errorKey?.Contains("HomeAppliance.Connection", StringComparison.Ordinal) is true;
}
