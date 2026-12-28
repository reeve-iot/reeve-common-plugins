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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_calls_under_way_at_a_new_nonce_count_its_uses_together(bool stale)
    {
        var camera = new RenewingCamera(stale);
        using var http = new HttpClient(camera);
        var endpoint = new OnvifEndpoint("192.0.2.10", 80, "operator", Secret);
        var client = new OnvifSoapClient(http, endpoint, () => DateTimeOffset.UnixEpoch, answersHttpDigest: true);
        var ask = () => client.CallAsync(new OnvifCall(endpoint.DeviceService, new XElement("Ask")), CancellationToken.None);
        await ask();
        camera.Renew();

        await Task.WhenAll(ask(), ask());

        camera.Counts.Should().BeEquivalentTo(["00000001", "00000002"]);
    }

    private sealed class RenewingCamera(bool stale) : HttpMessageHandler
    {
        private readonly Lock _gate = new();
        private readonly TaskCompletionSource _bothRefused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string _nonce = "one";
        private int _refused;

        public List<string> Counts { get; } = [];

        public void Renew() => _nonce = "two";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sent = request.Headers.Authorization?.Parameter ?? "";
            var isAdmitted = sent.Contains($"nonce=\"{_nonce}\"");
            if (_nonce == "two")
            {
                lock (_gate)
                {
                    if (isAdmitted)
                    {
                        Counts.Add(sent[(sent.IndexOf("nc=", StringComparison.Ordinal) + 3)..][..8]);
                    }
                    else if (++_refused == 2)
                    {
                        _bothRefused.SetResult();
                    }
                }

                await _bothRefused.Task.WaitAsync(cancellationToken);
            }

            var response = new HttpResponseMessage(isAdmitted ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.Unauthorized)
            {
                RequestMessage = request,
                Content = new StringContent(
                    "<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\"><s:Body><Answer/></s:Body></s:Envelope>"),
            };
            if (!isAdmitted)
            {
                response.Headers.TryAddWithoutValidation("WWW-Authenticate",
                    $"Digest realm=\"camera\", nonce=\"{_nonce}\", qop=\"auth\"{(stale ? ", stale=true" : "")}");
            }

            return response;
        }
    }

    public enum Change
    {
        Opaque,
        Realm,
        CountFromOne,
        OneWrongRefusal,
    }

    [Theory]
    [InlineData(Change.Opaque, 0)]
    [InlineData(Change.Realm, 0)]
    [InlineData(Change.CountFromOne, 2)]
    [InlineData(Change.OneWrongRefusal, 2)]
    public async Task The_right_password_gets_back_in_although_the_camera_keeps_its_nonce(Change change, int refusals)
    {
        var camera = new KeepingCamera(countsStrictly: change is Change.CountFromOne or Change.OneWrongRefusal);
        using var http = new HttpClient(camera);
        var endpoint = new OnvifEndpoint("192.0.2.10", 80, "operator", Secret);
        var client = new OnvifCameraClient(
            new OnvifSoapClient(http, endpoint, () => DateTimeOffset.UnixEpoch, answersHttpDigest: true), endpoint, TimeSpan.FromSeconds(10));
        var ask = () => client.CallAsync(new OnvifCall(endpoint.DeviceService, new XElement("Ask")), CancellationToken.None);
        for (var call = 0; call < 3; call++)
        {
            await ask();
        }

        camera.Make(change);
        for (var refusal = 0; refusal < refusals; refusal++)
        {
            await ask.Should().ThrowAsync<OnvifAccessException>();
        }

        await ask.Should().NotThrowAsync();
        await ask.Should().NotThrowAsync();
    }

    private sealed class KeepingCamera(bool countsStrictly) : HttpMessageHandler
    {
        private string _realm = "camera";
        private string _opaque = "a";
        private int _counted;
        private bool _refusesOnce;

        public void Make(Change change)
        {
            (_realm, _opaque) = (change == Change.Realm ? "porch" : _realm, change == Change.Opaque ? "b" : _opaque);
            (_counted, _refusesOnce) = (change == Change.CountFromOne ? 0 : _counted, change == Change.OneWrongRefusal);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isOpen = (await request.Content!.ReadAsStringAsync(cancellationToken)).Contains("GetSystemDateAndTime");
            var admitted = isOpen || (request.Headers.Authorization is { Parameter: { } sent } && Admits(sent));
            if (!isOpen && request.Headers.Authorization is null)
            {
                _counted = 0;
            }

            var response = new HttpResponseMessage(admitted ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.Unauthorized)
            {
                RequestMessage = request,
                Content = new StringContent(
                    "<s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\"><s:Body><Answer/></s:Body></s:Envelope>"),
            };
            if (!admitted)
            {
                response.Headers.TryAddWithoutValidation("WWW-Authenticate",
                    $"Digest realm=\"{_realm}\", nonce=\"one\", opaque=\"{_opaque}\", qop=\"auth\"");
            }

            return response;
        }

        private bool Admits(string sent)
        {
            string Field(string name) => System.Text.RegularExpressions.Regex.Match(sent, $"(?<![a-z]){name}=\"?([^\",]*)").Groups[1].Value;
            if (_refusesOnce)
            {
                _refusesOnce = false;
                return false;
            }

            var expected = Hash($"{Hash($"operator:{_realm}:{Secret}")}:one:{Field("nc")}:{Field("cnonce")}:auth:{Hash($"POST:{Field("uri")}")}");
            if (Field("opaque") != _opaque || Field("response") != expected || (countsStrictly && Field("nc") != $"{_counted + 1:x8}"))
            {
                return false;
            }

            _counted++;
            return true;
        }

        private static string Hash(string text) => Convert.ToHexStringLower(
            System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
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
