using AppleTvControlLibrary.Protocol;
using AwesomeAssertions;
using Reeve.Plugins.AppleTv.Links;
using Reeve.Plugins.AppleTv.Pairing;
using Reeve.Plugins.AppleTv.Support;
using Xunit;

namespace Reeve.Plugins.AppleTv.Tests;

public sealed class CompanionLinkTests
{
    private static AppleTvSettings Settings(LoopbackCompanion tv) =>
        new(LoopbackCompanion.Host, tv.Port, AppleTvSettings.DefaultAirPlayPort, "tv-1", "TV", tv.Credentials, null);

    private static Task<AppleTvSession> ConnectAsync(LoopbackCompanion tv) =>
        new AppleTvConnector().ConnectAsync(Settings(tv), CancellationToken.None);

    [Fact]
    public async Task A_session_knows_power_volume_and_apps_when_it_opens()
    {
        await using var tv = new LoopbackCompanion();

        await using var session = await ConnectAsync(tv);

        session.NowPlaying.Should().BeNull();
        session.Companion.Status.Should().Be(SystemStatus.Awake);
        session.Companion.Volume.Should().Be(25);
        session.Companion.KeyboardFocused.Should().BeFalse();
        session.Companion.Apps.Should().Contain("com.netflix.Netflix", "Netflix");
    }

    [Fact]
    public async Task An_Apple_TV_without_volume_or_app_list_still_opens()
    {
        await using var tv = new LoopbackCompanion { Capabilities = 0, ListsApps = false };

        await using var session = await ConnectAsync(tv);

        session.Companion.Volume.Should().BeNull();
        session.Companion.Apps.Should().BeEmpty();
    }

    [Fact]
    public async Task A_volume_event_with_unchanged_capabilities_reads_the_volume_again()
    {
        await using var tv = new LoopbackCompanion();
        await using var session = await ConnectAsync(tv);
        var signal = new Signal();
        session.Companion.Changed += signal.Raise;

        tv.Volume = 0.5;
        tv.Push("_iMC", new() { ["_mcF"] = tv.Capabilities });

        await signal.UntilAsync(() => session.Companion.Volume == 50, "the new volume");
    }

