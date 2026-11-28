using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Plugins.DiscordWebhook;

internal sealed record DiscordEmbed(
    string Title,
    string Description,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Color);

internal sealed record DiscordEmbedPayload(
    string Username,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl,
    IReadOnlyList<DiscordEmbed> Embeds);

internal sealed record DiscordContentPayload(
    string Username,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl,
    string? Content);

internal static class DiscordPayload
{
    public static JsonContent Create(string username, string? avatarUrl, string content, DiscordEmbed? embed) =>
        embed is not null
            ? JsonContent.Create(new DiscordEmbedPayload(username, avatarUrl, [embed]), DiscordJson.Default.DiscordEmbedPayload)
            : JsonContent.Create(new DiscordContentPayload(username, avatarUrl, content), DiscordJson.Default.DiscordContentPayload);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(DiscordEmbedPayload))]
[JsonSerializable(typeof(DiscordContentPayload))]
internal sealed partial class DiscordJson : JsonSerializerContext;
