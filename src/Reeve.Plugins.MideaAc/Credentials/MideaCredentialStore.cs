using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Plugins.MideaAc.Credentials;

internal sealed partial class MideaCredentialStore(IObjectStorage? storage, ILogger logger)
{
    private const string KeyPrefix = "credentials/";

    public bool IsAvailable => storage is not null;

    public async Task<MideaCredentials?> TryLoadAsync(ulong deviceId, CancellationToken cancellationToken)
    {
        if (storage is null)
        {
            return null;
        }

        try
        {
            var bytes = await storage.GetBytesAsync(KeyPrefix + deviceId, cancellationToken).ConfigureAwait(false);
            if (bytes is null || bytes.Length == 0)
            {
                return null;
            }

            var stored = JsonSerializer.Deserialize(bytes, MideaStorageJson.Default.StoredCredentials);
            if (stored?.Token is null || stored.Key is null)
            {
                logger.LogWarning("The stored credentials for device {DeviceId} are incomplete; ignoring them.", deviceId);
                return null;
            }

            return new MideaCredentials
            {
                DeviceId = deviceId,
                Token = stored.Token,
                Key = stored.Key,
                Origin = MideaCredentialOrigin.Stored,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the stored credentials for device {DeviceId}.", deviceId);
            return null;
        }
    }

    public async Task SaveAsync(MideaCredentials credentials, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);

        if (credentials.IsManual)
        {
            throw new InvalidOperationException(
                "Manually entered credentials are never written to storage.");
        }

        if (storage is null)
        {
            LogStorageUnavailable(logger, credentials.DeviceId);
            return;
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new StoredCredentials { Token = credentials.Token, Key = credentials.Key },
            MideaStorageJson.Default.StoredCredentials);

        try
        {
            await storage.PutBytesAsync(
                    KeyPrefix + credentials.DeviceId,
                    payload,
                    new PutOptions(Sensitive: true),
                    cancellationToken)
                .ConfigureAwait(false);

            LogCredentialsStored(logger, credentials.DeviceId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not store the credentials for device {DeviceId}.", credentials.DeviceId);
        }
    }

    public async Task InvalidateAsync(ulong deviceId, CancellationToken cancellationToken)
    {
        if (storage is null)
        {
            return;
        }

        try
        {
            await storage.DeleteAsync(KeyPrefix + deviceId, cancellationToken).ConfigureAwait(false);
            LogRejectedCredentialsRemoved(logger, deviceId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not remove the credentials for device {DeviceId} from storage.", deviceId);
        }
    }

    internal sealed class StoredCredentials
    {
        public string? Token { get; init; }

        public string? Key { get; init; }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Object storage is unavailable — the credentials for device {DeviceId} will be used, but will not survive a restart (they will be fetched again, under the same fuse).")]
    private static partial void LogStorageUnavailable(ILogger logger, ulong deviceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stored the credentials for device {DeviceId} in object storage.")]
    private static partial void LogCredentialsStored(ILogger logger, ulong deviceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the rejected credentials for device {DeviceId} from storage.")]
    private static partial void LogRejectedCredentialsRemoved(ILogger logger, ulong deviceId);
}