    [Fact]
    public async Task Commands_arrive_as_the_Apple_TV_expects_them()
    {
        await using var tv = new LoopbackCompanion { Capabilities = 0 };
        await using var session = await ConnectAsync(tv);
        var link = session.Companion;

        await link.PressAsync(HidCommand.Menu, TimeSpan.FromMilliseconds(1), CancellationToken.None);
        await link.ReleaseAsync(HidCommand.Wake, CancellationToken.None);
        await link.ControlMediaAsync(MediaControlCommand.Pause, CancellationToken.None);
        await link.SkipAsync(-10, CancellationToken.None);
        await link.SetVolumeAsync(50, CancellationToken.None);
        await link.LaunchAsync("com.netflix.Netflix", CancellationToken.None);

        tv.Received.Should().Equal(
            "_hidC _hBtS=1 _hidC=5", "_hidC _hBtS=2 _hidC=5", "_hidC _hBtS=2 _hidC=13", "_mcc _mcc=2", "_mcc _mcc=7 _skpS=-10",
            "_mcc _mcc=6 _vol=0.5", "_launchApp _bundleID=com.netflix.Netflix");
        (await link.EnterTextAsync("x", replace: true, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task A_command_the_Apple_TV_answers_with_an_error_is_refused_and_no_timeout()
    {
        await using var tv = new LoopbackCompanion { RefusedCommand = "_launchApp" };
        using var host = new ObservedHost();
        var config = new Dictionary<string, string>
        {
            ["host"] = "192.0.2.20",
            ["deviceId"] = "tv-1",
            ["companionCredentials"] = tv.Credentials.ToString(),
        };
        await using var plugin = new AppleTvPlugin(Guid.NewGuid(), config, host) { Connector = new LoopbackConnector(tv) };
        await plugin.StartAsync(CancellationToken.None);
        await host.OnlineAsync(true);

        var act = () => plugin.SendDeviceCommandAsync("tv-1", Commands.Source("Netflix"), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*refused the command*No request handler*");
    }

    private sealed class LoopbackConnector(LoopbackCompanion tv) : IAppleTvConnector
    {
        public Task<AppleTvSession> ConnectAsync(AppleTvSettings settings, CancellationToken cancellationToken) =>
            new AppleTvConnector().ConnectAsync(Settings(tv), cancellationToken);
    }

    [Fact]
    public async Task A_key_press_cut_off_before_the_answer_still_releases_the_key()
    {
        await using var tv = new LoopbackCompanion { Capabilities = 0, UnansweredCommand = "_hidC" };
        await using var session = await ConnectAsync(tv);
        using var caller = new CancellationTokenSource();

        var press = session.Companion.PressAsync(HidCommand.Up, TimeSpan.Zero, caller.Token);
        await tv.UntilReceivedAsync(1);
        await caller.CancelAsync();
        await tv.UntilReceivedAsync(2);

        tv.Received.Should().Equal("_hidC _hBtS=1 _hidC=1", "_hidC _hBtS=2 _hidC=1");
        await press.Awaiting(p => p).Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("tv-1")]
    [InlineData("tv-2")]
    public async Task Another_device_at_the_address_is_not_a_refused_pairing(string pairedWith)
    {
        await using var tv = new LoopbackCompanion();
        await using var paired = new LoopbackCompanion();
        var credentials = paired.Credentials;
        var act = () => new AppleTvConnector().ConnectAsync(Settings(tv) with
        {
            CompanionCredentials = new(credentials.Ltpk, credentials.Ltsk, System.Text.Encoding.UTF8.GetBytes(pairedWith), credentials.ClientId),
        }, CancellationToken.None);

        await act.Should().ThrowAsync<AppleTvUnreachableException>().WithMessage("*not the Apple TV this instance is paired with*address*");
    }

    [Fact]
    public async Task A_device_that_never_answers_the_pairing_is_not_blamed_on_wrong_PINs()
    {
        await using var mute = new LoopbackCompanion { AnswersPairing = false };

        var act = () => new AppleTvPairer().StartCompanionAsync(LoopbackCompanion.Host, mute.Port, CancellationToken.None);

        (await act.Should().ThrowAsync<AppleTvUnreachableException>().WithMessage("*does not answer the pairing*"))
            .Which.Message.Should().NotContain("wrong PINs");
    }

    [Fact]
    public async Task A_cut_off_key_press_does_not_wait_for_the_answer_to_the_release()
    {
        await using var tv = new LoopbackCompanion { Capabilities = 0, UnansweredCommand = "_hidC" };
        await using var session = await ConnectAsync(tv);
        using var caller = new CancellationTokenSource();
        var press = session.Companion.PressAsync(HidCommand.Up, TimeSpan.Zero, caller.Token);
        await tv.UntilReceivedAsync(1);
        var askedBeforeTheRelease = session.Companion.ReleaseAsync(HidCommand.Down, CancellationToken.None);
        await tv.UntilReceivedAsync(2);

        await caller.CancelAsync();

        (await Task.WhenAny(press, askedBeforeTheRelease)).Should().BeSameAs(press);
    }

    [Fact]
    public async Task A_connection_closed_while_the_PIN_is_shown_does_not_finish_the_pairing()
    {
        await using var tv = new LoopbackCompanion();
        await using var channel = await CompanionChannel.OpenAsync(LoopbackCompanion.Host, tv.Port, TimeSpan.FromSeconds(10), CancellationToken.None);
        await using var pairing = await AppleTvPairer.ShowPinAsync(channel, LoopbackCompanion.Host, tv.Port, CancellationToken.None);
        tv.Drop();
        await channel.Closed.WaitAsync(TimeSpan.FromSeconds(20));

        var act = () => pairing.FinishAsync(1234, CancellationToken.None);

        await act.Should().ThrowAsync<AppleTvUnreachableException>().WithMessage("*did not finish the pairing*");
    }

    [Fact]
    public async Task A_connection_closed_before_the_pairing_starts_is_no_wrong_PIN()
    {
        await using var tv = new LoopbackCompanion();
        await using var channel = await CompanionChannel.OpenAsync(LoopbackCompanion.Host, tv.Port, TimeSpan.FromSeconds(10), CancellationToken.None);
        channel.Connection.Fault(null);

        var act = () => AppleTvPairer.ShowPinAsync(channel, LoopbackCompanion.Host, tv.Port, CancellationToken.None);

        await act.Should().ThrowAsync<AppleTvUnreachableException>().WithMessage("*does not answer the pairing*");
    }

    [Fact]
    public async Task A_dropped_connection_closes_the_session()
    {
        await using var tv = new LoopbackCompanion();
        await using var session = await ConnectAsync(tv);

        tv.Drop();

        await session.Closed.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_refused_pairing_and_an_unreachable_Apple_TV_are_told_apart()
    {
        await using var refusing = new LoopbackCompanion { Refuses = true };
        await using var gone = new LoopbackCompanion();
        var settings = Settings(gone);
        await gone.DisposeAsync();

        var refused = () => ConnectAsync(refusing);
        var unreachable = () => new AppleTvConnector().ConnectAsync(settings, CancellationToken.None);

        await refused.Should().ThrowAsync<AppleTvPairingRefusedException>().WithMessage("*Companion*");
        await unreachable.Should().ThrowAsync<AppleTvUnreachableException>();
    }

    [Fact]
    public async Task AirPlay_that_does_not_answer_closes_the_Companion_link_too()
    {
        await using var tv = new LoopbackCompanion();
        await using var closed = new LoopbackCompanion();
        var port = closed.Port;
        await closed.DisposeAsync();

        var act = () => new AppleTvConnector().ConnectAsync(
            Settings(tv) with { AirPlayPort = port, AirPlayCredentials = tv.Credentials }, CancellationToken.None);

        await act.Should().ThrowAsync<AppleTvUnreachableException>().WithMessage("*AirPlay*");
    }

    [Fact]
    public async Task A_wrong_PIN_is_an_authentication_failure_and_a_refused_start_is_not()
    {
        await using var tv = new LoopbackCompanion();
        await using var busy = new LoopbackCompanion { Refuses = true };
        await using var pairing = await new AppleTvPairer().StartCompanionAsync(LoopbackCompanion.Host, tv.Port, CancellationToken.None);

        var wrong = () => pairing.FinishAsync(1234, CancellationToken.None);
        var refused = () => new AppleTvPairer().StartCompanionAsync(LoopbackCompanion.Host, busy.Port, CancellationToken.None);

        await wrong.Should().ThrowAsync<AppleTvControlLibrary.Auth.AuthenticationException>();
        await refused.Should().ThrowAsync<AppleTvUnreachableException>().WithMessage("*After several wrong PINs*");
    }
}
