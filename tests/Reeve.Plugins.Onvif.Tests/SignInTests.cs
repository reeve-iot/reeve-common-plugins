using System.Xml.Linq;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Onvif.Simulator;
using Reeve.Plugins.Shared.Onvif;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class SignInTests
{
    private const string Secret = "c0rrect horse";

    private static void ShouldKeepTheSecret(Rig rig, string secret)
    {
        rig.Simulator.Received.Should().OnlyContain(call => !call.Body.Contains(secret) && !(call.Authorization ?? "").Contains(secret));
        rig.Simulator.Received.Should().OnlyContain(call => !(call.Authorization ?? "").StartsWith("Basic"));
        rig.Host.LogLines.Should().NotContain(line => line.Contains(secret));
        (rig.Plugin.GetHealth().Message ?? "").Should().NotContain(secret);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5000)]
    [InlineData(9000)]
    [InlineData(-525600 * 20)]
    public async Task A_camera_with_a_wrong_clock_accepts_the_sign_in(int minutes)
    {
        await using var rig = await Rig.StartAsync(c => c.ClockOffset = TimeSpan.FromMinutes(minutes));

        await rig.UntilOnlineAsync();

        await rig.UntilHealthAsync(PluginHealthStatus.Healthy);
        ShouldKeepTheSecret(rig, Secret);
    }

    [Fact]
    public async Task A_clock_that_jumps_while_connected_costs_no_command()
    {
        await using var rig = await Rig.StartAsync();
        await rig.UntilOnlineAsync();
        rig.Simulator.Change(c => c.ClockOffset = TimeSpan.FromHours(-3));

        await rig.SendAsync(Rig.Camera, DeviceCommandValue.OpenEnum("camera.ptzPreset", "Garden"));

        rig.Simulator.Received.Last(call => call.Operation == "GotoPreset").Body.Should().Contain(">2<");
    }

    [Fact]
    public async Task A_refusal_is_tried_again_when_another_request_corrected_the_clock_meanwhile()
    {
        OnvifCameraClient? client = null;
        var refusals = 0;
        using var http = new HttpClient(new ScriptedCamera(async operation =>
        {
            if (operation == "GetSystemDateAndTime")
            {
                return "<GetSystemDateAndTimeResponse><UTCDateTime><Time><Hour>1</Hour><Minute>0</Minute><Second>0</Second></Time>"
                     + "<Date><Year>2030</Year><Month>1</Month><Day>1</Day></Date></UTCDateTime></GetSystemDateAndTimeResponse>";
            }

            if (refusals++ > 0)
            {
                return "<SystemRebootResponse/>";
            }

            await client!.ReadClockAsync(CancellationToken.None);
            return "<s:Fault><s:Code><s:Value>ter:NotAuthorized</s:Value></s:Code></s:Fault>";
        }));
        var endpoint = new OnvifEndpoint("192.0.2.10", 80, "operator", Secret);
        client = new OnvifCameraClient(new OnvifSoapClient(http, endpoint, () => DateTimeOffset.UnixEpoch), endpoint, TimeSpan.FromSeconds(10));

        await client.RestartAsync(CancellationToken.None);

        refusals.Should().Be(2);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task A_challenge_with_the_nonce_just_used_is_answered_only_when_it_is_stale(bool stale, int requests)
    {
        var camera = new ChallengingCamera(stale);
        using var http = new HttpClient(camera);
        var endpoint = new OnvifEndpoint("192.0.2.10", 80, "operator", Secret);
        var client = new OnvifSoapClient(http, endpoint, () => DateTimeOffset.UnixEpoch, answersHttpDigest: true);
        var ask = () => client.CallAsync(new OnvifCall(endpoint.DeviceService, new XElement("Ask")), CancellationToken.None);
        await ask.Should().ThrowAsync<OnvifAccessException>();
        camera.Requests.Should().Be(2);
        camera.Requests = 0;

        await ask.Should().ThrowAsync<OnvifAccessException>();

        camera.Requests.Should().Be(requests);
    }

    private sealed class ChallengingCamera(bool stale) : HttpMessageHandler
    {
        public int Requests { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized) { RequestMessage = request };
            response.Headers.TryAddWithoutValidation("WWW-Authenticate",
                $"Digest realm=\"camera\", nonce=\"one\", qop=\"auth\"{(stale ? ", stale=true" : "")}");
            return Task.FromResult(response);
        }
    }

    private sealed class ScriptedCamera(Func<string, Task<string>> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = XElement.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).Elements().Last();
            return new HttpResponseMessage
            {
                Content = new StringContent($"<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\"><s:Body>"
                    + $"{await answer(body.Elements().Single().Name.LocalName)}</s:Body></s:Envelope>"),
            };
        }
    }

    [Theory]
    [InlineData("MD5")]
    [InlineData("SHA-256")]
    public async Task A_camera_that_wants_http_digest_gets_it(string algorithm)
    {
        await using var rig = await Rig.StartAsync(c => (c.SignIn, c.DigestAlgorithm) = (SignInMode.HttpDigest, algorithm));
        await rig.UntilOnlineAsync();

        rig.Simulator.Report("motion", Say.Motion(true));

        await rig.UntilStateAsync<CameraDevice>(Rig.Camera, s => s.Motion is true, "motion");
        ShouldKeepTheSecret(rig, Secret);
    }

    [Fact]
    public async Task A_new_http_digest_nonce_after_a_restart_is_taken_up()
    {
        await using var rig = await Rig.StartAsync(c => c.SignIn = SignInMode.HttpDigest);
        await rig.UntilOnlineAsync();

        rig.Simulator.Restart();

        await rig.UntilSubscribedAsync(2);
        await rig.SendAsync(Rig.Camera, DeviceCommandValue.OpenEnum("camera.ptzPreset", "Gate"));
    }

    [Theory]
    [InlineData(SignInMode.MessageDigest)]
    [InlineData(SignInMode.HttpDigest)]
    [InlineData(SignInMode.HttpBasicOnly)]
    public async Task Wrong_credentials_and_a_camera_that_wants_the_password_itself_are_refused_without_telling_it(SignInMode mode)
    {
        const string wrong = "wr0ng-secret";
        await using var rig = await Rig.StartAsync(c => c.SignIn = mode, c =>
        {
            if (mode != SignInMode.HttpBasicOnly)
            {
                c[OnvifConfig.PasswordKey] = wrong;
            }
        });

        await rig.UntilHealthAsync(PluginHealthStatus.Degraded, "refuses the sign-in");

        rig.Host.Recorded.Discovered.Should().BeEmpty();
        rig.Simulator.Received.Count(call => call.Operation is "GetServices").Should().BeLessThanOrEqualTo(2);
        rig.Host.LogLines.Should().NotBeEmpty();
        ShouldKeepTheSecret(rig, wrong);
        ShouldKeepTheSecret(rig, Secret);
    }

    [Fact]
    public async Task A_camera_without_an_account_gets_no_security_header()
    {
        await using var rig = await Rig.StartAsync(c => (c.Username, c.Password) = (null, null));

        await rig.UntilOnlineAsync();

        rig.Simulator.Received.Should().OnlyContain(call => !call.Body.Contains("UsernameToken"));
        (await rig.Plugin.GetPlaneIngestAsync(Rig.Camera))!.Username.Should().BeNull();
    }
}
