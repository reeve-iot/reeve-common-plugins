using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Plugins.MideaAc.Cloud;

namespace Reeve.Plugins.MideaAc.Tests.Cloud;

public class MideaNetHomePlusCloudTests
{
    private const ulong DeviceId = 987654321012345;

    private const string SyntheticToken =
        "aaaaaaaabbbbbbbbccccccccddddddddeeeeeeeeffffffff00000000111111112222222233333333444444445555555566666666777777778888888899999999";

    private const string SyntheticKey = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task It_logs_in_and_then_asks_for_the_token()
    {
        var handler = StubCloud();

        var tokens = await NewClient(handler).GetTokensAsync(DeviceId, CancellationToken.None);

        tokens.Should().HaveCount(1);
        tokens[0].Token.Should().Be(SyntheticToken);
        tokens[0].Key.Should().Be(SyntheticKey);

        handler.Paths.Should().StartWith(["/v1/user/login/id/get", "/v1/user/login", "/v1/iot/secure/getToken"]);
    }

    [Fact]
    public async Task Every_request_is_signed_and_carries_the_fields_the_api_requires()
    {
        var handler = StubCloud();

        await NewClient(handler).GetTokensAsync(DeviceId, CancellationToken.None);

        foreach (var body in handler.Bodies)
        {
            body.Should().ContainKeys("appId", "src", "format", "clientType", "language", "deviceId", "stamp", "sign");
            body["appId"].Should().Be("1017");
            body["src"].Should().Be("1017");
        }

        for (var i = 0; i < handler.Bodies.Count; i++)
        {
            var received = new Dictionary<string, string>(handler.Bodies[i], StringComparer.Ordinal);
            var signature = received["sign"];
            received.Remove("sign");

            MideaCloudSignature.Sign(handler.Paths[i], received)
                .Should().Be(signature, "the signature of request {0} must cover exactly the other fields", i);
        }
    }

    [Fact]
    public async Task The_session_id_from_login_is_sent_on_the_token_request()
    {
        var handler = StubCloud();

        await NewClient(handler).GetTokensAsync(DeviceId, CancellationToken.None);

        handler.Bodies[0].Should().NotContainKey("sessionId", "there is no session before logging in");
        handler.Bodies[2]["sessionId"].Should().Be("synthetic-session");
    }

    [Fact]
    public async Task When_the_first_byte_order_finds_nothing_the_other_one_is_tried()
    {
        var bigEndianUdpid = MideaCloudSignature.Udpid(DeviceId, littleEndian: false);
        var handler = StubCloud(tokenListUdpid: bigEndianUdpid);

        var tokens = await NewClient(handler).GetTokensAsync(DeviceId, CancellationToken.None);

        tokens.Should().ContainSingle();
        tokens[0].FromLittleEndianUdpid.Should().BeFalse();
        handler.Paths.Count(p => p == "/v1/iot/secure/getToken").Should().Be(2);
    }

