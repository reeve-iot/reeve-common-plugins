using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.TpLink.Devices;
using Reeve.Plugins.TpLink.Discovery;

namespace Reeve.Plugins.TpLink;

internal sealed class DeviceMemory(IObjectStorage? storage, Guid instanceId, ILogger logger, TimeProvider clock)
{
    private static readonly TimeSpan Refresh = TimeSpan.FromDays(1);
    internal static readonly TimeSpan Forget = TimeSpan.FromDays(30);

    private readonly ConcurrentDictionary<string, FoundDevice> provenOverKlap = new(StringComparer.Ordinal);
    private readonly string prefix = $"devices/{instanceId:N}/";

    public FoundDevice? KnownOverKlap(string mac) => provenOverKlap.GetValueOrDefault(mac);

    public async Task<bool> WasServedAsync(string mac, CancellationToken cancellationToken)
    {
        if (storage is null)
        {
            return false;
        }

        try
        {
            return await LoadOneAsync(prefix + mac, cancellationToken).ConfigureAwait(false) is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[tplink] what is remembered about a device could not be read.");
            return false;
        }
    }

    public async Task<IReadOnlyList<FoundDevice>> LoadAsync(CancellationToken cancellationToken)
    {
        var devices = new List<FoundDevice>();
        if (storage is null)
        {
            return devices;
        }

        try
        {
            var keys = new List<string>();
            await foreach (var key in storage.ListKeysAsync(prefix, cancellationToken).ConfigureAwait(false))
            {
                keys.Add(key);
            }

            foreach (var key in keys)
            {
                if (await LoadOneAsync(key, cancellationToken).ConfigureAwait(false) is { } device)
                {
                    devices.Add(device);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[tplink] the remembered devices could not be read; only devices that answer now are served.");
        }

        return devices;
    }

    public async Task<DateTimeOffset?> SaveAsync(FoundDevice device, DateTimeOffset? savedAt, CancellationToken cancellationToken)
    {
        Note(device);
        var now = clock.GetUtcNow();
        if (storage is null || (savedAt is { } last && now - last < Refresh))
        {
            return savedAt;
        }

        try
        {
            var stored = new StoredDevice(
                device.Mac, device.EndPoint.Address.ToString(), device.EndPoint.Port, device.Speech, device.SpeaksKasa, device.LoginVersion, device.Model, now);
            await storage.PutBytesAsync(
                prefix + device.Mac, JsonSerializer.SerializeToUtf8Bytes(stored, DeviceMemoryJson.Default.StoredDevice), null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[tplink] {Model} could not be remembered for the next start.", device.Model);
        }

        return now;
    }

    private async Task<FoundDevice?> LoadOneAsync(string key, CancellationToken cancellationToken)
    {
        if (await storage!.GetBytesAsync(key, cancellationToken).ConfigureAwait(false) is not { Length: > 0 } bytes)
        {
            return null;
        }

        StoredDevice? stored;
        try
        {
            stored = JsonSerializer.Deserialize(bytes, DeviceMemoryJson.Default.StoredDevice);
        }
        catch (JsonException)
        {
            stored = null;
        }

        if (stored is null || clock.GetUtcNow() - stored.SeenAt > Forget
            || MacAddress.Normalise(stored.Mac) is not { } mac || !IPAddress.TryParse(stored.Address, out var address)
            || stored.Port is <= 0 or > IPEndPoint.MaxPort)
        {
            await storage.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            return null;
        }

        var device = new FoundDevice(mac, new IPEndPoint(address, stored.Port), stored.Speech, stored.SpeaksKasa, stored.LoginVersion, stored.Model);
        Note(device);
        return device;
    }

    private void Note(FoundDevice device)
    {
        if (device.Speech == DeviceSpeech.Klap)
        {
            provenOverKlap[device.Mac] = device;
        }
    }
}

internal sealed record StoredDevice(
    string Mac, string Address, int Port, DeviceSpeech Speech, bool SpeaksKasa, int LoginVersion, string Model, DateTimeOffset SeenAt);

[JsonSerializable(typeof(StoredDevice))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
internal sealed partial class DeviceMemoryJson : JsonSerializerContext;
