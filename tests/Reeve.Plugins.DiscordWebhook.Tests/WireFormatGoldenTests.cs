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
        var config = new Dictionary<string, string> { ["WebhookUrl"] = "https://discord.test/api/webhooks/1/t" };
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
            ["WebhookUrl"] = "https://discord.test/api/webhooks/1/t",
            ["DisplayName"] = "",
            ["AvatarUrl"] = "",
        };

        var result = await DiscordWebhookPoster.PostAsync(new HttpClient(handler), config, Content, embedTitle, null, CancellationToken.None);

        result.Success.Should().BeTrue();
        handler.Body.Should().Be(PosterGolden[shape]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://cdn.test/a.png")]
    public async Task A_null_content_is_written_as_null(string? avatarUrl)
    {
        var body = await DiscordPayload.Create("Reeve", avatarUrl, null!, null).ReadAsStringAsync();

        body.Should().Be(avatarUrl is null ? NullContentGolden : NullContentAvatarGolden);
    }

    private const string NullContentGolden = @"{""username"":""Reeve"",""avatar_url"":null,""content"":null}";
    private const string NullContentAvatarGolden = @"{""username"":""Reeve"",""avatar_url"":""https://cdn.test/a.png"",""content"":null}";

    private static readonly IReadOnlyDictionary<string, string> PosterGolden = new Dictionary<string, string>
    {
        ["plain"] = @"{""username"":""Reeve"",""avatar_url"":null,""content"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok""}",
        ["plain-avatar"] = @"{""username"":""Reeve"",""avatar_url"":""https://cdn.test/a.png"",""content"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok""}",
        ["embed"] = @"{""username"":""Reeve"",""avatar_url"":null,""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok""}]}",
        ["embed-avatar"] = @"{""username"":""Reeve"",""avatar_url"":""https://cdn.test/a.png"",""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok""}]}",
        ["embed-color"] = @"{""username"":""Reeve"",""avatar_url"":null,""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""color"":65280}]}",
        ["embed-avatar-color"] = @"{""username"":""Reeve"",""avatar_url"":""https://cdn.test/a.png"",""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""color"":65280}]}",
        ["embed-color-zero"] = @"{""username"":""Reeve"",""avatar_url"":null,""embeds"":[{""title"":""Alert"",""description"":""h\u00E9 \u0022\u003Cb\u003E\u0022 \u0026 ok"",""color"":0}]}",
    };

    internal sealed class BodyCapture : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public string? ContentType { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            ContentType = request.Content.Headers.ContentType?.ToString();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
