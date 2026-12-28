using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif;

internal sealed record RememberedCamera(string? Identity, IReadOnlyList<string> Devices, string? Profile = null);

internal enum CameraMatch
{
    Same,
    Unproven,
    Another,
}

internal sealed partial class CameraMemory(IObjectStorage? storage, Guid instance, ILogger logger)
{
    private const int MostDevices = 128;

    private readonly string _key = $"camera/{instance:N}";
    private readonly SemaphoreSlim _work = new(1, 1);

    private RememberedCamera _known = new(null, []);
    private bool _read;
    private bool _unsaved;
    private bool _warned;

    public bool Lasts => storage is not null;

    public async Task<CameraMatch> MatchAsync(DeviceInformation? information, CancellationToken cancellationToken)
    {
        var identity = IdentityOf(information);
        await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (identity is null)
            {
                return _known.Identity is null ? CameraMatch.Same : CameraMatch.Unproven;
            }

            if (_known.Identity is null)
            {
                await SaveAsync(_known with { Identity = identity }, cancellationToken).ConfigureAwait(false);
            }

            return _known.Identity == identity ? CameraMatch.Same : CameraMatch.Another;
        }
        finally
        {
            _work.Release();
        }
    }

    public async Task<string?> GetProfileAsync(CancellationToken cancellationToken)
    {
        await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadAsync(cancellationToken).ConfigureAwait(false);
            return _known.Profile;
        }
        finally
        {
            _work.Release();
        }
    }

    public async Task ChooseAsync(string? profile, CancellationToken cancellationToken)
    {
        await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (profile is not null && _known.Profile != profile)
            {
                await SaveAsync(_known with { Profile = profile }, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _work.Release();
        }
    }

    public async Task<IReadOnlyList<string>> GetDevicesAsync(CancellationToken cancellationToken)
    {
        await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadAsync(cancellationToken).ConfigureAwait(false);
            return _known.Devices;
        }
        finally
        {
            _work.Release();
        }
    }

    public async Task RememberAsync(IEnumerable<string> devices, CancellationToken cancellationToken)
    {
        await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var all = _known.Devices.Union(devices, StringComparer.Ordinal).Take(MostDevices).ToList();
            if (all.Count > _known.Devices.Count)
            {
                await SaveAsync(_known with { Devices = all }, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _work.Release();
        }
    }

    public async Task<CameraMatch> MatchAsync(OnvifCameraClient client, CancellationToken cancellationToken)
    {
        DeviceInformation? information = null;
        try
        {
            information = await client.GetInformationAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OnvifException ex) when (ex is not OnvifUnansweredException)
        {
        }

        return await MatchAsync(information, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ForgetIdentityAsync(CancellationToken cancellationToken)
    {
        await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!_read)
            {
                return false;
            }

            var before = _known;
            await SaveAsync(before with { Identity = null }, cancellationToken).ConfigureAwait(false);
            if (_unsaved)
            {
                _known = before;
            }

            return !_unsaved;
        }
        finally
        {
            _work.Release();
        }
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (storage is null)
        {
            return;
        }

        if (_unsaved)
        {
            await SaveAsync(_known, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            _known = await storage.GetBytesAsync(_key, cancellationToken).ConfigureAwait(false) is { Length: > 0 } bytes
                ? JsonSerializer.Deserialize(bytes, CameraMemoryJson.Default.RememberedCamera) ?? new RememberedCamera(null, [])
                : new RememberedCamera(null, []);
            _read = true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _read = false;
            WarnOnce(ex.Message);
        }
    }

    private async Task SaveAsync(RememberedCamera camera, CancellationToken cancellationToken)
    {
        _known = camera;
        if (storage is null || !_read)
        {
            return;
        }

        try
        {
            await storage.PutBytesAsync(_key, JsonSerializer.SerializeToUtf8Bytes(camera, CameraMemoryJson.Default.RememberedCamera),
                options: null, cancellationToken).ConfigureAwait(false);
            (_unsaved, _warned) = (false, false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _unsaved = true;
            WarnOnce(ex.Message);
        }
    }

    private void WarnOnce(string reason)
    {
        if (!_warned)
        {
            _warned = true;
            LogNoStorage(logger, reason);
        }
    }

    private static string? IdentityOf(DeviceInformation? information)
    {
        var serial = string.Concat((information?.Serial ?? "").Where(char.IsLetterOrDigit)).ToUpperInvariant();
        return serial.Any(c => c != '0') ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(serial)))[..32] : null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "What this instance remembers of its camera cannot be read or saved, so it lasts until the instance stops: {Reason}")]
    private static partial void LogNoStorage(ILogger logger, string reason);
}

[JsonSerializable(typeof(RememberedCamera))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class CameraMemoryJson : JsonSerializerContext;
