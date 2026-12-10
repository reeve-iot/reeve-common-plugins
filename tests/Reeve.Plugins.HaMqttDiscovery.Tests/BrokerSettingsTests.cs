using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Shared.Mqtt;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class BrokerSettingsTests
{
    private const string RelayConfig = """
        {"name":"Relay","uniq_id":"relay_1","cmd_t":"relay/set","stat_t":"relay/state","dev":{"ids":"relay"}}
        """;

    private static Task<PluginHarness> StartAsync(params (string Key, string Value)[] settings)
    {
        var config = LoneReplica.Config();
        foreach (var (key, value) in settings) config[key] = value;
        return PluginHarness.StartAsync(config);
    }

    [Fact]
    public async Task A_bracketed_address_connects_to_the_address_inside_the_brackets()
    {
        var harness = await StartAsync(("Host", " [fd00::20] "));

        harness.Options!.Host.Should().Be("fd00::20");
    }

    [Theory]
    [InlineData(null, null, 1883)]
    [InlineData(null, "true", 8883)]
    [InlineData("1884", null, 1884)]
    [InlineData("1884", "true", 1884)]
    [InlineData("not-a-port", null, 1883)]
    public async Task The_port_falls_back_to_the_standard_port_of_the_transport(string? port, string? useTls, int expected)
    {
        var config = LoneReplica.Config();
        if (port is not null) config["Port"] = port;
        if (useTls is not null) config["UseTls"] = useTls;

        var harness = await PluginHarness.StartAsync(config);

        harness.Options!.Port.Should().Be(expected);
        harness.Plugin.GetHealth().Message.Should().Contain($"broker.local:{expected}");
    }

    [Fact]
    public async Task Credentials_a_ca_file_and_mqtt5_are_passed_to_the_broker()
    {
        var harness = await StartAsync(("Username", "reeve"), ("Password", "s3cret"), ("CaFile", "/etc/ca.pem"), ("UseMqtt5", "true"));

        harness.Options!.Username.Should().Be("reeve");
        harness.Options.Password.Should().Be("s3cret");
        harness.Options.CaFilePath.Should().Be("/etc/ca.pem");
        harness.Options.UseMqtt5.Should().BeTrue();
        harness.Options.UseTls.Should().BeFalse();
    }

    [Fact]
    public async Task Blank_credentials_and_ca_file_are_left_out()
    {
        var harness = await StartAsync(("Username", "  "), ("Password", ""), ("CaFile", " "), ("UseMqtt5", "maybe"));

        harness.Options!.Username.Should().BeNull();
        harness.Options.Password.Should().BeNull();
        harness.Options.CaFilePath.Should().BeNull();
        harness.Options.UseMqtt5.Should().BeFalse();
    }

    [Fact]
    public async Task The_will_the_birth_and_the_discovery_subscriptions_sit_under_the_prefix_without_its_slashes()
    {
        var harness = await StartAsync(("DiscoveryPrefix", "/custom/"));

        harness.Options!.Will.Should().Be(new MqttWill("custom/status", "offline", MqttReliability.AtLeastOnce, Retain: true));
        harness.Options.Birth.Should().Be(new MqttBirth("custom/status", "online", MqttReliability.AtLeastOnce, Retain: true));
        var filters = harness.Connection.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IMqttConnection.SubscribeAsync))
            .Select(call => ((MqttSubscription)call.GetArguments()[0]!).TopicFilter);
        filters.Should().Equal("custom/+/+/config", "custom/+/+/+/config");
    }

    [Fact]
    public async Task A_resync_publishes_the_retained_birth_under_the_prefix()
    {
        var harness = await StartAsync(("DiscoveryPrefix", "custom"));

        await harness.Plugin.TriggerResyncAsync(default);

        harness.Published.Should().ContainSingle()
            .Which.Should().Be(new MqttOutboundMessage("custom/status", "online", MqttReliability.AtLeastOnce, Retain: true));
    }

    [Theory]
    [InlineData(null, 60)]
    [InlineData("15", 15)]
    [InlineData("0", null)]
    [InlineData("-5", null)]
    [InlineData("soon", 60)]
    public async Task A_command_expires_after_the_configured_seconds_and_never_when_they_are_not_positive(string? configured, int? expected)
    {
        var config = LoneReplica.Config();
        if (configured is not null) config["CommandExpirySeconds"] = configured;
        var harness = await PluginHarness.StartAsync(config);
        await harness.Plugin.ProcessMessageAsync("homeassistant/switch/relay/config", RelayConfig, retained: false, default);

        await harness.Plugin.SendDeviceCommandAsync("relay", "raw", """{"state":true}""", default);

        harness.Published.Should().ContainSingle()
            .Which.Should().Match<MqttOutboundMessage>(message =>
                message.ExpirySeconds == expected && !message.Retain && message.Reliability == MqttReliability.AtLeastOnce);
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData("0.5", 0.5)]
    [InlineData("0", 2)]
    [InlineData("later", 2)]
    public async Task A_retained_config_settles_after_the_configured_quiet_period(string? configured, double expectedSeconds)
    {
        var clock = new ManualTimeProvider();
        var config = LoneReplica.Config();
        if (configured is not null) config["RetainedConfigSettleSeconds"] = configured;
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), config, LoneReplica.Host(Substitute.For<IDeviceEventSink>()), clock);

        await plugin.ProcessMessageAsync("homeassistant/switch/relay/config", RelayConfig, retained: true, default);
        await clock.WhenAnyTimerArmedAsync();

        clock.NextDueAt.Should().Be(clock.GetUtcNow() + TimeSpan.FromSeconds(expectedSeconds));
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData("12", 12)]
    [InlineData("-1", 30)]
    public async Task A_chatty_retained_burst_is_flushed_at_the_configured_maximum(string? configured, double expectedSeconds)
    {
        var clock = new ManualTimeProvider();
        var sink = Substitute.For<IDeviceEventSink>();
        var discovered = DiscoveryRecorder.AttachTo(sink);
        var config = LoneReplica.Config();
        config["RetainedConfigSettleSeconds"] = "10";
        if (configured is not null) config["RetainedConfigSettleMaximumSeconds"] = configured;
        var plugin = new HaMqttDiscoveryPlugin(Guid.NewGuid(), config, LoneReplica.Host(sink), clock);
        var start = clock.GetUtcNow();

        for (var elapsed = 0; elapsed < expectedSeconds; elapsed += 5)
        {
            await plugin.ProcessMessageAsync("homeassistant/switch/relay/config", RelayConfig, retained: true, default);
            await clock.WhenAnyTimerArmedAsync();
            clock.NextDueAt.Should().Be(Min(clock.GetUtcNow() + TimeSpan.FromSeconds(10), start + TimeSpan.FromSeconds(expectedSeconds)));
            clock.Advance(TimeSpan.FromSeconds(Math.Min(5, expectedSeconds - elapsed - 1)));
        }

        discovered.Devices.Should().BeEmpty();
        clock.Advance(start + TimeSpan.FromSeconds(expectedSeconds) - clock.GetUtcNow());
        await discovered.WhenCountAsync(1);
    }

    private static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;

    [Fact]
    public async Task A_started_plugin_reports_the_broker_it_is_connected_to_and_an_unstarted_one_reports_nothing_yet()
    {
        var harness = PluginHarness.Create();

        harness.Plugin.GetHealth().Should().Match<PluginHealthReport>(report =>
            report.Status == PluginHealthStatus.Unknown && report.Message == "Not started.");

        await LoneReplica.StartAsync(harness.Plugin);

        harness.Plugin.GetHealth().Should().Match<PluginHealthReport>(report =>
            report.Status == PluginHealthStatus.Healthy && report.Message == "Connected to broker.local:1883.");
    }

    [Fact]
    public async Task An_instance_with_an_invalid_command_topic_list_reports_it_publishes_nothing_and_lists_no_pattern()
    {
        var config = LoneReplica.Config();
        config[HaCommandTopicPolicy.ConfigKey] = "a/#/b";
        var harness = PluginHarness.Create(config);

        await harness.Plugin.StartAsync(default);

        harness.Plugin.GetHealth().Should().Match<PluginHealthReport>(report =>
            report.Status == PluginHealthStatus.NotConfigured && report.Message != null && report.Message.StartsWith(HaCommandTopicPolicy.ConfigKey, StringComparison.Ordinal));
        harness.Plugin.Ingesting.Should().BeFalse();
        var refuse = () => harness.Plugin.EnsureCommandTopicsAllowed("relay", ["relay/set"]);
        refuse.Should().Throw<InvalidOperationException>();
        var diagnostics = await harness.Plugin.CollectAsync(default);
        diagnostics["allowedCommandTopics"].Should().BeAssignableTo<IEnumerable<string>>().Which.Should().BeEmpty();
    }
}
