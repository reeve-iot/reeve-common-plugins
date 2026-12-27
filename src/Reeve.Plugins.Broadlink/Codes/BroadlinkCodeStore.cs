using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Plugins.Broadlink.Codes;

internal sealed partial class BroadlinkCodeStore(IObjectStorage storage, Guid instanceId)
{
    public const int MaxCodes = 200;

    private readonly string key = $"codes/{instanceId:N}";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 _.\-]{0,63}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NameRegex();

    public static bool IsValidName(string? name) => name is not null && NameRegex().IsMatch(name);

    public async Task<SortedDictionary<string, byte[]>> LoadAsync(CancellationToken cancellationToken)
    {
        var codes = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var bytes = await storage.GetBytesAsync(key, cancellationToken).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0)
        {
            return codes;
        }

        var stored = JsonSerializer.Deserialize(bytes, BroadlinkStorageJson.Default.StoredCodes);
        foreach (var (name, code) in stored?.Codes ?? [])
        {
            codes[name] = Convert.FromBase64String(code);
        }

        return codes;
    }

    public Task SaveAsync(IReadOnlyDictionary<string, byte[]> codes, CancellationToken cancellationToken)
    {
        var stored = new StoredCodes
        {
            Codes = codes.ToDictionary(pair => pair.Key, pair => Convert.ToBase64String(pair.Value), StringComparer.Ordinal),
        };
        return storage.PutBytesAsync(
            key, JsonSerializer.SerializeToUtf8Bytes(stored, BroadlinkStorageJson.Default.StoredCodes), options: null, cancellationToken);
    }
}

internal sealed class StoredCodes
{
    public Dictionary<string, string> Codes { get; init; } = [];
}

[JsonSerializable(typeof(StoredCodes))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class BroadlinkStorageJson : JsonSerializerContext;
