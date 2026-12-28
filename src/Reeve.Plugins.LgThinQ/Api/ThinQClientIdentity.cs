using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Api;

internal sealed class ThinQClientIdentity(Guid instanceId, ISettingsStoreAccess settings, IPluginDataProtector protector, TimeProvider clock)
{
    private const string SettingKey = "lg-thinq-client-id";

    private readonly string owner = instanceId.ToString("N");

    public async Task<string?> FindAsync(CancellationToken ct)
    {
        var stored = await settings.WithSettingsStoreAsync(
            (store, token) => store.GetValueAsync(owner, SettingKey, ThinQJsonContext.Default.String, token), ct).ConfigureAwait(false);
        return stored is null ? null : Unprotect(stored);
    }

    public async Task<string> GetOrCreateAsync(CancellationToken ct)
    {
        if (await FindAsync(ct).ConfigureAwait(false) is { } known)
        {
            return known;
        }

        var created = $"reeve-{Guid.NewGuid():D}";
        var secret = Convert.ToBase64String(protector.Protect(Encoding.UTF8.GetBytes(created)));
        await settings.WithSettingsStoreAsync(
            (store, token) => store.SaveValueAsync(owner, SettingKey, secret, ThinQJsonContext.Default.String, clock.GetUtcNow(), token), ct)
            .ConfigureAwait(false);
        return created;
    }

    private string Unprotect(string stored)
    {
        try
        {
            return Encoding.UTF8.GetString(protector.Unprotect(Convert.FromBase64String(stored)));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            throw new ThinQIdentityException(ex);
        }
    }
}

internal sealed class ThinQIdentityException(Exception inner) : Exception(
    "The stored client id of this instance cannot be decrypted. LG warns that many clients can get the calls blocked, " +
    "so none is created in its place. Restore the encryption keys of Reeve; the plugin's README says what else is possible.", inner);

[JsonSerializable(typeof(string))]
internal sealed partial class ThinQJsonContext : JsonSerializerContext;