    [Fact]
    public async Task A_token_list_entry_for_a_different_device_is_ignored()
    {
        var handler = StubCloud(tokenListUdpid: "ffffffffffffffffffffffffffffffff");

        var act = async () => await NewClient(handler).GetTokensAsync(DeviceId, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<MideaCloudException>();
        thrown.Which.Message.Should().Contain("both byte orders");
    }

    [Fact]
    public async Task The_retirement_error_code_is_surfaced_as_itself()
    {
        var handler = new StubHandler((path, _) =>
            Json("""{"errorCode":"3004","msg":"service has been discontinued"}"""));

        var act = async () => await NewClient(handler).GetTokensAsync(DeviceId, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<MideaCloudApiException>();
        thrown.Which.ErrorCode.Should().Be(3004);
        thrown.Which.EndpointRetired.Should().BeTrue();
    }

    [Fact]
    public async Task An_error_code_arriving_as_a_number_is_read_the_same_as_a_string()
    {
        var handler = new StubHandler((_, _) => Json("""{"errorCode":40001,"msg":"nope"}"""));

        var act = async () => await NewClient(handler).GetTokensAsync(DeviceId, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<MideaCloudApiException>();
        thrown.Which.ErrorCode.Should().Be(40001);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("1e12")]
    [InlineData("-9999999999")]
    [InlineData("\"1.5\"")]
    [InlineData("\"99999999999\"")]
    [InlineData("\"abc\"")]
    [InlineData("\"\"")]
    public async Task An_error_code_that_is_not_an_int_is_a_cloud_error_not_success(string code)
    {
        var handler = new StubHandler((_, _) => Json($$"""{"errorCode":{{code}},"msg":"odd"}"""));

        var act = async () => await NewClient(handler).GetTokensAsync(DeviceId, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<MideaCloudApiException>();
        thrown.Which.ErrorCode.Should().Be(MideaNetHomePlusCloud.UnreadableErrorCode);
    }

    [Fact]
    public async Task A_transport_failure_is_a_cloud_error_not_an_authentication_error()
    {
        var handler = new StubHandler((_, _) => throw new HttpRequestException("connection refused"));

        var act = async () => await NewClient(handler).GetTokensAsync(DeviceId, CancellationToken.None);

        (await act.Should().ThrowAsync<MideaCloudException>())
            .And.Should().NotBeOfType<Reeve.Plugins.MideaAc.Protocol.MideaAuthenticationException>();
    }

    [Fact]
    public async Task It_does_not_retry_a_failed_request()
    {
        var handler = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("boom"),
        });

        try
        {
            await NewClient(handler).GetTokensAsync(DeviceId, CancellationToken.None);
        }
        catch (MideaCloudException)
        {
        }

        handler.Paths.Should().HaveCount(1, "the frequency fuse lives one layer up; retrying here would defeat it");
    }

    [Fact]
    public void An_unknown_region_without_an_operator_account_is_refused_at_construction()
    {
        var act = () => new MideaNetHomePlusCloud(
            new HttpClient(new StubHandler((_, _) => Json("{}"))), "XX", null, null, NullLogger.Instance);

        act.Should().Throw<MideaCloudException>().WithMessage("*XX*");
    }

    [Fact]
    public async Task An_operator_account_replaces_the_shared_service_mailbox()
    {
        var handler = StubCloud();

        await new MideaNetHomePlusCloud(
                new HttpClient(handler), "DE", "operator@example.invalid", "secret", NullLogger.Instance)
            .GetTokensAsync(DeviceId, CancellationToken.None);

        handler.Bodies[0]["loginAccount"].Should().Be("operator@example.invalid");
        handler.Bodies.Should().NotContain(b => b.ContainsValue("secret"),
            "the password is only ever sent hashed");
    }

    [Fact]
    public async Task A_fetched_credential_never_appears_in_its_own_string_form()
    {
        var tokens = await NewClient(StubCloud()).GetTokensAsync(DeviceId, CancellationToken.None);

        var rendered = tokens[0].ToString();

        rendered.Should().NotContain(SyntheticToken).And.NotContain(SyntheticKey);
        rendered.Should().Contain("redacted");
    }

    private static MideaNetHomePlusCloud NewClient(StubHandler handler) =>
        new(new HttpClient(handler), "DE", null, null, NullLogger.Instance,
            () => new DateTimeOffset(2026, 7, 31, 10, 0, 0, TimeSpan.Zero));

    private static StubHandler StubCloud(string? tokenListUdpid = null)
    {
        var udpid = tokenListUdpid ?? MideaCloudSignature.Udpid(DeviceId, littleEndian: true);

        return new StubHandler((path, body) => path switch
        {
            "/v1/user/login/id/get" => Json("""{"errorCode":"0","result":{"loginId":"123456789"}}"""),
            "/v1/user/login" => Json("""{"errorCode":"0","result":{"sessionId":"synthetic-session"}}"""),
            "/v1/iot/secure/getToken" => Json(
                "{\"errorCode\":\"0\",\"result\":{\"tokenlist\":[{"
                + $"\"udpId\":\"{udpid}\",\"token\":\"{SyntheticToken}\",\"key\":\"{SyntheticKey}\""
                + "}]}}"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
    }

    private static HttpResponseMessage Json(string payload) =>
        new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<string, IReadOnlyDictionary<string, string>, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        public List<Dictionary<string, string>> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri!.Host.Should().Be(MideaNetHomePlusCloud.Host,
                "the manifest's hosts allow-list is written for exactly this host");
            request.Method.Should().Be(HttpMethod.Post);

            var raw = await request.Content!.ReadAsStringAsync(cancellationToken);
            var body = raw.Split('&')
                .Select(pair => pair.Split('=', 2))
                .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')), StringComparer.Ordinal);

            Paths.Add(request.RequestUri.AbsolutePath);
            Bodies.Add(body);

            return respond(request.RequestUri.AbsolutePath, body);
        }
    }
}
