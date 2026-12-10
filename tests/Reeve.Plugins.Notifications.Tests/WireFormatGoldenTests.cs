using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Notifications;

namespace Reeve.Plugins.Notifications.Tests;

public sealed partial class WireFormatGoldenTests
{
    [GeneratedRegex("\"timestamp\":\"\\d{4}-\\d\\d-\\d\\dT\\d\\d:\\d\\d:\\d\\d(\\.\\d{1,7})?\\+00:00\"")]
    private static partial Regex TimestampPattern();

    [GeneratedRegex("\"(iat|exp)\":\\d+")]
    private static partial Regex JwtTimePattern();

    [Fact]
    public async Task Webhook_body_matches_the_golden_bytes()
    {
        var handler = new RequestCapture();
        var notifier = new WebhookNotifier(new TestHttpEgress(Factory(handler)), NullLogger.Instance);

        await notifier.SendAsync("https://hooks.test/x", "POST", "t\"<", "zażółć", "warning", CancellationToken.None);

        var masked = TimestampPattern().Replace(handler.Bodies.Single(), "\"timestamp\":\"<utc>\"");
        masked.Should().Be(WebhookGolden);
    }

    [Fact]
    public async Task Apns_request_and_jwt_match_the_golden_bytes()
    {
        var handler = new RequestCapture();
        var notifier = new ApnsNotifier(new TestHttpEgress(Factory(handler)), NullLogger.Instance);
        var devices = new List<PushDeviceInfo> { new() { Id = Guid.NewGuid(), Platform = "ios", Token = "ios-token" } };

        await notifier.SendAsync(ApnsNotifierTests.TestP8Key, "KEY123", "TEAM123", "com.example.app", devices, "t\"<", "zażółć");

        handler.Bodies.Single().Should().Be(ApnsGolden);
        var jwt = handler.Bearers.Single().Split('.');
        Decode(jwt[0]).Should().Be(JwtHeaderGolden);
        JwtTimePattern().Replace(Decode(jwt[1]), "\"$1\":<n>").Should().Be(JwtClaimsGolden);
    }

    private static string Decode(string segment)
    {
        var base64 = segment.Replace('-', '+').Replace('_', '/');
        return Encoding.UTF8.GetString(Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=')));
    }

    private static IHttpClientFactory Factory(HttpMessageHandler handler)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));
        return factory;
    }

    private sealed class RequestCapture : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public List<string> Bearers { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (request.Headers.Authorization is { Scheme: "Bearer" } auth) Bearers.Add(auth.Parameter!);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private const string WebhookGolden = @"{""title"":""t\u0022\u003C"",""message"":""za\u017C\u00F3\u0142\u0107"",""level"":""warning"",""timestamp"":""<utc>""}";
    private const string ApnsGolden = @"{""aps"":{""alert"":{""title"":""t\u0022\u003C"",""body"":""za\u017C\u00F3\u0142\u0107""},""badge"":1,""sound"":""default""}}";
    private const string JwtHeaderGolden = @"{""alg"":""ES256"",""kid"":""KEY123""}";
    private const string JwtClaimsGolden = @"{""iss"":""TEAM123"",""iat"":<n>,""exp"":<n>}";
}
