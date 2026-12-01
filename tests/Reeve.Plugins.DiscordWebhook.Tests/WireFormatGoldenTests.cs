using System.Net;
using AwesomeAssertions;

namespace Reeve.Plugins.DiscordWebhook.Tests;

public sealed class WireFormatGoldenTests
{
    private const string Content = "hé \"<b>\" & ok";

    [Theory]
    [InlineData("plain", null, null, null)]
    [InlineData("plain-avatar", "https://cdn.test/a.png", null, null)]
    [InlineData("embed", null, "Alert", null)]
    [InlineData("embed-avatar", "https://cdn.test/a.png", "Alert", null)]
    [InlineData("embed-color", null, "Alert", 65280)]
    [InlineData("embed-avatar-color", "https://cdn.test/a.png", "Alert", 65280)]
    [InlineData("embed-color-zero", null, "Alert", 0)]
    public async Task Poster_sends_the_golden_bytes(
        string shape, string? avatarUrl, string? embedTitle, int? embedColor)
    {
        var handler = new BodyCapture();
        var config = new Dictionary<string, string> { ["WebhookUrl"] = "https://discord.com/api/webhooks/1/t" };
        if (avatarUrl is not null) config["AvatarUrl"] = avatarUrl;

        var result = await DiscordWebhookPoster.PostAsync(new HttpClient(handler), config, Content, embedTitle, embedColor, CancellationToken.None);

        result.Success.Should().BeTrue();
        handler.Body.Should().Be(PosterGolden[shape]);
        handler.ContentType.Should().Be("application/json; charset=utf-8");
    }

    [Theory]
    [InlineData("plain", null)]
    [InlineData("embed", "Alert")]
    public async Task Poster_sends_Reeve_and_a_null_avatar_url_for_an_empty_display_name_and_avatar_url(string shape, string? embedTitle)
    {
        var handler = new BodyCapture();
        var config = new Dictionary<string, string>
        {
            ["WebhookUrl"] = "https://discord.com/api/webhooks/1/t",
            ["DisplayName"] = "",
            ["AvatarUrl"] = "",
        };

        var result = await DiscordWebhookPoster.PostAsync(new HttpClient(handler), config, Content, embedTitle, null, CancellationToken.None);

        result.Success.Should().BeTrue();
        handler.Body.Should().Be(PosterGolden[shape]);
    }

    [Fact]
    public async Task Mentions_in_the_text_ping_nobody()
    {
        var handler = new BodyCapture();
        var config = new Dictionary<string, string> { ["WebhookUrl"] = "https://discord.com/api/webhooks/1/t" };

        var result = await DiscordWebhookPoster.PostAsync(
            new HttpClient(handler), config, "@everyone the door is open", null, null, CancellationToken.None);

        result.Success.Should().BeTrue();
        handler.Body.Should().EndWith(@",""allowed_mentions"":{""parse"":[]}}");
    }

    [Fact]
    public async Task Mentions_are_left_to_discord_only_when_asked()
    {
        var body = await DiscordPayload.Create("Reeve", null, "@here", null, allowMentions: true).ReadAsStringAsync();

        body.Should().NotContain("allowed_mentions");
    }

    [Theory]
    [InlineData("https://discord.com/api/webhooks/1/t", "https://discord.com/api/webhooks/1/t")]
    [InlineData("https://discord.com/api/webhooks/1/t?thread_id=123", "https://discord.com/api/webhooks/1/t?thread_id=123")]
    [InlineData("https://discord.com/api/webhooks/1/t?wait=true&thread_id=9", "https://discord.com/api/webhooks/1/t?wait=true&thread_id=9")]
    [InlineData("https://discord.com/api/v10/webhooks/1/t", "https://discord.com/api/v10/webhooks/1/t")]
    [InlineData("https://discord.com/api/webhooks/1/t/", "https://discord.com/api/webhooks/1/t/")]
    [InlineData("  https://ptb.discord.com/api/webhooks/1/t \n", "https://ptb.discord.com/api/webhooks/1/t")]
    [InlineData("https://Discord.com:443/API/Webhooks/1/t", "https://discord.com/API/Webhooks/1/t")]
    public async Task Poster_accepts_every_form_of_a_discord_webhook_url_and_posts_to_it(string stored, string posted)
    {
        var handler = new BodyCapture();
        var config = new Dictionary<string, string> { ["WebhookUrl"] = stored };

        var result = await DiscordWebhookPoster.PostAsync(new HttpClient(handler), config, Content, null, null, CancellationToken.None);

        result.Success.Should().BeTrue();
        handler.RequestUri!.ToString().Should().Be(posted);
    }

