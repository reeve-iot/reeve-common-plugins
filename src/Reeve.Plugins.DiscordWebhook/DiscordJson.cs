using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Plugins.DiscordWebhook;

internal sealed record DiscordEmbed(
    string Title,
    string Description,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Color);

internal sealed record DiscordAllowedMentions(IReadOnlyList<string> Parse)
{
    // Discord pings nobody for an empty parse list, so text a device or a user wrote ("@everyone", "<@&role>")
    // reaches the channel as plain text.
    public static readonly DiscordAllowedMentions None = new([]);
}

internal sealed record DiscordEmbedPayload(
    string Username,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl,
    IReadOnlyList<DiscordEmbed> Embeds,
    [property: JsonPropertyName("allowed_mentions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DiscordAllowedMentions? AllowedMentions);

internal sealed record DiscordContentPayload(
    string Username,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl,
    string? Content,
    [property: JsonPropertyName("allowed_mentions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DiscordAllowedMentions? AllowedMentions);

internal static class DiscordPayload
{
    // Mentions are suppressed unless a caller asks otherwise. Only the SendMessage block can, when its author sets
    // AllowMentions; alerts carry device-controlled text and never do.
    public static JsonContent Create(
        string username, string? avatarUrl, string content, DiscordEmbed? embed, bool allowMentions = false)
    {
        var mentions = allowMentions ? null : DiscordAllowedMentions.None;
        return embed is not null
            ? JsonContent.Create(new DiscordEmbedPayload(username, avatarUrl, [embed], mentions), DiscordJson.Default.DiscordEmbedPayload)
            : JsonContent.Create(new DiscordContentPayload(username, avatarUrl, content, mentions), DiscordJson.Default.DiscordContentPayload);
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(DiscordEmbedPayload))]
[JsonSerializable(typeof(DiscordContentPayload))]
internal sealed partial class DiscordJson : JsonSerializerContext;
