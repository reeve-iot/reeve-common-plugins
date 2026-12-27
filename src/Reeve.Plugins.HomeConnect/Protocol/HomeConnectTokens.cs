using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Protocol;

internal sealed partial class HomeConnectTokens(
    Guid instanceId, HomeConnectSettings settings, HomeConnectAuthorization authorization,
    ISettingsStoreAccess store, TimeProvider clock, ILogger logger) : IDisposable
{
    internal static readonly TimeSpan RenewAhead = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan SaveLimit = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private HomeConnectSignIn _current = settings.SignIn;
    private string _savedRefreshToken = settings.SignIn.RefreshToken;
    private string? _refusedAccessToken;
    private bool _unsaved;

    public bool SaveFailed { get; private set; }

    public async Task ReloadAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_unsaved)
            {
                return;
            }

            var saved = await store.WithSettingsStoreAsync(
                (configs, token) => configs.GetInstanceConfigAsync(instanceId, token), cancellationToken).ConfigureAwait(false);
            if (IsThisApplication(saved) && HomeConnectSignIn.Read(saved) is { RefreshToken.Length: > 0 } signIn)
            {
                (_current, _savedRefreshToken) = (signIn, signIn.RefreshToken);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    public async Task<string> GetAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_current.AccessToken.Length > 0 && _current.AccessToken != _refusedAccessToken && _current.Expires - clock.GetUtcNow() > RenewAhead)
            {
                return _current.AccessToken;
            }

            _current = await authorization.RefreshAsync(
                settings.ClientId, settings.ClientSecret, _current.RefreshToken, CancellationToken.None).ConfigureAwait(false);
            _unsaved = true;
            await SaveAsync().ConfigureAwait(false);
            return _current.AccessToken;
        }
        finally
        {
            _turn.Release();
        }
    }

    public async Task DiscardAccessTokenAsync(string refused, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _refusedAccessToken = refused;
        }
        finally
        {
            _turn.Release();
        }
    }

    public async Task SavePendingAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_unsaved)
            {
                await SaveAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task SaveAsync()
    {
        using var limit = new CancellationTokenSource(SaveLimit);
        try
        {
            var signIn = _current;
            await store.WithSettingsStoreAsync(async (configs, token) =>
            {
                var stored = await configs.GetInstanceConfigAsync(instanceId, token).ConfigureAwait(false);
                if (!IsThisApplication(stored)
                    || HomeConnectSettings.Text(stored, HomeConnectSettings.RefreshTokenKey) != _savedRefreshToken)
                {
                    LogSignedInAgain(logger, instanceId);
                    return;
                }

                var config = new Dictionary<string, string>(stored, StringComparer.Ordinal)
                {
                    [HomeConnectSettings.RefreshTokenKey] = signIn.RefreshToken,
                    [HomeConnectSettings.AccessTokenKey] = signIn.AccessToken,
                    [HomeConnectSettings.AccessTokenExpiresKey] = signIn.ExpiresText,
                };
                await configs.SaveInstanceConfigAsync(
                    instanceId, config, HomeConnectSettings.SecretKeys, clock.GetUtcNow(), token).ConfigureAwait(false);
            }, limit.Token).ConfigureAwait(false);
            _savedRefreshToken = signIn.RefreshToken;
            (_unsaved, SaveFailed) = (false, false);
        }
        catch (Exception ex)
        {
            SaveFailed = true;
            LogSaveFailed(logger, instanceId, ex.GetType().Name);
        }
    }

    private bool IsThisApplication(IReadOnlyDictionary<string, string> config)
        => HomeConnectSettings.Text(config, HomeConnectSettings.ClientIdKey) == settings.ClientId
           && HomeConnectSettings.Text(config, HomeConnectSettings.RegionKey) == settings.Region.Id;

    public void Dispose() => _turn.Dispose();

    [LoggerMessage(Level = LogLevel.Information, Message = "Somebody signed in to Home Connect again while instance {InstanceId} renewed its sign-in. The newer sign-in stays.")]
    private static partial void LogSignedInAgain(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The renewed Home Connect sign-in of instance {InstanceId} could not be saved ({Reason}). The plugin tries again; if Reeve restarts before that, somebody may have to sign in again.")]
    private static partial void LogSaveFailed(ILogger logger, Guid instanceId, string reason);
}
