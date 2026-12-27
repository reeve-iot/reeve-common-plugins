using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.LgThinQ.Tests;

public sealed class ConfigurationTests
{
    [Theory]
    [InlineData("AccessToken", "", "AccessToken")]
    [InlineData("AccessToken", "two words", "AccessToken")]
    [InlineData("ApiKey", "", "ApiKey")]
    [InlineData("ApiKey", "two words", "ApiKey")]
    [InlineData("Country", "", "Country")]
    [InlineData("Country", "Poland", "Country")]
    [InlineData("Country", "ZZ", "Country")]
    [InlineData("RefreshIntervalMinutes", "0", "RefreshIntervalMinutes")]
    [InlineData("RefreshIntervalMinutes", "often", "RefreshIntervalMinutes")]
    public async Task A_bad_value_is_reported_by_field_without_repeating_it(string field, string value, string named)
    {
        await using var rig = new Rig("hood");
        rig.Config[field] = value;
        await using var plugin = rig.Create(rig.Host);
        await plugin.StartAsync(CancellationToken.None);

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain(named);
        if (value.Length > 3)
        {
            health.Message.Should().NotContain(value);
        }

        rig.Cloud.Calls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("pl", "api-eic.lgthinq.com")]
    [InlineData("US", "api-aic.lgthinq.com")]
    [InlineData("KR", "api-kic.lgthinq.com")]
    public void The_country_selects_lgs_regional_server(string country, string host)
    {
        using var services = new FakePluginHostServices();
        var config = LgThinQConfig.Parse(
            new Dictionary<string, string> { ["AccessToken"] = "t", ["ApiKey"] = "k", ["Country"] = country, ["RefreshIntervalMinutes"] = "5" }, services.Logger);

        config.ApiHost.Should().Be(host);
        config.RefreshInterval.Should().Be(TimeSpan.FromMinutes(LgThinQConfig.MinRefreshMinutes));
    }

    [Theory]
    [InlineData(true, false, "http.outbound")]
    [InlineData(false, true, "settings")]
    public async Task A_permission_that_was_not_granted_is_named(bool grantSettings, bool grantHttp, string permission)
    {
        await using var rig = new Rig("hood");
        var host = new TestHost(rig.Cloud, rig.Signal, grantSettings ? rig.Settings : null, null, grantHttp);
        await using var plugin = rig.Create(host);
        await plugin.StartAsync(CancellationToken.None);

        plugin.GetHealth().Should().BeEquivalentTo(new { Status = PluginHealthStatus.NotConfigured });
        plugin.GetHealth().Message.Should().Contain(permission);
    }

    [Fact]
    public async Task The_packaged_assembly_loads_through_its_factory_and_publishes_an_appliance()
    {
        await using var rig = new Rig("washer");
        await using var harness = new PluginHarness();

        var plugin = await harness.StartAsync(typeof(LgThinQPluginFactory).Assembly.Location, rig.Config, rig.Host);

        await rig.Signal.UntilAsync(() => rig.Sink.CanonicalStateChanges.Count > 0, "the washer");
        plugin.Should().BeAssignableTo<IInputPlugin>().Which.SupportsTypedCommands.Should().BeTrue();
        await plugin.StopAsync(CancellationToken.None);
    }
}