    [Theory]
    [InlineData("http://discord.com/api/webhooks/1/t")]
    [InlineData("https://discord.com.evil.test/api/webhooks/1/t")]
    [InlineData("https://discord.com/api/webhooks/1/t?wait=true#x")]
    [InlineData("https://discord.com/api/webhooks/1/t?redirect=https://evil.test")]
    [InlineData("https://discord.com/api/webhooks/1/t?thread_id=abc")]
    [InlineData("https://discord.com/api/webhooks/1/t?thread_id")]
    [InlineData("https://discord.com:8443/api/webhooks/1/t")]
    [InlineData("https://user:pw@discord.com/api/webhooks/1/t")]
    [InlineData("https://discord.com/api/webhooks/x/t")]
    [InlineData("https://discord.com/api/channels/1/messages")]
    [InlineData("https://example.com/api/webhooks/1/t")]
    public async Task Poster_refuses_a_stored_url_that_is_not_a_discord_webhook(string webhookUrl)
    {
        var handler = new BodyCapture();
        var config = new Dictionary<string, string> { ["WebhookUrl"] = webhookUrl };

        var result = await DiscordWebhookPoster.PostAsync(new HttpClient(handler), config, Content, null, null, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("nothing was posted");
        handler.Body.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://cdn.test/a.png")]
    public async Task A_null_content_is_written_as_null(string? avatarUrl)
    {
        var body = await DiscordPayload.Create("Reeve", avatarUrl, null!, null).ReadAsStringAsync();

        body.Should().Be(avatarUrl is null ? NullContentGolden : NullContentAvatarGolden);
    }

    private const string NullContentGolden = @"{""username"":""Reeve"",""avatar_url"":null,""content"":null,""allowed_mentions"":{""parse"":[]}}";
    private const string NullContentAvatarGolden = @"{""username"":""Reeve"",""avatar_url"":""https://cdn.test/a.png"",""content"":null,""allowed_mentions"":{""parse"":[]}}";

    private static readonly IReadOnlyDictionary<string, string> PosterGolden = new Dictionary<string, string>
    {
        ["plain"] = @"{""username"":""Reeve"",""avatar_url"":null,""content"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""allowed_mentions"":{""parse"":[]}}",
        ["plain-avatar"] = @"{""username"":""Reeve"",""avatar_url"":""https://cdn.test/a.png"",""content"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""allowed_mentions"":{""parse"":[]}}",
        ["embed"] = @"{""username"":""Reeve"",""avatar_url"":null,""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok""}],""allowed_mentions"":{""parse"":[]}}",
        ["embed-avatar"] = @"{""username"":""Reeve"",""avatar_url"":""https://cdn.test/a.png"",""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok""}],""allowed_mentions"":{""parse"":[]}}",
        ["embed-color"] = @"{""username"":""Reeve"",""avatar_url"":null,""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""color"":65280}],""allowed_mentions"":{""parse"":[]}}",
        ["embed-avatar-color"] = @"{""username"":""Reeve"",""avatar_url"":""https://cdn.test/a.png"",""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""color"":65280}],""allowed_mentions"":{""parse"":[]}}",
        ["embed-color-zero"] = @"{""username"":""Reeve"",""avatar_url"":null,""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""color"":0}],""allowed_mentions"":{""parse"":[]}}",
    };

    internal sealed class BodyCapture : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public string? ContentType { get; private set; }
        public Uri? RequestUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            ContentType = request.Content.Headers.ContentType?.ToString();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
