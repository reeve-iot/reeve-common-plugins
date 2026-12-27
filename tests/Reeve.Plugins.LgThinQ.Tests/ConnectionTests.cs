using System.Text.Json.Nodes;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.LgThinQ.Api;
using Reeve.Plugins.LgThinQ.Simulator;

namespace Reeve.Plugins.LgThinQ.Tests;

public sealed class ConnectionTests
{
    private static readonly TimeSpan OneRefresh = TimeSpan.FromMinutes(61);

    [Fact]
    public async Task A_pushed_report_changes_only_what_it_names()
    {
        await using var rig = await Rig.StartedAsync("air_conditioner");
        var calls = rig.Cloud.Calls().Count;

        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse(
            """{"temperatureInUnits":[{"unit":"C","currentTemperature":23}],"airQualitySensor":{"PM2":31}}""")!);

        await rig.UntilStateAsync<ClimateDevice>(state => state.CurrentTemperature == 23, "the new temperature");
        rig.State<ClimateDevice>().Should().BeEquivalentTo(new { TargetTemperature = 19.0, Mode = "cool", CurrentHumidity = 40.0 });
        await rig.UntilStateAsync<SensorDevice>(state => state is { Pm25: 31, Pm10: 7 }, "the new reading", ":air");
        rig.Cloud.Calls().Should().HaveCount(calls);
    }

    [Fact]
    public async Task A_report_in_the_envelope_of_lgs_documentation_is_read_too()
    {
        await using var rig = await Rig.StartedAsync("washer");

        await rig.Cloud.Push.PublishAsync(new JsonObject
        {
            ["messageId"] = "m",
            ["event"] = new JsonObject
            {
                ["pushType"] = "DEVICE_STATUS",
                ["deviceId"] = rig.Appliance.Id,
                ["report"] = JsonNode.Parse(
                    """{"location":{"locationName":"MAIN"},"runState":{"currentState":"RINSING"},"timer":{"remainHour":1,"remainMinute":5}}"""),
            },
        }.ToJsonString());

        await rig.UntilStateAsync<ApplianceDevice>(state => state is { Phase: "rinsing", OperationalState: "running", RemainingTime: 3900 }, "rinsing");
    }

    [Theory]
    [InlineData("WRINKLE_CARE", "running")]
    [InlineData("FIRMWARE", "stopped")]
    public async Task A_state_only_lgs_documentation_names_has_an_operational_state(string wire, string expected)
    {
        await using var rig = await Rig.StartedAsync("washtower_dryer");

        await rig.Cloud.ReportAsync(rig.Appliance, new JsonObject { ["runState"] = new JsonObject { ["currentState"] = wire } });

        await rig.UntilStateAsync<ApplianceDevice>(state => state.OperationalState == expected && state.Phase == Lower(wire), wire);
    }

    private static string Lower(string wire) => wire.ToLowerInvariant();

    [Fact]
    public async Task An_error_of_a_washer_is_gone_with_the_next_report_without_it()
    {
        await using var rig = new Rig("washer");
        rig.Appliance.Profile["error"] = new JsonArray("WATER_DRAIN_ERROR");
        await rig.StartAsync();

        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse("""{"runState":{"currentState":"ERROR"},"error":"WATER_DRAIN_ERROR"}""")!);
        await rig.UntilStateAsync<ApplianceDevice>(state => state is { OperationalState: "error", Error: "water_drain_error" }, "the error");
        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse("""{"runState":{"currentState":"RUNNING"}}""")!);

        await rig.UntilStateAsync<ApplianceDevice>(state => state is { OperationalState: "running", Error: null }, "running again");
    }

    [Fact]
    public async Task A_notification_becomes_an_event_of_the_appliance()
    {
        await using var rig = await Rig.StartedAsync("washer");

        await rig.Cloud.NotifyAsync(rig.Appliance, "WASHING_IS_COMPLETE");

        await rig.Signal.UntilAsync(() => rig.Sink.DeviceEvents.Count == 1, "the event");
        var occurred = rig.Sink.DeviceEvents.Single();
        (occurred.DeviceSourceId, occurred.Event.Payload.Raw).Should().Be((rig.Source, "WASHING_IS_COMPLETE"));
    }

    [Fact]
    public async Task Every_start_uses_the_client_id_of_the_first()
    {
        await using var rig = await Rig.StartedAsync("hood");
        await rig.RestartAsync();
        await rig.StartAsync();

        rig.Cloud.Calls().Select(call => call.ClientId).Distinct().Should().ContainSingle();
        rig.Cloud.Push.ConnectedClient.Should().Be(rig.Cloud.Calls()[0].ClientId);
    }

    [Fact]
    public async Task A_client_id_that_cannot_be_decrypted_stops_the_instance_instead_of_creating_another()
    {
        await using var rig = new Rig("hood");
        rig.Settings.Values[$"{rig.InstanceId:N}/lg-thinq-client-id"] = Convert.ToBase64String("other key"u8);
        await rig.Plugin.StartAsync(CancellationToken.None);

        await rig.Signal.UntilAsync(() => rig.Health.Status == PluginHealthStatus.Unhealthy, "the refusal");

        rig.Health.Message.Should().Contain("cannot be decrypted");
        rig.Cloud.Calls().Should().BeEmpty();
    }

    [Fact]
    public async Task The_token_the_api_key_and_the_client_id_appear_in_no_log_line_and_no_stored_value()
    {
        await using var rig = await Rig.StartedAsync("washer");
        rig.Cloud.ErrorFor = _ => "1103";
        await rig.PassAsync(OneRefresh, () => rig.Health.Status == PluginHealthStatus.Unhealthy, "the refused token");

        var secrets = new[] { SimulatedThinQCloud.AccessToken, SimulatedThinQCloud.ApiKey, rig.Cloud.Calls()[0].ClientId, "PRIVATE KEY" };
        var written = rig.Host.Log.Lines.Concat(rig.Settings.Values.Values.Select(value => $"{value}")).Append(rig.Health.Message!);
        written.Should().NotContain(line => secrets.Any(secret => line.Contains(secret, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("ApiKey", "", "API key")]
    [InlineData("AccessToken", "", "access token")]
    [InlineData("", "forbidden", "points to the API key")]
    public async Task A_refused_api_key_is_told_apart_from_a_refused_token(string wrongField, string error, string named)
    {
        await using var rig = new Rig("hood");
        rig.Cloud.ErrorFor = _ => error.Length > 0 ? error : null;
        rig.Config[wrongField] = "wrong-secret";
        await using var plugin = rig.Create(rig.Host);
        await plugin.StartAsync(CancellationToken.None);

        await rig.Signal.UntilAsync(() => plugin.GetHealth().Status == PluginHealthStatus.Unhealthy, "the refusal");

        plugin.GetHealth().Message.Should().Contain(named).And.NotContain("wrong-secret");
        rig.Host.Log.Lines.Should().NotContain(line => line.Contains("wrong-secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_used_up_call_limit_pauses_every_call_for_an_hour()
    {
        await using var rig = await Rig.StartedAsync("washer");
        rig.Cloud.ErrorFor = _ => "1306";
        await rig.PassAsync(OneRefresh, () => rig.Health.Status == PluginHealthStatus.Degraded, "the call limit");
        rig.Health.Message.Should().Contain("number of API calls").And.Contain("60 min");
        var calls = rig.Cloud.Calls().Count;
        rig.Cloud.ErrorFor = _ => null;

        await rig.StepAsync(TimeSpan.FromMinutes(50));
        await rig.StepAsync(TimeSpan.Zero);
        rig.Cloud.Calls().Should().HaveCount(calls);

        await rig.PassAsync(TimeSpan.FromMinutes(11), () => rig.Health.Status == PluginHealthStatus.Healthy, "the calls again");
    }

    [Fact]
    public async Task An_appliance_lg_has_lost_is_offline_until_it_reports_again()
    {
        await using var rig = new Rig("washer", "hood");
        rig.Appliance.Connected = false;
        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Signal.UntilAsync(() => rig.Health.Status == PluginHealthStatus.Healthy && rig.Cloud.Push.ConnectedClient is not null, "a healthy instance");

        rig.Sink.AvailabilityChanges.Should().ContainSingle().Which.Should().BeEquivalentTo(new { DeviceSourceId = rig.Source, Online = false });
        rig.Sink.Discovered.Should().Contain(device => device.SourceId == rig.Source);

        rig.Appliance.Connected = true;
        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse("""{"timer":{"remainMinute":44}}""")!);
        await rig.Signal.UntilAsync(() => rig.Cloud.Push.Acknowledged == 1, "the report taken");
        await rig.PassAsync(TimeSpan.FromMinutes(2), () => rig.Sink.CanonicalStateChanges.Any(change => change.DeviceSourceId == rig.Source), "the washer again");
        rig.State<ApplianceDevice>().Online.Should().BeTrue();
    }

    [Fact]
    public async Task Devices_stay_online_through_one_failed_refresh_and_go_offline_when_the_push_connection_is_gone_too()
    {
        await using var rig = await Rig.StartedAsync("hood");
        rig.Cloud.Unreachable = true;
        await rig.PassAsync(OneRefresh, () => rig.Health.Status == PluginHealthStatus.Degraded, "the failed refresh");
        rig.Sink.AvailabilityChanges.Should().BeEmpty();

        rig.Cloud.Push.RefuseConnections = true;
        rig.Cloud.Push.DropConnection();
        await rig.UntilLoggedAsync("the push connection could not be opened");
        await rig.PassAsync(TimeSpan.FromMinutes(2), () => rig.Sink.AvailabilityChanges.Count == 2, "both devices offline");

        rig.Cloud.Unreachable = false;
        rig.Cloud.Push.RefuseConnections = false;
        var published = rig.Sink.CanonicalStateChanges.Count;
        await rig.PassAsync(TimeSpan.FromHours(2), () => rig.Sink.CanonicalStateChanges.Count >= published + 2, "both devices again");
    }

    [Fact]
    public async Task A_connection_that_lasted_is_opened_again_at_once_and_delivers_what_was_missed_without_new_calls()
    {
        await using var rig = await Rig.StartedAsync("hood");
        await rig.StepAsync(TimeSpan.FromMinutes(59));
        await rig.StepAsync(TimeSpan.FromMinutes(2));
        await rig.StepAsync(TimeSpan.Zero);
        var calls = rig.Cloud.Calls().Count;
        rig.Cloud.Push.DropConnection();
        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse("""{"ventilation":{"fanSpeed":4}}""")!);

        await rig.UntilStateAsync<FanDevice>(state => state.Percent == 80, "the missed report");
        rig.Cloud.Calls().Should().HaveCount(calls);
        await rig.Signal.UntilAsync(() => rig.Health.Status == PluginHealthStatus.Healthy, "a healthy instance");
    }


    [Fact]
    public async Task A_push_session_lg_has_forgotten_makes_the_plugin_read_every_state_again()
    {
        await using var rig = await Rig.StartedAsync("hood");
        await rig.StepAsync(TimeSpan.FromMinutes(61));
        await rig.StepAsync(TimeSpan.Zero);
        rig.Cloud.Push.ForgetSessions();
        rig.Appliance.State["ventilation"]!["fanSpeed"] = 3;
        rig.Cloud.Push.DropConnection();
        await rig.Signal.UntilAsync(() => rig.Cloud.Push.Connections == 2, "the second connection");

        await rig.PassAsync(TimeSpan.FromMinutes(16), () => rig.State<FanDevice>().Percent == 60, "the state read again");
        rig.CallsTo("/certificate").Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_server_that_accepts_and_drops_is_asked_ever_less_often_and_named_in_the_health(bool forgetsSessions)
    {
        await using var rig = new Rig("hood");
        rig.Cloud.Push.DropAfterSubscribing = true;
        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Signal.UntilAsync(() => rig.Health.Message?.Contains("closed the connection", StringComparison.Ordinal) == true, "the closed connection in the health");
        rig.Health.Message.Should().NotContain("same client id");
        rig.Health.Status.Should().Be(PluginHealthStatus.Degraded);

        for (var minute = 0; minute < 120; minute++)
        {
            if (forgetsSessions)
            {
                rig.Cloud.Push.ForgetSessions();
            }

            await rig.StepAsync(TimeSpan.FromMinutes(1));
            await rig.Signal.UntilAsync(
                () => rig.Host.Log.Lines.Count(line => line.Contains("connection was closed", StringComparison.Ordinal)) == rig.Cloud.Push.Connections,
                "every connection seen as closed");
        }

        rig.Cloud.Push.Connections.Should().BeInRange(2, 12);
        rig.CallsTo("/state").Should().BeLessThan(16);
        rig.Health.Should().BeEquivalentTo(new { Status = PluginHealthStatus.Degraded });
        rig.Health.Message.Should().Contain("same client id");
        rig.Host.Log.Lines.Should().Contain(line => line.Contains("same client id", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_certificate_refused_for_a_day_is_replaced_once()
    {
        await using var rig = await Rig.StartedAsync("hood");
        rig.Cloud.Push.RefuseConnections = true;
        rig.Cloud.Push.DropConnection();
        await rig.UntilLoggedAsync("the push connection was closed");
        for (var hour = 0; hour < 23; hour++)
        {
            await rig.StepAsync(TimeSpan.FromHours(1));
        }

        await rig.StepAsync(TimeSpan.Zero);
        rig.CallsTo("/certificate").Should().Be(1);
        for (var hour = 0; hour < 10; hour++)
        {
            await rig.StepAsync(TimeSpan.FromHours(1));
        }

        await rig.StepAsync(TimeSpan.Zero);
        rig.CallsTo("/certificate").Should().Be(2);
    }


    [Fact]
    public async Task A_push_server_outside_lgs_domains_is_not_contacted_and_the_appliances_are_still_read()
    {
        await using var rig = new Rig("hood") { IsPushServer = ThinQRegions.IsPushServer };
        await rig.Plugin.StartAsync(CancellationToken.None);

        await rig.Signal.UntilAsync(() => rig.Health.Status == PluginHealthStatus.Degraded && rig.Sink.CanonicalStateChanges.Count > 0, "the refused server");

        rig.Health.Message.Should().Contain("localhost").And.Contain("only at each refresh");
        rig.Cloud.Push.Connections.Should().Be(0);
        rig.CallsTo("/client").Should().Be(0);
    }

    [Theory]
    [InlineData("mqtts://a3phael99lf879-ats.iot.us-west-2.amazonaws.com:8883", true)]
    [InlineData("mqtts://example-ats.iot.eu-west-1.amazonaws.com:8883", true)]
    [InlineData("mqtts://example.ats.iot.cn-north-1.amazonaws.com.cn:8883", true)]
    [InlineData("mqtts://push.lgthinq.com", true)]
    [InlineData("mqtts://example-ats.iot.us-west-2.amazonaws.com.evil.example:8883", false)]
    [InlineData("mqtts://bucket.s3.us-west-2.amazonaws.com", false)]
    [InlineData("mqtts://evil-lgthinq.com", false)]
    [InlineData("mqtts://a.iot.us-west-2.amazonaws.com@evil.example", false)]
    [InlineData("mqtts://192.0.2.1:8883", false)]
    public void Only_aws_iot_and_lgs_own_domain_count_as_push_servers(string address, bool expected) =>
        ThinQRegions.IsPushServer(new Uri(address)).Should().Be(expected);

    [Fact]
    public async Task Without_the_push_connection_the_instance_is_degraded_and_still_reads_on_schedule()
    {
        await using var rig = new Rig("hood");
        rig.Cloud.Push.RefuseConnections = true;
        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Signal.UntilAsync(() => rig.Health.Status == PluginHealthStatus.Degraded && rig.Sink.CanonicalStateChanges.Count > 0, "the missing push connection");
        rig.Health.Message.Should().Contain("only at each refresh");

        rig.Appliance.State["ventilation"]!["fanSpeed"] = 2;
        await rig.PassAsync(OneRefresh, () => rig.State<FanDevice>().Percent == 40, "the state at the next refresh");
    }


    [Fact]
    public async Task Event_subscriptions_are_renewed_before_they_run_out_and_a_failed_renewal_is_tried_again_within_the_hour()
    {
        await using var rig = await Rig.StartedAsync("hood");
        rig.CallsTo("/event/").Should().Be(1);
        rig.Cloud.ErrorFor = call => call.Path.StartsWith("/event/", StringComparison.Ordinal) ? "2214" : null;

        await rig.PassAsync(TimeSpan.FromHours(12.1), () => rig.CallsTo("/event/") == 2, "the failed renewal");
        rig.Cloud.ErrorFor = _ => null;
        await rig.PassAsync(TimeSpan.FromHours(1.1), () => rig.CallsTo("/event/") == 3, "the next try");
        rig.CallsTo("/push/").Should().Be(1);
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("2000")]
    public async Task One_appliance_whose_profile_fails_on_lgs_side_does_not_hold_up_the_others(string error)
    {
        await using var rig = new Rig("washer", "hood");
        rig.Cloud.ErrorFor = call => call.Path == $"/devices/{rig.Appliance.Id}/profile" ? error : null;
        await rig.Plugin.StartAsync(CancellationToken.None);

        await rig.Signal.UntilAsync(() => rig.Sink.CanonicalStateChanges.Any(change => change.State is FanDevice)
            && rig.Health.Message?.Contains(rig.Appliance.Alias, StringComparison.Ordinal) == true, "the hood and the name of the washer in the health");
        rig.Health.Status.Should().Be(PluginHealthStatus.Degraded);
        rig.Cloud.ErrorFor = _ => null;
        await rig.PassAsync(TimeSpan.FromMinutes(16), () => rig.Sink.CanonicalStateChanges.Any(change => change.State is ApplianceDevice), "the washer soon after");
    }

    [Theory]
    [InlineData("unreadable", 1)]
    [InlineData("2000", 1)]
    [InlineData("unreadable", 3)]
    public async Task Appliances_whose_profile_keeps_failing_cost_the_others_nothing_in_any_refresh(string error, int failing)
    {
        await using var rig = new Rig([.. new[] { "washer", "air_purifier", "dehumidifier" }.Take(failing), "hood"]);
        var broken = rig.Cloud.Appliances.Take(failing).ToList();
        var hood = rig.Cloud.Appliances[^1];
        rig.Cloud.PublishesReports = false;
        rig.Cloud.ErrorFor = call => broken.Exists(appliance => call.Path == $"/devices/{appliance.Id}/profile") ? error : null;
        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Signal.UntilAsync(() => rig.Sink.CanonicalStateChanges.Any(change => change.State is FanDevice), "the hood");

        for (var hour = 1; hour <= 30; hour++)
        {
            await rig.StepAsync(TimeSpan.FromMinutes(61));
        }

        rig.CallsTo($"/devices/{hood.Id}/state").Should().BeGreaterThanOrEqualTo(30);
        rig.CallsTo($"/event/{hood.Id}").Should().BeGreaterThanOrEqualTo(3);
        rig.CallsTo($"/devices/{broken[0].Id}/profile").Should().BeInRange(20, 40);
        foreach (var appliance in broken)
        {
            rig.Health.Message.Should().Contain(appliance.Alias);
        }

        hood.State["ventilation"]!["fanSpeed"] = 4;
        await rig.StepAsync(TimeSpan.FromMinutes(61));
        ((FanDevice)rig.Sink.CanonicalStateChanges.Last(change => change.State is FanDevice).State).Percent.Should().Be(80);
    }

    [Theory]
    [InlineData("/state", "2000")]
    [InlineData("/state", "unreadable")]
    [InlineData("/push/", "2000")]
    public async Task An_appliance_whose_other_calls_keep_failing_is_named_and_costs_the_others_nothing(string path, string error)
    {
        await using var rig = new Rig("washer", "hood");
        rig.Cloud.ErrorFor = call => call.Path.Contains(path, StringComparison.Ordinal) && call.Path.Contains(rig.Appliance.Id, StringComparison.Ordinal) ? error : null;
        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Signal.UntilAsync(() => rig.Health.Message?.Contains(rig.Appliance.Alias, StringComparison.Ordinal) == true, "the washer in the health");
        var hood = rig.Cloud.Appliances[1];
        for (var hour = 1; hour <= 5; hour++)
        {
            await rig.StepAsync(TimeSpan.FromMinutes(61));
        }

        rig.Health.Message.Should().Contain(rig.Appliance.Alias).And.NotContain(hood.Alias);
        rig.CallsTo($"/devices/{hood.Id}/state").Should().BeGreaterThanOrEqualTo(6);
        rig.Cloud.ErrorFor = _ => null;
        await rig.PassAsync(TimeSpan.FromMinutes(61), () => rig.Health.Status == PluginHealthStatus.Healthy, "a healthy instance once it answers");
        rig.Sink.CanonicalStateChanges.Should().Contain(change => change.DeviceSourceId == rig.Source);
    }

    [Fact]
    public async Task After_one_closed_connection_the_instance_is_healthy_again_and_says_how_often_it_was_closed()
    {
        await using var rig = await Rig.StartedAsync("hood");
        rig.Cloud.Push.DropConnection();
        await rig.Signal.UntilAsync(() => rig.Health.Status == PluginHealthStatus.Degraded, "the closed connection");
        await rig.PassAsync(TimeSpan.FromMinutes(2), () => rig.Cloud.Push.Connections == 2, "the second connection");
        await rig.StepAsync(TimeSpan.Zero);

        rig.Health.Status.Should().Be(PluginHealthStatus.Healthy);
        rig.Health.Message.Should().Contain("closed 1 time(s) in the last hour").And.NotContain("client id");
        await rig.StepAsync(TimeSpan.FromMinutes(61));
        rig.Health.Message.Should().NotContain("closed");
    }

    [Fact]
    public async Task After_an_outage_the_instance_is_healthy_as_soon_as_it_is_connected()
    {
        await using var rig = await Rig.StartedAsync("hood");
        rig.Cloud.Push.RefuseConnections = true;
        rig.Cloud.Push.DropConnection();
        await rig.Signal.UntilAsync(() => rig.Health.Status == PluginHealthStatus.Degraded, "the closed connection");
        await rig.PassAsync(TimeSpan.FromMinutes(2), () => rig.Health.Message?.Contains("is down", StringComparison.Ordinal) == true, "the refusal");

        rig.Cloud.Push.RefuseConnections = false;
        await rig.PassAsync(TimeSpan.FromMinutes(10), () => rig.Health.Status == PluginHealthStatus.Healthy, "a healthy instance");
        rig.Cloud.Push.ConnectedClient.Should().NotBeNull();
    }

    [Fact]
    public async Task An_unexpected_failure_starts_the_connection_again_ever_less_often()
    {
        await using var rig = await Rig.StartedAsync("hood");
        rig.Host.Events.Broken = true;
        rig.Appliance.State["ventilation"]!["fanSpeed"] = 2;
        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);
        await rig.Signal.UntilAsync(() => rig.Restarts == 1, "the first failure");

        for (var minute = 0; minute < 60; minute++)
        {
            var before = rig.Waits;
            rig.Clock.Advance(TimeSpan.FromMinutes(1));
            rig.Plugin.Wake();
            await rig.Signal.UntilAsync(() => rig.Waits > before, "the worker waiting again");
        }

        rig.Restarts.Should().BeInRange(4, 7);
        rig.Host.Events.Broken = false;
        await rig.PassAsync(TimeSpan.FromHours(1.1), () => rig.State<FanDevice>().Percent == 40, "the state once the host takes it");
    }

    [Fact]
    public async Task An_error_of_one_drum_is_gone_with_its_next_report_and_stays_on_the_other()
    {
        await using var rig = new Rig("washer");
        rig.Appliance.Profile["error"] = new JsonArray("WATER_DRAIN_ERROR");
        var mini = rig.Appliance.Profile["property"]![0]!.DeepClone();
        mini["location"]!["locationName"] = "MINI";
        rig.Appliance.Profile["property"]!.AsArray().Add(mini);
        rig.Appliance.State = JsonNode.Parse(
            """
            [{"location":{"locationName":"MAIN"},"runState":{"currentState":"ERROR"},"error":"WATER_DRAIN_ERROR"},
             {"location":{"locationName":"MINI"},"runState":{"currentState":"ERROR"},"error":"WATER_DRAIN_ERROR"}]
            """)!;
        await rig.StartAsync();
        rig.State<ApplianceDevice>().Error.Should().Be("water_drain_error");

        await rig.Cloud.ReportAsync(rig.Appliance, JsonNode.Parse("""[{"location":{"locationName":"MAIN"},"runState":{"currentState":"RUNNING"}}]""")!);

        await rig.UntilStateAsync<ApplianceDevice>(state => state is { OperationalState: "running", Error: null }, "the main drum running");
        await rig.UntilStateAsync<ApplianceDevice>(state => state.Error == "water_drain_error", "the mini drum still in error", ":mini");
    }


    [Fact]
    public async Task A_removed_appliance_is_removed_after_two_lists_without_it_and_a_new_name_is_taken_over()
    {
        await using var rig = await Rig.StartedAsync("washer", "hood");
        rig.Cloud.Appliances[0].Alias = "Laundry";
        var hood = rig.Cloud.Appliances[1];
        rig.Cloud.Appliances.Remove(hood);

        await rig.PassAsync(OneRefresh, () => rig.Described<DiscoveredApplianceDevice>().FriendlyName == "Laundry", "the new name");
        rig.Sink.Removed.Should().BeEmpty();
        await rig.PassAsync(OneRefresh, () => rig.Sink.Removed.Count == 2, "the removal");
        rig.Sink.Removed.Should().BeEquivalentTo($"lg-thinq:{hood.Id}", $"lg-thinq:{hood.Id}:lamp");
    }

    [Fact]
    public async Task An_unsupported_appliance_is_named_in_the_health_and_costs_no_calls()
    {
        await using var rig = new Rig("washer", "hood");
        rig.Cloud.Appliances[1].Type = "DEVICE_OVEN";
        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Signal.UntilAsync(() => rig.Health.Status == PluginHealthStatus.Healthy, "a healthy instance");

        rig.Health.Message.Should().Be("1 appliance(s). Not supported: DEVICE_OVEN.");
        rig.CallsTo(rig.Cloud.Appliances[1].Id).Should().Be(0);
    }

    [Fact]
    public async Task One_appliance_whose_profile_lg_refuses_does_not_hold_up_the_others()
    {
        await using var rig = new Rig("washer", "hood");
        rig.Cloud.ErrorFor = call => call.Path.EndsWith($"{rig.Appliance.Id}/profile", StringComparison.Ordinal) ? "2000" : null;
        await rig.Plugin.StartAsync(CancellationToken.None);

        await rig.Signal.UntilAsync(() => rig.Sink.CanonicalStateChanges.Any(change => change.State is FanDevice), "the hood");
        rig.Cloud.ErrorFor = _ => null;
        await rig.PassAsync(OneRefresh, () => rig.Sink.CanonicalStateChanges.Any(change => change.State is ApplianceDevice), "the washer later");
    }

    [Fact]
    public async Task A_resync_reads_profiles_again_and_describes_every_device_again()
    {
        await using var rig = await Rig.StartedAsync("hood");
        var described = rig.Sink.Discovered.Count;

        await rig.Plugin.TriggerResyncAsync(CancellationToken.None);

        await rig.Signal.UntilAsync(() => rig.Sink.Discovered.Count == described * 2, "the devices again");
        rig.Cloud.Calls().Count(call => call.Path == $"/devices/{rig.Appliance.Id}/profile").Should().Be(2);
        rig.CallsTo("/push/").Should().Be(1);
    }

    [Fact]
    public async Task Energy_of_the_last_day_that_ended_everywhere_is_read_once_a_day()
    {
        await using var rig = new Rig("air_conditioner");
        rig.Appliance.Usage["20241010"] = 120;
        await rig.StartAsync();
        await rig.UntilStateAsync<ClimateDevice>(state => Energy(state) == ("2024-10-09", "100", "500", "700"), "Home Assistant's energy readings");
        var reads = rig.CallsTo("/usage");

        await rig.StepAsync(TimeSpan.FromHours(7));
        await rig.StepAsync(TimeSpan.Zero);
        rig.CallsTo("/usage").Should().Be(reads);

        await rig.PassAsync(TimeSpan.FromHours(17), () => Energy(rig.State<ClimateDevice>()).Day == "2024-10-10", "the next day");
        Energy(rig.State<ClimateDevice>()).Used.Should().Be("120");
    }

    [Fact]
    public async Task A_day_lg_has_no_energy_reading_for_has_no_value()
    {
        await using var rig = await Rig.StartedAsync("dehumidifier");
        await rig.UntilStateAsync<HumidifierDevice>(state => Energy(state).Day == "2024-10-09", "the empty readings");

        Energy(rig.State<HumidifierDevice>()).Used.Should().BeNull();
    }

    [Fact]
    public async Task A_replica_without_the_lease_opens_nothing_and_forwards_commands()
    {
        await using var rig = new Rig("hood");
        rig.Ownership.Grant = false;
        await rig.Plugin.StartAsync(CancellationToken.None);
        await rig.Signal.UntilAsync(() => rig.Ownership.Attempts > 1, "a second attempt for the lease");

        await rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Toggle("fan.isOn", true));

        rig.Ownership.Forwarded.Should().Equal(rig.Source);
        rig.Cloud.Calls().Should().BeEmpty();
        rig.Health.Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Theory]
    [InlineData("drop")]
    [InlineData("command")]
    [InlineData("resync")]
    public async Task A_replica_that_lost_the_lease_asks_for_it_again_at_its_interval_only(string cause)
    {
        await using var rig = new Rig("hood") { FollowerRetryInterval = TimeSpan.FromHours(1) };
        await rig.StartAsync();
        rig.Ownership.Grant = false;
        var attempts = rig.Ownership.Attempts;
        await (cause switch
        {
            "command" => rig.SendAsync(DeviceType.Fan, DeviceCommandValue.Number("fan.percent", 40)),
            "resync" => rig.Plugin.TriggerResyncAsync(CancellationToken.None),
            _ => Task.Run(rig.Cloud.Push.DropConnection),
        });
        await rig.Signal.UntilAsync(() => rig.Ownership.Released == 1 && rig.Ownership.Attempts > attempts, "the first attempt for the lost lease");

        for (var wakes = 1; wakes <= 20; wakes++)
        {
            var before = rig.Ownership.Attempts;
            rig.Plugin.Wake();
            await rig.Signal.UntilAsync(() => rig.Ownership.Attempts > before, "one attempt for each wake");
        }

        rig.Ownership.Attempts.Should().BeLessThanOrEqualTo(attempts + 23);
    }

    [Fact]
    public async Task A_lost_lease_closes_the_connection_without_marking_devices_offline()
    {
        await using var rig = await Rig.StartedAsync("hood");
        rig.Ownership.Grant = false;
        rig.Plugin.Wake();

        await rig.Signal.UntilAsync(() => rig.Ownership.Released == 1 && rig.Cloud.Push.ConnectedClient is null, "the closed connection");
        rig.Sink.AvailabilityChanges.Should().BeEmpty();
    }

    private static (string? Day, string? Used, string? Month, string? PreviousMonth) Energy(CanonicalDevice device) =>
        (Value(device, "energy.lastDayDate"), Value(device, "energy.lastDay"), Value(device, "energy.thisMonth"), Value(device, "energy.lastMonth"));

    private static string? Value(CanonicalDevice device, string key) => HomeAssistantComparisonTests.Property(device, key);
}
