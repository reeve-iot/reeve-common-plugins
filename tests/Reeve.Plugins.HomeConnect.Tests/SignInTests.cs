using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HomeConnect.Tests;

public sealed class SignInTests
{
    private static void Expire(Rig rig) => rig.SavedConfig[HomeConnectSettings.AccessTokenExpiresKey] = "2020-01-01T00:00:00Z";

    [Fact]
    public async Task A_valid_access_token_is_used_without_a_refresh()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);

        rig.Simulator.Received.Should().NotContain(request => request.Path.StartsWith("/security/"));
    }

    [Fact]
    public async Task An_expired_access_token_is_renewed_once_and_the_new_sign_in_is_saved_as_a_secret()
    {
        await using var rig = await Rig.StartAsync(["Washer", "Dryer"], Expire);

        rig.Simulator.Count("POST", "/security/oauth/token").Should().Be(1);
        rig.SavedConfig[HomeConnectSettings.RefreshTokenKey].Should().Be(rig.Simulator.CurrentRefreshToken)
            .And.NotBe(HomeConnectSimulator.FirstRefreshToken);
        rig.Settings.SensitiveNames.Should().Contain(HomeConnectSettings.SecretKeys);
    }

    [Fact]
    public async Task A_sign_in_that_could_not_be_saved_is_saved_later()
    {
        await using var rig = await Rig.StartAsync(["Washer"], rig =>
        {
            Expire(rig);
            rig.Settings.RefuseWrites = true;
        }, connect: false);
        await rig.Until(() => rig.Simulator.StreamsOpened == 1
            && rig.Plugin.GetHealth().Message!.Contains("could not be saved"), "the failed save");

        rig.Settings.RefuseWrites = false;
        rig.Clock.Advance(HomeConnectPlugin.TickInterval);

        await rig.ConnectedAsync();
        rig.SavedConfig[HomeConnectSettings.RefreshTokenKey].Should().Be(rig.Simulator.CurrentRefreshToken);
    }

    [Fact]
    public async Task A_newer_sign_in_of_the_owner_is_not_overwritten()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        rig.SavedConfig[HomeConnectSettings.RefreshTokenKey] = "signed-in-again";
        rig.Simulator.RevokeAccessTokens();
        var stop = () => rig.Plugin.SendDeviceCommandAsync(
            rig.Id("Washer"), "setSetting", """{"setSetting":{"key":"BSH.Common.Setting.ChildLock","value":true}}""", CancellationToken.None);

        await stop.Should().ThrowAsync<InvalidOperationException>().WithMessage("*access token*not carried out*");
        await stop();

        rig.SavedConfig[HomeConnectSettings.RefreshTokenKey].Should().Be("signed-in-again");
    }

    [Fact]
    public async Task An_access_token_that_is_revoked_early_is_renewed()
    {
        await using var rig = await Rig.StartAsync(["Washer"]);
        rig.Simulator.RevokeAccessTokens();
        rig.Simulator.CutStreams();

        await rig.Until(() => rig.Simulator.StreamsOpened == 2, "the second stream");

        rig.Simulator.Count("POST", "/security/oauth/token").Should().Be(1);
    }

    [Theory]
    [InlineData("invalid_grant", 2)]
    [InlineData("invalid_client", 1)]
    public async Task A_refused_refresh_asks_for_a_new_sign_in_and_stops_asking(string refusal, int asked)
    {
        await using var rig = await Rig.StartAsync(["Washer"], rig =>
        {
            Expire(rig);
            rig.Simulator.RefreshAnswer = refusal;
        }, connect: false);
        await rig.Until(() => rig.Host.InMemoryIssueRegistry.OpenIssues.Count > 0, "the issue");

        rig.Host.InMemoryIssueRegistry.AssertIssueRaised(HomeConnectPlugin.SignInIssue);
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unhealthy);
        rig.Clock.Advance(TimeSpan.FromHours(5));
        rig.Clock.Advance(TimeSpan.FromHours(5));
        rig.Simulator.Count("POST", "/security/oauth/token").Should().Be(asked);
    }

    [Theory]
    [InlineData("unauthorized_client")]
    [InlineData("invalid_request")]
    [InlineData("temporarily_unavailable")]
    public async Task Any_other_refusal_of_a_refresh_is_tried_again(string refusal)
    {
        await using var rig = await Rig.StartAsync(["Washer"], rig =>
        {
            Expire(rig);
            rig.Simulator.RefreshAnswer = refusal;
        }, connect: false);
        await Awaiting.Eventually(() => rig.Plugin.GetHealth().Status > PluginHealthStatus.Healthy, "the refusal");
        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Degraded);

        rig.Simulator.RefreshAnswer = null;

        await rig.ConnectedAsync();
        rig.Host.InMemoryIssueRegistry.OpenIssues.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sign_in_another_replica_renewed_meanwhile_is_taken_over()
    {
        await using var rig = await Rig.StartAsync(["Washer"], rig =>
        {
            Expire(rig);
            rig.SavedConfig[HomeConnectSettings.RefreshTokenKey] = "used-by-another-replica";
            rig.Simulator.Fail = request =>
            {
                if (request.Path == "/security/oauth/token")
                {
                    rig.SavedConfig[HomeConnectSettings.RefreshTokenKey] = HomeConnectSimulator.FirstRefreshToken;
                    rig.Simulator.Fail = _ => null;
                }

                return null;
            };
        });

        rig.Host.InMemoryIssueRegistry.OpenIssues.Should().BeEmpty();
        rig.Simulator.Count("POST", "/security/oauth/token").Should().Be(2);
    }

    [Fact]
    public async Task A_busy_sign_in_server_is_left_alone_for_the_time_it_names()
    {
        var asked = new List<DateTimeOffset>();
        await using var rig = await Rig.StartAsync(["Washer"], rig =>
        {
            Expire(rig);
            rig.Simulator.Fail = request =>
            {
                if (request.Path != "/security/oauth/token")
                {
                    return null;
                }

                asked.Add(rig.Clock.GetUtcNow());
                return asked.Count == 1 ? new SimulatedError(429, "429", "10 token refreshes in 1 minute", RetryAfter: 300) : null;
            };
        });

        asked.Should().HaveCount(2);
        (asked[1] - asked[0]).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(300));
    }

    [Fact]
    public async Task An_unreachable_sign_in_server_is_asked_again()
    {
        await using var rig = await Rig.StartAsync(["Washer"], rig =>
        {
            Expire(rig);
            rig.Simulator.RefreshIsUnavailable = true;
        }, connect: false);
        await Awaiting.Eventually(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Degraded, "the failure");

        rig.Simulator.RefreshIsUnavailable = false;

        await rig.ConnectedAsync();
        rig.Host.InMemoryIssueRegistry.OpenIssues.Should().BeEmpty();
    }

    [Fact]
    public async Task No_secret_reaches_the_log_or_the_health()
    {
        await using var rig = await Rig.StartAsync(["Washer"], Expire);
        rig.Simulator.RevokeAccessTokens();
        rig.Simulator.RefreshAnswer = "invalid_grant";
        rig.Simulator.CutStreams();
        await rig.Until(() => rig.Plugin.GetHealth().Status == PluginHealthStatus.Unhealthy, "the refused sign-in");

        var written = string.Join('\n', rig.Logger.Lines.Append(rig.Plugin.GetHealth().Message));

        written.Should().NotContainAny(HomeConnectSimulator.ClientSecret, "refresh-token-", "access-token-");
    }

    [Theory]
    [InlineData(HomeConnectSettings.RefreshTokenKey, "sign in")]
    [InlineData(HomeConnectSettings.ClientSecretKey, "client secret")]
    [InlineData(HomeConnectSettings.RegionKey, "region")]
    public async Task A_missing_setting_is_named_and_nothing_starts(string key, string named)
    {
        await using var rig = await Rig.StartAsync(["Washer"], rig => rig.SavedConfig[key] = "", connect: false);

        rig.Plugin.GetHealth().Should().Match<PluginHealthReport>(health =>
            health.Status == PluginHealthStatus.NotConfigured && health.Message!.Contains(named));
        rig.Simulator.Received.Should().BeEmpty();
    }
}
