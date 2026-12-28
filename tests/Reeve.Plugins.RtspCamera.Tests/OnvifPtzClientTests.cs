using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using AwesomeAssertions;
using Reeve.Plugins.RtspCamera.Onvif;
using Reeve.Plugins.Shared.Onvif;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class OnvifPtzClientTests
{
    private static readonly XNamespace Wsse =
        "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    private static readonly XNamespace Wsu =
        "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
    private static readonly XNamespace Tt = "http://www.onvif.org/ver10/schema";

    private static readonly DateTimeOffset CameraTime = new(2026, 10, 19, 12, 20, 0, TimeSpan.Zero);

    private static readonly OnvifEndpoint Endpoint = new("198.51.100.5", 8899, "reeve", "s3cret pass");

    private static OnvifPtzClient Client(FakeOnvifCamera camera, OnvifEndpoint? endpoint = null, DateTimeOffset? now = null)
        => new(new HttpClient(camera), endpoint ?? Endpoint, () => now ?? CameraTime);

    [Fact]
    public async Task Reads_the_absolute_range_from_the_node_of_the_profile_that_has_pan_and_tilt()
    {
        var camera = new FakeOnvifCamera { Absolute = true };

        var range = await Client(camera).DescribeAsync(CancellationToken.None);

        range.Should().Be(new PtzRange(-1, 1, -0.5, 1));
        camera.Calls("GetNode").Single().Envelope.Descendants().Single(e => e.Name.LocalName == "NodeToken")
            .Value.Should().Be("ptz0");
    }

    [Fact]
    public async Task A_camera_that_only_moves_relatively_has_no_range()
    {
        var camera = new FakeOnvifCamera();

        (await Client(camera).DescribeAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_node_that_gains_an_absolute_space_is_found_on_the_next_call_and_then_kept()
    {
        var camera = new FakeOnvifCamera();
        var client = Client(camera);
        (await client.DescribeAsync(CancellationToken.None)).Should().BeNull();

        camera.Overrides["GetNode"] = "Gained-GetNode";

        (await client.DescribeAsync(CancellationToken.None)).Should().Be(new PtzRange(-1, 1, -1, 1));
        (await client.DescribeAsync(CancellationToken.None)).Should().Be(new PtzRange(-1, 1, -1, 1));
        camera.Calls("GetNode").Should().HaveCount(2, "a range, once found, is not asked for again");
    }

    [Fact]
    public async Task Aims_the_ptz_profile_at_a_point_of_the_generic_space()
    {
        var camera = new FakeOnvifCamera { Absolute = true };

        await Client(camera).AbsoluteMoveAsync(0.5, -0.25, CancellationToken.None);

        var move = camera.Calls("AbsoluteMove").Should().ContainSingle().Subject.Envelope;
        move.Descendants().Single(e => e.Name.LocalName == "ProfileToken").Value.Should().Be("profile_main");
        var panTilt = move.Descendants(Tt + "PanTilt").Single();
        ((double)panTilt.Attribute("x")!).Should().Be(0.5);
        ((double)panTilt.Attribute("y")!).Should().Be(-0.25);
        ((string)panTilt.Attribute("space")!).Should().Be(OnvifPtzClient.PositionGenericSpace);
    }

    [Fact]
    public async Task Refuses_to_aim_a_camera_without_a_position_and_sends_nothing()
    {
        var camera = new FakeOnvifCamera();

        var move = () => Client(camera).AbsoluteMoveAsync(0.5, 0, CancellationToken.None);

        await move.Should().ThrowAsync<OnvifException>().WithMessage("*no absolute*");
        camera.Calls("AbsoluteMove").Should().BeEmpty();
    }

    [Fact]
    public async Task Reads_where_the_camera_points_and_whether_it_moves()
    {
        var camera = new FakeOnvifCamera { Absolute = true };
        camera.Statuses.Enqueue("Absolute-GetStatus-Moving");
        camera.Statuses.Enqueue("Absolute-GetStatus-Idle");
        var client = Client(camera);

        (await client.GetStatusAsync(CancellationToken.None)).Should().Be(new PtzStatus(0.25, -0.5, true));
        (await client.GetStatusAsync(CancellationToken.None)).Should().Be(new PtzStatus(0.5, 0.2, false));
    }

    [Fact]
    public async Task A_status_without_a_position_is_unknown_not_zero()
    {
        var camera = new FakeOnvifCamera();

        (await Client(camera).GetStatusAsync(CancellationToken.None)).Should().Be(new PtzStatus(null, null, false));
    }

    [Fact]
    public async Task Calls_every_service_on_the_address_the_operator_typed_not_the_one_the_camera_advertises()
    {
        var camera = new FakeOnvifCamera { Absolute = true };

        await Client(camera).AbsoluteMoveAsync(0.1, 0, CancellationToken.None);

        camera.Requests.Select(r => r.Uri.Authority).Should().NotBeEmpty().And.OnlyContain(a => a == "198.51.100.5:8899");
        camera.Calls("GetProfiles").Single().Uri.AbsolutePath.Should().Be("/onvif/media_service");
        camera.Calls("AbsoluteMove").Single().Uri.AbsolutePath.Should().Be("/onvif/ptz_service");
    }

    [Theory]
    [InlineData("fe80::1", "http://[fe80::1]:8899/onvif/ptz_service")]
    [InlineData("camera.lan", "http://camera.lan:8899/onvif/ptz_service")]
    public void Rebases_a_relative_or_absolute_service_address_onto_any_kind_of_host(string host, string expected)
    {
        var endpoint = Endpoint with { Host = host };

        endpoint.Rebase(new Uri("http://192.0.2.40:80/onvif/ptz_service")).ToString().Should().Be(expected);
        endpoint.Rebase(new Uri("onvif/ptz_service", UriKind.Relative)).ToString().Should().Be(expected);
    }

    [Fact]
    public async Task Signs_with_a_digest_the_camera_can_verify_stamped_by_the_cameras_own_clock()
    {
        var camera = new FakeOnvifCamera { Absolute = true };

        await Client(camera, now: CameraTime - TimeSpan.FromMinutes(5)).AbsoluteMoveAsync(0.1, 0, CancellationToken.None);

        var token = camera.Calls("AbsoluteMove").Single().Envelope.Descendants(Wsse + "UsernameToken").Single();
        token.Element(Wsse + "Username")!.Value.Should().Be("reeve");
        var created = token.Element(Wsu + "Created")!.Value;
        DateTimeOffset.Parse(created, CultureInfo.InvariantCulture).Should().Be(CameraTime);

        var nonce = Convert.FromBase64String(token.Element(Wsse + "Nonce")!.Value);
        var expected = SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes(created), .. Encoding.UTF8.GetBytes("s3cret pass")]);
        token.Element(Wsse + "Password")!.Value.Should().Be(Convert.ToBase64String(expected));
        token.ToString().Should().NotContain("s3cret");
    }

    [Fact]
    public async Task An_http_digest_challenge_is_a_refusal_that_the_next_call_forgets()
    {
        var gate = new ChallengingGate(new FakeOnvifCamera { Absolute = true }) { Refuses = true };
        var client = new OnvifPtzClient(new HttpClient(gate), Endpoint, () => CameraTime);
        for (var refusal = 0; refusal < 3; refusal++)
        {
            await client.Invoking(c => c.DescribeAsync(CancellationToken.None)).Should().ThrowAsync<OnvifException>();
        }

        gate.Refuses = false;

        (await client.DescribeAsync(CancellationToken.None)).Should().NotBeNull();
        gate.Authorizations.Should().OnlyContain(sent => sent == null);
    }

    private sealed class ChallengingGate(HttpMessageHandler camera) : DelegatingHandler(camera)
    {
        public bool Refuses { get; set; }

        public List<string?> Authorizations { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorizations.Add(request.Headers.Authorization?.ToString());
            if (!Refuses)
            {
                return await base.SendAsync(request, cancellationToken);
            }

            var response = new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized) { RequestMessage = request };
            response.Headers.TryAddWithoutValidation("WWW-Authenticate", "Digest realm=\"camera\", nonce=\"one\", qop=\"auth\"");
            return response;
        }
    }

    [Fact]
    public async Task Never_reuses_a_nonce()
    {
        var camera = new FakeOnvifCamera { Absolute = true };
        var client = Client(camera);

        await client.AbsoluteMoveAsync(0.1, 0, CancellationToken.None);
        await client.AbsoluteMoveAsync(-0.1, 0, CancellationToken.None);

        camera.Requests.SelectMany(r => r.Envelope.Descendants(Wsse + "Nonce")).Select(n => n.Value)
            .Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Sends_no_security_header_for_a_camera_without_an_account()
    {
        var camera = new FakeOnvifCamera { Absolute = true };

        await Client(camera, Endpoint with { Username = null, Password = null })
            .AbsoluteMoveAsync(0.1, 0, CancellationToken.None);

        camera.Requests.SelectMany(r => r.Envelope.Descendants(Wsse + "Security")).Should().BeEmpty();
    }

    [Fact]
    public async Task Resolves_the_camera_once_and_then_only_moves()
    {
        var camera = new FakeOnvifCamera { Absolute = true };
        var client = Client(camera);

        await client.AbsoluteMoveAsync(0.1, 0, CancellationToken.None);
        await client.GetStatusAsync(CancellationToken.None);
        await client.AbsoluteMoveAsync(0, 0.1, CancellationToken.None);

        camera.Calls("GetCapabilities").Should().ContainSingle();
        camera.Calls("GetNode").Should().ContainSingle();
    }

    [Fact]
    public async Task Reports_the_cameras_refusal_in_its_own_words_and_asks_again_next_time()
    {
        var camera = new FakeOnvifCamera { Absolute = true };
        var client = Client(camera);
        await client.AbsoluteMoveAsync(0.1, 0, CancellationToken.None);
        camera.Overrides["AbsoluteMove"] = "Fault-NotAuthorized";

        var refused = () => client.AbsoluteMoveAsync(0.1, 0, CancellationToken.None);

        (await refused.Should().ThrowAsync<OnvifException>())
            .Which.Message.Should().Contain("ter:NotAuthorized").And.Contain("AbsoluteMove");

        camera.Overrides.Clear();
        await client.AbsoluteMoveAsync(0.1, 0, CancellationToken.None);
        camera.Calls("GetSystemDateAndTime").Should().HaveCount(2, "a refusal may be a clock that jumped");
        camera.Calls("GetCapabilities").Should().HaveCount(2, "or a profile that is gone");
    }

    [Fact]
    public async Task Turns_a_camera_that_does_not_answer_into_an_onvif_failure()
    {
        var camera = new FakeOnvifCamera { Unreachable = true };

        var describe = () => Client(camera).DescribeAsync(CancellationToken.None);

        (await describe.Should().ThrowAsync<OnvifException>()).Which.Message.Should().Contain("198.51.100.5:8899");
    }

    [Fact]
    public async Task Refuses_a_camera_whose_profiles_have_no_pan_and_tilt()
    {
        var camera = new FakeOnvifCamera { Absolute = true };
        camera.Overrides["GetProfiles"] = "GetProfiles-NoPtz";

        var describe = () => Client(camera).DescribeAsync(CancellationToken.None);

        await describe.Should().ThrowAsync<OnvifException>().WithMessage("*no profile*");
    }

    [Fact]
    public async Task Refuses_an_answer_that_brings_its_own_document_type()
    {
        var camera = new FakeOnvifCamera { Absolute = true };
        camera.Overrides["GetProfiles"] = "GetProfiles-DocumentType";

        var describe = () => Client(camera).DescribeAsync(CancellationToken.None);

        await describe.Should().ThrowAsync<OnvifException>().WithMessage("*no SOAP reply*");
    }

    [Fact]
    public async Task Lets_the_callers_own_cancellation_through()
    {
        var camera = new FakeOnvifCamera { Absolute = true };
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var move = () => Client(camera).AbsoluteMoveAsync(0.1, 0, cts.Token);

        await move.Should().ThrowAsync<OperationCanceledException>();
    }
}
